using System.Buffers.Binary;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using NAudio.Wave;

namespace AuroraCDPlayer.Services;

internal sealed class DigitalCdPlayback : IWaveProvider, IDisposable
{
    private const int FramesPerSecond = 75;
    private const int AudioSectorSize = 2352;
    private const int LogicalSectorSize = 2048;
    private const int SectorsPerRead = 16;
    private const uint IoctlCdromRawRead = 0x2403E;
    private const int CdDaMode = 2;

    private readonly CdToc _toc;
    private readonly int _startSector;
    private readonly int _endSector;
    private readonly ISectorReader _sectorReader;
    private readonly IWavePlayer _output;
    private readonly IWavePosition _outputPosition;
    private readonly object _lifetime = new();
    private readonly byte[] _sectors = new byte[SectorsPerRead * AudioSectorSize];
    private int _nextSector;
    private int _bufferOffset;
    private int _bufferLength;
    private bool _started;
    private volatile bool _disposeRequested;
    private volatile StoppedEventArgs? _completion;
    private Exception? _readFailure;

    public DigitalCdPlayback(string driveRoot, CdToc toc, int track, TimeSpan position, int? stopBeforeTrack)
        : this(toc, track, position, stopBeforeTrack, new WaveOutEvent { DesiredLatency = 360 }, new DriveSectorReader(driveRoot))
    {
    }

    internal DigitalCdPlayback(CdToc toc, int track, TimeSpan position, int? stopBeforeTrack,
        IWavePlayer output, ISectorReader sectorReader)
    {
        _toc = toc;
        _output = output;
        _outputPosition = (IWavePosition)output;
        _sectorReader = sectorReader;
        var trackStart = TrackStart(track);
        var trackEnd = track < toc.LastTrack ? TrackStart(track + 1) : toc.LeadOutOffset;
        var startOffset = (int)Math.Clamp(Math.Round(position.TotalSeconds * FramesPerSecond), 0, trackEnd - trackStart - 1);
        _startSector = _nextSector = trackStart + startOffset;
        _endSector = stopBeforeTrack is { } stop ? TrackStart(stop) : toc.LeadOutOffset;
        try
        {
            FillBuffer();
            _output.Init(this);
            _output.PlaybackStopped += OnPlaybackStopped;
        }
        catch
        {
            ReleaseResources();
            throw;
        }
    }

    public WaveFormat WaveFormat { get; } = new(44100, 16, 2);

    public void Start()
    {
        _output.Play();
        _started = true;
    }

    public CdPlaybackStatus GetStatus()
    {
        var completion = _completion;
        if (completion is not null && (_readFailure ?? completion.Exception) is { } failure)
            throw new IOException("Digital playback stopped while reading or playing the audio CD.", failure);

        // The output position reflects audio already played; the drive reads ahead of it.
        var sector = completion is not null
            ? _endSector - 1
            : (int)Math.Min(_endSector - 1, _startSector + _outputPosition.GetPosition() / AudioSectorSize);
        var track = _toc.LastTrack;
        while (sector < TrackStart(track)) track--;
        var frames = sector - TrackStart(track);
        if (completion is not null) frames++;
        return new CdPlaybackStatus(track, TimeSpan.FromSeconds(frames / (double)FramesPerSecond),
            completion is null, false) { UsesDigitalPlayback = true, HasEnded = completion is not null };
    }

    private int TrackStart(int track) => _toc.TrackOffsets[track - _toc.FirstTrack];

    public int Read(byte[] buffer, int offset, int count)
    {
        var copied = 0;
        while (copied < count && !_disposeRequested && _readFailure is null)
        {
            if (_bufferOffset == _bufferLength)
            {
                if (_nextSector == _endSector) break;
                try
                {
                    FillBuffer();
                }
                catch (Exception failure) when (failure is Win32Exception or IOException)
                {
                    // Returning EOF lets WaveOut drain queued audio before reporting the error.
                    // Throwing here leaves the earlier buffers in WinMM's queue.
                    _readFailure = failure;
                    break;
                }
                if (_disposeRequested) return 0;
            }

            var bytes = Math.Min(count - copied, _bufferLength - _bufferOffset);
            Buffer.BlockCopy(_sectors, _bufferOffset, buffer, offset + copied, bytes);
            _bufferOffset += bytes;
            copied += bytes;
        }
        return _disposeRequested ? 0 : copied;
    }

    private void FillBuffer()
    {
        var sectors = Math.Min(SectorsPerRead, _endSector - _nextSector);
        var bytes = sectors * AudioSectorSize;
        var received = _sectorReader.Read(_nextSector, sectors, _sectors);
        if (received != bytes) throw new IOException($"The CD drive returned an incomplete read at sector {_nextSector}.");

        _nextSector += sectors;
        _bufferOffset = 0;
        _bufferLength = bytes;
    }

    private void OnPlaybackStopped(object? sender, StoppedEventArgs completion)
    {
        lock (_lifetime)
        {
            _completion = completion;
            if (_disposeRequested) ReleaseResources();
        }
    }

    public void Dispose()
    {
        lock (_lifetime)
        {
            if (_disposeRequested) return;
            _disposeRequested = true;
            if (!_started || _completion is not null)
            {
                ReleaseResources();
                return;
            }

            // The WaveOut worker may be inside a raw read. Its stop callback releases
            // the output buffers and optical handle after that worker has exited.
            try { _output.Stop(); }
            catch (NAudio.MmException) { }
        }
    }

    private void ReleaseResources()
    {
        try { _output.Dispose(); }
        finally { _sectorReader.Dispose(); }
    }

    internal interface ISectorReader : IDisposable
    {
        int Read(int firstSector, int sectorCount, byte[] buffer);
    }

    private sealed class DriveSectorReader(string driveRoot) : ISectorReader
    {
        private readonly byte[] _request = new byte[16];
        private SafeFileHandle? _device;

        public int Read(int firstSector, int sectorCount, byte[] buffer)
        {
            var device = _device ??= CdDriveService.OpenReadDevice(driveRoot);
            if (device.IsInvalid)
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not open the CD drive for digital playback.");

            BinaryPrimitives.WriteInt64LittleEndian(_request, (long)firstSector * LogicalSectorSize);
            BinaryPrimitives.WriteInt32LittleEndian(_request.AsSpan(8), sectorCount);
            BinaryPrimitives.WriteInt32LittleEndian(_request.AsSpan(12), CdDaMode);
            if (!CdDriveService.DeviceIoControl(device, IoctlCdromRawRead, _request, _request.Length,
                    buffer, sectorCount * AudioSectorSize, out var received, IntPtr.Zero))
                throw new Win32Exception(Marshal.GetLastWin32Error(), $"Could not read CD audio at sector {firstSector}.");
            return received;
        }

        public void Dispose() => _device?.Dispose();
    }
}
