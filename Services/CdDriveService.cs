using System.IO;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text;
using System.Management;
using AuroraCDPlayer.Models;
using Microsoft.Win32.SafeHandles;

namespace AuroraCDPlayer.Services;

public sealed class CdDriveService : IDisposable
{
    private const uint GenericRead = 0x80000000;
    private const uint FileShareRead = 0x00000001;
    private const uint FileShareWrite = 0x00000002;
    private const uint OpenExisting = 3;
    private const uint IoctlCdromReadTocEx = 0x00024054;
    private const int MciHardwareError = 262;
    private const int FramesIn80Minutes = 80 * 60 * 75;
    private const int CdTextPackSize = 18;

    /// <summary>Red Book's ceiling, and the bound on the CD-Text track counter.</summary>
    private const int MaxCdTextTrack = 99;
    private const byte CdromReadTocExFormatToc = 0x00;
    private const byte CdromReadTocExFormatCdText = 0x05;

    /// <summary>The 0x0909 a double-byte pack uses for "same as the previous track".</summary>
    private const char DoubleByteSameAsPrevious = (char)0x0909;

    private const int TocTrackDescriptorSize = 8;
    private const byte LeadOutTrackNumber = 0xAA;

    /// <summary>
    /// Ceiling for a lead-in read. The header's 2-byte Length field would allow 65537, but
    /// the driver rejects anything past ~0x8002 with ERROR_INVALID_PARAMETER and does not
    /// document a limit; real lead-in data is a few KB, so this is never the binding
    /// constraint - it only stops a corrupt header asking for an absurd buffer.
    /// </summary>
    private const int MaxTocTransfer = 0x8002;

    /// <summary>
    /// Gap between a completed seek and asking for audio. Waiting for the MCI seek makes
    /// the cue deterministic, but some drives return just before the head has fully locked
    /// on. Playing into that unsettled state clips the first fraction of the track. Too
    /// short still clips; longer only delays the start. Tune here if a start still sounds
    /// early or late.
    /// </summary>
    private const int SeekSettleMs = 120;

    private static readonly TimeSpan ShutdownTimeout = TimeSpan.FromSeconds(2);
    private readonly string _alias = $"aurora_cd_{Guid.NewGuid():N}";
    private readonly BlockingCollection<MciWorkItem> _mciQueue = new();
    private readonly Thread _mciThread;
    private readonly object _disposeGate = new();
    private string? _driveRoot;
    private bool _opened;
    private bool _isPaused;
    private int _pausedTrack;
    private TimeSpan _pausedPosition;
    private int _trackCount;
    private int? _stopBeforeTrack;
    private CdToc? _longAudioDiscToc;
    private DigitalCdPlayback? _digitalPlayback;
    private volatile bool _disposed;
    private readonly TimeSpan _commandTimeout;
    private readonly Func<string, (int Error, string Response)>? _command;

    public CdDriveService() : this(TimeSpan.FromSeconds(15)) { }

    internal CdDriveService(TimeSpan commandTimeout, Func<string, (int Error, string Response)>? command = null)
    {
        _commandTimeout = commandTimeout;
        _command = command;
        _mciThread = new Thread(MciThreadLoop)
        {
            IsBackground = true,
            Name = $"Aurora MCI {_alias}"
        };
        _mciThread.SetApartmentState(ApartmentState.STA);
        _mciThread.Start();
    }

    public bool IsPlaying => InvokeMci(IsPlayingCore);
    public Task<bool> IsPlayingAsync() => InvokeMciAsync(IsPlayingCore);
    public bool IsPaused => InvokeMci(() => _isPaused);

    private bool IsPlayingCore() =>
        !_isPaused && _opened && (_digitalPlayback?.GetStatus().IsPlaying ??
            Query("status", "mode").Equals("playing", StringComparison.OrdinalIgnoreCase));

    public static IReadOnlyList<CdDriveOption> GetCdDrives() => GetCdDriveSnapshot().Drives;

    public static CdDriveSnapshot GetCdDriveSnapshot()
    {
        var reliable = false;
        var options = new Dictionary<string, CdDriveOption>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var drive in DriveInfo.GetDrives().Where(drive => drive.DriveType == DriveType.CDRom))
            {
                var root = NormalizeDriveRoot(drive.Name);
                options[root] = new CdDriveOption(root, drive.Name.TrimEnd('\\'), IsReady(drive));
            }
            reliable = true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            // WMI below may still provide the installed optical drives.
        }

        try
        {
            using var searcher = new ManagementObjectSearcher(
                "SELECT Drive, Name, MediaLoaded FROM Win32_CDROMDrive");
            using var results = searcher.Get();
            foreach (ManagementBaseObject device in results)
            {
                // Each element wraps a COM object; the drive monitor calls this every
                // few seconds, so leaving them to the finalizer accumulates handles.
                using (device)
                {
                    var driveValue = Convert.ToString(device["Drive"]);
                    if (string.IsNullOrWhiteSpace(driveValue)) continue;

                    var root = NormalizeDriveRoot(driveValue);
                    var model = Convert.ToString(device["Name"])?.Trim();
                    var displayName = string.IsNullOrWhiteSpace(model)
                        ? root.TrimEnd('\\')
                        : $"{root.TrimEnd('\\')} · {model}";
                    var mediaLoaded = device["MediaLoaded"] is bool loaded
                        ? loaded
                        : options.TryGetValue(root, out var fallback) && fallback.IsMediaReady;
                    options[root] = new CdDriveOption(root, displayName, mediaLoaded);
                }
            }
            reliable = true;
        }
        catch (ManagementException)
        {
            // Drive-letter fallback remains available if WMI is disabled.
        }
        catch (UnauthorizedAccessException)
        {
            // Drive-letter fallback remains available on restricted systems.
        }
        catch (COMException)
        {
            // Drive-letter fallback remains available if the WMI provider fails.
        }
        catch (InvalidOperationException)
        {
            // Drive-letter fallback remains available if WMI is unavailable.
        }

        return new CdDriveSnapshot(options.Values.OrderBy(option => option.Root).ToArray(), reliable);
    }

    private static string NormalizeDriveRoot(string drive) => $"{drive.Trim().TrimEnd('\\')}\\";

    private static bool IsReady(DriveInfo drive) => drive.IsReady;

    public Task<CdDiscInfo> LoadDiscAsync(string driveRoot) => InvokeMciAsync(() => LoadDiscCore(driveRoot));

    public CdDiscInfo LoadDisc(string driveRoot)
        => InvokeMci(() => LoadDiscCore(driveRoot));

    private CdDiscInfo LoadDiscCore(string driveRoot)
    {
        CloseCore();
        _driveRoot = driveRoot;

        try
        {
            var driveId = driveRoot.TrimEnd('\\');
            Send($"open {driveId} type cdaudio alias {_alias} shareable");
            _opened = true;
            Send($"set {_alias} time format tmsf");

            var count = ParseInteger(Query("status", "number of tracks"));
            if (count is < 1 or > 99) throw new InvalidOperationException("The drive returned an invalid track count.");
            _trackCount = count;

            var cdText = ReadCdText(driveRoot);
            var tracks = new List<TrackInfo>(count);
            var allAudio = true;
            for (var trackNumber = 1; trackNumber <= count; trackNumber++)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                var trackType = Query("status", $"type track {trackNumber}");
                allAudio &= trackType.Equals("audio", StringComparison.OrdinalIgnoreCase);
                if (trackType.Equals("other", StringComparison.OrdinalIgnoreCase)) continue;
                if (!trackType.Equals("audio", StringComparison.OrdinalIgnoreCase))
                    throw new IOException($"Could not identify the type of CD track {trackNumber}.");

                var duration = ParseTrackDuration(Query("status", $"length track {trackNumber}"));
                cdText.Titles.TryGetValue(trackNumber, out var title);
                cdText.Artists.TryGetValue(trackNumber, out var artist);

                tracks.Add(new TrackInfo
                {
                    Number = trackNumber,
                    Title = string.IsNullOrWhiteSpace(title) ? $"Track {trackNumber:00}" : title,
                    Artist = string.IsNullOrWhiteSpace(artist) ? cdText.DiscArtist ?? "Audio CD" : artist,
                    Album = cdText.DiscTitle,
                    Duration = duration,
                    Source = TrackSource.CompactDisc
                });
            }

            if (tracks.Count == 0)
                throw new InvalidOperationException("The disc contains no playable audio tracks.");

            var toc = ReadToc(driveRoot);
            if (allAudio && toc is { FirstTrack: 1, LeadOutOffset: > FramesIn80Minutes } && toc.LastTrack == count)
                _longAudioDiscToc = toc;

            return new CdDiscInfo(
                cdText.DiscTitle ?? "Unknown disc",
                cdText.DiscArtist ?? "Audio CD",
                tracks,
                count,
                cdText.Availability,
                toc)
            {
                LookupToc = GetLookupToc(driveRoot, toc, tracks),
                Metadata = new AlbumMetadata(cdText.DiscTitle, cdText.DiscArtist,
                    tracks.ToDictionary(track => track.Number, track => new AlbumTrack(
                        cdText.Titles.GetValueOrDefault(track.Number) ?? string.Empty,
                        cdText.Artists.GetValueOrDefault(track.Number) ?? cdText.DiscArtist)))
            };
        }
        catch
        {
            CloseCore();
            _driveRoot = null;
            throw;
        }
    }

    private static CdToc? GetLookupToc(string root, CdToc? physical, IReadOnlyList<TrackInfo> audio)
    {
        if (physical is null || audio.Count == 0) return null;
        for (var i = 0; i < audio.Count; i++)
            if (audio[i].Number != physical.FirstTrack + i) return null;
        var lastAudio = audio[^1].Number;
        if (lastAudio == physical.LastTrack) return physical;
        if (lastAudio > physical.LastTrack) return null;

        // CD Extra has an audio session followed by a data session.
        var session = ReadTocDescriptor(root, 1);
        if (session is not { Length: 12 } || session[2] != 1 || session[3] != 2 ||
            session[6] != lastAudio + 1 || (session[5] & 4) == 0) return null;
        var leadOut = physical.TrackOffsets[audio.Count] - 11400;
        if (leadOut <= physical.TrackOffsets[audio.Count - 1]) return null;
        return new CdToc(physical.FirstTrack, lastAudio, leadOut, physical.TrackOffsets.Take(audio.Count).ToArray());
    }

    /// <param name="stopBeforeTrack">
    /// The track to stop in front of, so a selection can play one track without running
    /// on into the rest of the disc. Null - or a track past the last one - plays through
    /// to the end of the disc, which is the drive's own gapless path.
    /// </param>
    public Task PlayTrackAsync(int trackNumber, TimeSpan? offset = null, int? stopBeforeTrack = null)
    {
        return InvokeMciAsync(() =>
        {
            EnsureOpen();
            try
            {
                _stopBeforeTrack = stopBeforeTrack <= _trackCount ? stopBeforeTrack : null;
                PlayFromCore(trackNumber, offset ?? TimeSpan.Zero);
                _isPaused = false;
            }
            catch
            {
                StopCore();
                _stopBeforeTrack = null;
                throw;
            }
        });
    }

    private void PlayFromCore(int trackNumber, TimeSpan offset)
    {
        StopDigitalPlayback();
        var start = ToTmsf(trackNumber, offset);
        // Cue the drive to the start point and let it spin up and lock on before any audio
        // is asked for. MCI commands normally return as soon as the driver accepts them;
        // without "wait", the fixed settle delay can expire while a slow seek is still in
        // progress and the following play races it. That race can leave some drive/driver
        // combinations stuttering until the MCI device is reopened. Waiting makes replay,
        // Previous and resume start only after the head has actually reached the target.
        Send($"seek {_alias} to {start} wait");
        if (SeekSettleMs > 0) Thread.Sleep(SeekSettleMs);
        // A drive overshoots the end point by a few frames, so a bounded play parks just
        // inside the following track rather than at the tail of this one.
        var command = _stopBeforeTrack is null
            ? $"play {_alias}"
            : $"play {_alias} to {_stopBeforeTrack}:00:00:00";
        var result = SendCommand(command);
        if (result == 0) return;

        if ((result & 0xFFFF) != MciHardwareError || _longAudioDiscToc is not { } toc ||
            trackNumber < toc.FirstTrack || trackNumber > toc.LastTrack || _stopBeforeTrack <= trackNumber)
            throw CreateMciError(result);

        // Some drives reject MCI play endpoints past 80 minutes even though raw audio
        // sectors remain readable. Stream those discs directly when MCI rejects play.
        ExecuteCommand($"stop {_alias}", null, 0);
        var playback = new DigitalCdPlayback(_driveRoot!, toc, trackNumber, offset, _stopBeforeTrack);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            playback.Start();
            _digitalPlayback = playback;
        }
        catch
        {
            playback.Dispose();
            throw;
        }
    }

    public void Pause() => InvokeMci(PauseCore);
    public Task<CdPlaybackStatus> PauseAsync() => InvokeMciAsync(() =>
    {
        PauseCore();
        return GetPlaybackStatusCore();
    });

    private void PauseCore()
    {
        if (!IsPlayingCore()) return;

        var position = GetPositionCore();
        if (position.Track <= 0) return;
        if (_digitalPlayback is null) Send($"stop {_alias}");
        else StopDigitalPlayback();
        _pausedTrack = position.Track;
        _pausedPosition = position.Position;
        _isPaused = true;
    }

    public void Stop() => InvokeMci(StopCore);
    public Task StopAsync() => InvokeMciAsync(StopCore);
    private void StopCore()
    {
        _isPaused = false;
        StopDigitalPlayback();
        if (_opened) ExecuteCommand($"stop {_alias}", null, 0);
    }

    private void StopDigitalPlayback()
    {
        var playback = _digitalPlayback;
        _digitalPlayback = null;
        playback?.Dispose();
    }

    public Task EjectAsync() => InvokeMciAsync(() =>
    {
        StopDigitalPlayback();
        EnsureOpen();
        Send($"set {_alias} door open wait");
    });

    /// <summary>Moves the resume point of a paused disc without restarting playback.</summary>
    public Task SeekWhilePausedAsync(int trackNumber, TimeSpan position) => InvokeMciAsync(() =>
    {
        if (!_opened || !_isPaused) return;
        _pausedTrack = trackNumber;
        _pausedPosition = position < TimeSpan.Zero ? TimeSpan.Zero : position;
    });

    public (int Track, TimeSpan Position) GetPosition() => InvokeMci(GetPositionCore);

    /// <summary>
    /// Reads position and transport state in a single hop. Callers polling on the UI
    /// thread would otherwise block on this service's thread once per property.
    /// </summary>
    public CdPlaybackStatus GetPlaybackStatus() => InvokeMci(GetPlaybackStatusCore);
    public Task<CdPlaybackStatus> GetPlaybackStatusAsync() => InvokeMciAsync(GetPlaybackStatusCore);
    private CdPlaybackStatus GetPlaybackStatusCore()
    {
        if (!_opened) return CdPlaybackStatus.Stopped;
        if (_digitalPlayback is { } playback) return playback.GetStatus();
        var position = GetPositionCore();
        if (_isPaused) return new CdPlaybackStatus(position.Track, position.Position, false, true);
        var mode = Query("status", "mode");
        if (position.Track <= 0 || string.IsNullOrWhiteSpace(mode))
            throw new InvalidOperationException("The drive did not return a valid playback status. Reload the disc to try again.");
        return new CdPlaybackStatus(position.Track, position.Position,
            mode.Equals("playing", StringComparison.OrdinalIgnoreCase), false);
    }

    private (int Track, TimeSpan Position) GetPositionCore()
    {
        if (!_opened) return (0, TimeSpan.Zero);
        if (_isPaused) return (_pausedTrack, _pausedPosition);
        if (_digitalPlayback is { } playback)
        {
            var status = playback.GetStatus();
            return (status.Track, status.Position);
        }
        var parts = Query("status", "position").Split(':');
        if (parts.Length != 4 || !int.TryParse(parts[0], out var track) || track is < 1 or > 99)
            throw new IOException("Invalid CD track position.");
        return (track, ParseMsf(parts.AsSpan(1)));
    }

    public Task CloseAsync() => InvokeMciAsync(CloseCore);

    public void Close()
    {
        if (_disposed) return;
        InvokeMci(CloseCore);
    }

    private void CloseCore()
    {
        if (!_opened) return;
        StopDigitalPlayback();
        ExecuteCommand($"close {_alias}", null, 0);
        _opened = false;
        _isPaused = false;
        _trackCount = 0;
        _stopBeforeTrack = null;
        _longAudioDiscToc = null;
        _driveRoot = null;
    }

    private static string ToTmsf(int track, TimeSpan position)
    {
        var totalFrames = Math.Max(0L, (long)Math.Round(position.TotalSeconds * 75d, MidpointRounding.AwayFromZero));
        var minutes = totalFrames / (75 * 60);
        var seconds = totalFrames / 75 % 60;
        var frames = totalFrames % 75;
        return $"{track}:{minutes}:{seconds}:{frames}";
    }

    private string Query(string command, string argument)
    {
        if (!_opened) return string.Empty;
        var buffer = new StringBuilder(256);
        var result = ExecuteCommand($"{command} {_alias} {argument}", buffer, buffer.Capacity);
        return result == 0 ? buffer.ToString().Trim() : string.Empty;
    }

    private int ExecuteCommand(string command, StringBuilder? buffer, int capacity)
    {
        if (_command is null) return mciSendString(command, buffer, capacity, IntPtr.Zero);
        var result = _command(command);
        buffer?.Append(result.Response);
        return result.Error;
    }

    private void Send(string command)
    {
        var result = SendCommand(command);
        if (result != 0) throw CreateMciError(result);
    }

    private int SendCommand(string command)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return ExecuteCommand(command, null, 0);
    }

    private static InvalidOperationException CreateMciError(int result)
    {
        var error = new StringBuilder(256);
        mciGetErrorString(result, error, error.Capacity);
        return new InvalidOperationException(error.Length > 0 ? error.ToString() : $"CD command failed ({result}).");
    }

    private void EnsureOpen()
    {
        if (!_opened || string.IsNullOrWhiteSpace(_driveRoot))
            throw new InvalidOperationException("Load an audio CD before starting playback.");
    }

    private static int ParseInteger(string value) => int.TryParse(value, out var result) ? result : 0;

    private static TimeSpan ParseTrackDuration(string value)
    {
        var parts = value.Split(':');
        return ParseMsf(parts.Length == 4 ? parts.AsSpan(1) : parts.AsSpan());
    }

    private static TimeSpan ParseMsf(ReadOnlySpan<string> parts)
    {
        if (parts.Length != 3 || !int.TryParse(parts[0], out var minutes) || minutes is < 0 or > 255 ||
            !int.TryParse(parts[1], out var seconds) || seconds is < 0 or > 59 ||
            !int.TryParse(parts[2], out var frames) || frames is < 0 or >= 75)
            throw new IOException("The drive returned an invalid minute/second/frame time.");
        return TimeSpan.FromSeconds(60 * minutes + seconds + frames / 75d);
    }

    /// <summary>
    /// Reads a lead-in descriptor. The transfer length the driver accepts is far smaller
    /// than the 2-byte Length field allows - 0x8002 on a PX-891SAF PLUS, and undocumented -
    /// so ask with a 4-byte buffer first, take the declared length from the header, then
    /// ask for exactly that. Asking for a fixed large buffer fails outright with
    /// ERROR_INVALID_PARAMETER and looks identical to a disc with nothing on it.
    /// </summary>
    private static byte[]? ReadTocDescriptor(string driveRoot, byte format)
    {
        using var handle = OpenReadDevice(driveRoot);
        if (handle.IsInvalid) return null;

        var input = new byte[] { format, 0, 0, 0 };
        var header = new byte[4];
        if (!DeviceIoControl(handle, IoctlCdromReadTocEx, input, input.Length,
                header, header.Length, out var headerReturned, IntPtr.Zero) || headerReturned < 4)
            return null;

        // Length counts everything after itself, hence the two bytes back.
        var total = ((header[0] << 8) | header[1]) + 2;
        if (total < 4 || total > MaxTocTransfer) return null;
        if (total == 4) return header;

        var output = new byte[total];
        if (!DeviceIoControl(handle, IoctlCdromReadTocEx, input, input.Length,
                output, output.Length, out var returned, IntPtr.Zero) || returned < 4)
            return null;

        if (returned != total || !output.AsSpan(0, 4).SequenceEqual(header)) return null;
        return output;
    }

    internal static SafeFileHandle OpenReadDevice(string driveRoot) =>
        CreateFile($@"\\.\{driveRoot.TrimEnd('\\')}", GenericRead, FileShareRead | FileShareWrite,
            IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);

    /// <summary>
    /// Reads the plain TOC for its frame offsets. Returns null if the drive refuses, which
    /// only costs the online lookup - the disc still plays from MCI's own track table.
    /// </summary>
    private static CdToc? ReadToc(string driveRoot)
    {
        var descriptor = ReadTocDescriptor(driveRoot, CdromReadTocExFormatToc);
        // Header is Length[2], FirstTrack, LastTrack; then 8 bytes per track descriptor.
        if (descriptor is null || descriptor.Length < 4 + TocTrackDescriptorSize) return null;

        var firstTrack = descriptor[2];
        var lastTrack = descriptor[3];
        if (firstTrack <= 0 || lastTrack > 99 || lastTrack < firstTrack ||
            descriptor.Length != 4 + (lastTrack - firstTrack + 2) * TocTrackDescriptorSize) return null;

        var offsetsByTrack = new Dictionary<int, int>();
        var leadOut = -1;
        for (var offset = 4; offset + TocTrackDescriptorSize <= descriptor.Length; offset += TocTrackDescriptorSize)
        {
            var trackNumber = descriptor[offset + 2];
            // Big-endian LBA in the last four bytes of the descriptor, past a firmware sign bug.
            var address = NormalizeTocAddress(
                (descriptor[offset + 4] << 24) | (descriptor[offset + 5] << 16) |
                (descriptor[offset + 6] << 8) | descriptor[offset + 7]);
            if (trackNumber == LeadOutTrackNumber) leadOut = address;
            else if (trackNumber >= firstTrack && trackNumber <= lastTrack)
                offsetsByTrack[trackNumber] = address;
        }

        var expectedTracks = lastTrack - firstTrack + 1;
        if (leadOut < 0 || offsetsByTrack.Count != expectedTracks) return null;

        var offsets = Enumerable.Range(firstTrack, expectedTracks)
            .Select(track => offsetsByTrack[track])
            .ToArray();

        if (offsets.Any(trackOffset => trackOffset < 0)) return null;
        for (var index = 1; index < offsets.Length; index++)
            if (offsets[index] <= offsets[index - 1]) return null;
        if (leadOut <= offsets[^1] || leadOut > int.MaxValue - 150) return null;

        return new CdToc(firstTrack, lastTrack, leadOut, offsets);
    }

    /// <summary>
    /// Some drive firmware reports a track or lead-out address as a small negative LBA - a sign
    /// bug - where it means 0, which then throws the computed disc ids off from what every other
    /// tool produces. Clamp those to 0. A value more negative than a plausible pre-gap is garbage
    /// rather than a sign bug and is left as read, for the caller's own range checks to reject.
    /// (Ported from OptiScan's ParseTocLBA.)
    /// </summary>
    private static int NormalizeTocAddress(int address) => address is >= -450 and < 0 ? 0 : address;

    /// <summary>
    /// A compact fingerprint of the disc in the drive right now, read straight from the TOC
    /// without opening an MCI device. A disc swapped on the same drive letter keeps the drive
    /// "ready", so readiness polling cannot see the change - comparing this can. Returns null
    /// when the drive is empty or refuses the TOC, which must not be read as "disc changed".
    /// </summary>
    public static string? ReadDiscSignature(string driveRoot)
    {
        var toc = ReadToc(driveRoot);
        return toc is null ? null : DiscSignature(toc);
    }

    /// <summary>
    /// The same fingerprint built from a TOC already in hand, so a freshly loaded disc and a
    /// later re-read of the same disc compare equal.
    /// </summary>
    public static string DiscSignature(CdToc toc) =>
        $"{toc.FirstTrack}:{toc.LastTrack}:{toc.LeadOutOffset}:{string.Join(',', toc.TrackOffsets)}";

    private static CdTextData ReadCdText(string driveRoot)
    {
        var result = new CdTextData();
        var descriptor = ReadTocDescriptor(driveRoot, CdromReadTocExFormatCdText);
        if (descriptor is null)
        {
            // The drive refused the request, so nothing is known either way. That is not
            // the same as a disc that carries no CD-Text, and must not be reported as one.
            result.Availability = CdTextAvailability.Unavailable;
            return result;
        }

        var available = descriptor.Length;
        if (available <= 4) return result;

        result.Availability = CdTextAvailability.Unavailable;
        if ((available - 4) % CdTextPackSize != 0) return result;
        var characterCodes = new Dictionary<int, byte>();
        var packs = new List<CdTextPack>();
        for (var offset = 4; offset + CdTextPackSize <= available; offset += CdTextPackSize)
        {
            var type = descriptor[offset];
            if (type is >= 0x82 and <= 0x8F)
                result.Availability = CdTextAvailability.NoUsableNames;
            if (type == 0x8F && descriptor[offset + 1] == 0)
                characterCodes[(descriptor[offset + 3] >> 4) & 7] = descriptor[offset + 4];
            if (type is not (0x80 or 0x81)) continue;

            var trackAndExtension = descriptor[offset + 1];
            if ((trackAndExtension & 0x80) != 0) continue;

            var track = trackAndExtension & 0x7F;
            if (track > MaxCdTextTrack) continue;
            result.Availability = CdTextAvailability.NoUsableNames;
            var sequence = descriptor[offset + 2];
            var flags = descriptor[offset + 3];
            var blockNumber = (flags >> 4) & 0x07;
            var unicode = (flags & 0x80) != 0;
            packs.Add(new CdTextPack(type, track, sequence, blockNumber,
                unicode, descriptor.AsSpan(offset + 4, 12).ToArray()));
        }

        packs.RemoveAll(pack => pack.Unicode
            ? characterCodes.GetValueOrDefault(pack.BlockNumber) != 0x80
            : characterCodes.GetValueOrDefault(pack.BlockNumber) > 1);
        var selectedBlock = packs.Any(pack => pack.BlockNumber == 0)
            ? 0
            : packs.Select(pack => pack.BlockNumber).DefaultIfEmpty(0).Min();

        foreach (var type in new byte[] { 0x80, 0x81 })
        {
            var builders = ParseTextPacks(packs
                .Where(pack => pack.BlockNumber == selectedBlock && pack.Type == type)
                .OrderBy(pack => pack.SequenceNumber));

            foreach (var entry in builders)
            {
                var text = entry.Value.Trim('\0', ' ', '\t', '\r', '\n');
                if (string.IsNullOrWhiteSpace(text)) continue;

                if (type == 0x80)
                {
                    if (entry.Key == 0) result.DiscTitle = text;
                    else result.Titles[entry.Key] = text;
                }
                else
                {
                    if (entry.Key == 0) result.DiscArtist = text;
                    else result.Artists[entry.Key] = text;
                }
            }
        }

        if (result.DiscTitle is not null || result.DiscArtist is not null ||
            result.Titles.Count > 0 || result.Artists.Count > 0)
            result.Availability = CdTextAvailability.Present;
        return result;
    }

    private static Dictionary<int, string> ParseTextPacks(IEnumerable<CdTextPack> packs)
    {
        var builders = new Dictionary<int, StringBuilder>();
        foreach (var pack in packs)
        {
            var track = pack.TrackNumber;
            var characters = pack.Unicode
                ? DecodeJapanesePayload(pack.Payload)
                : Encoding.Latin1.GetString(pack.Payload);
            if (characters is null) return new Dictionary<int, string>();

            foreach (var character in characters)
            {
                if (character == '\0')
                {
                    // Bounded. A padded or corrupt lead-in would otherwise walk this counter
                    // without limit, allocating a builder per bogus key and letting the
                    // "same as previous" chain copy from indices that mean nothing. The next
                    // pack re-seeds `track` from its own header, so stopping here is safe.
                    if (++track > MaxCdTextTrack) break;
                    continue;
                }

                var builder = GetBuilder(builders, track);
                if (IsSameAsPrevious(character))
                {
                    builder.Clear();
                    if (builders.TryGetValue(track - 1, out var previous)) builder.Append(previous);
                    continue;
                }

                builder.Append(character);
            }
        }

        return builders.ToDictionary(entry => entry.Key, entry => entry.Value.ToString());
    }

    private static string? DecodeJapanesePayload(byte[] payload)
    {
        var encoding = CodePagesEncodingProvider.Instance.GetEncoding(932,
            EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback)!;
        var text = new StringBuilder(6);
        for (var i = 0; i < payload.Length; i += 2)
        {
            if (payload[i] == 0 && payload[i + 1] == 0) text.Append('\0');
            else if (payload[i] == 9 && payload[i + 1] == 9) text.Append(DoubleByteSameAsPrevious);
            else
            {
                try { text.Append(encoding.GetString(payload, i, 2)); }
                catch (DecoderFallbackException) { return null; }
            }
        }
        return text.ToString();
    }

    /// <summary>
    /// "Same as the previous track" is a TAB in single-byte text, but a double-byte pack
    /// spells it 0x0909 rather than 0x0009. Both are accepted: the value is a marker, and
    /// neither is meaningful as a character in a title.
    /// </summary>
    private static bool IsSameAsPrevious(char character) =>
        character == '\t' || character == DoubleByteSameAsPrevious;

    private static StringBuilder GetBuilder(Dictionary<int, StringBuilder> builders, int track)
    {
        if (!builders.TryGetValue(track, out var builder))
        {
            builder = new StringBuilder();
            builders[track] = builder;
        }
        return builder;
    }

    private void MciThreadLoop()
    {
        try
        {
            foreach (var item in _mciQueue.GetConsumingEnumerable())
            {
                try
                {
                    if (_disposed && !item.IsCleanup)
                        throw new ObjectDisposedException(nameof(CdDriveService));
                    // Try* rather than Set*: a double-completion must not fault the pump
                    // thread itself and strand every item still queued behind this one.
                    item.Completion.TrySetResult(item.Action());
                }
                catch (Exception ex)
                {
                    item.Completion.TrySetException(ex);
                }
            }
        }
        catch (ObjectDisposedException)
        {
            // Dispose gave up waiting on a wedged drive command and tore the queue
            // down underneath this thread.
        }
        catch (InvalidOperationException)
        {
            // Same race, reported by the collection instead of the handle.
        }
        finally
        {
            lock (_disposeGate)
            {
                _disposed = true;
                FaultAbandonedWork();
                _mciQueue.Dispose();
            }
        }
    }

    /// <summary>
    /// Completes anything still queued when the pump stops. Without this, an abandoned work
    /// item is a promise nobody will ever keep: InvokeMci blocks the UI thread on
    /// GetResult() and InvokeMciAsync awaits, so each one hangs its caller for the life of
    /// the process instead of failing it.
    /// </summary>
    private void FaultAbandonedWork()
    {
        try
        {
            while (_mciQueue.TryTake(out var orphan))
                orphan.Completion.TrySetException(
                    new ObjectDisposedException(nameof(CdDriveService)));
        }
        catch (ObjectDisposedException)
        {
            // The queue is already gone, so there is nothing left to hand back.
        }
    }

    private T InvokeMci<T>(Func<T> action)
    {
        if (Thread.CurrentThread == _mciThread) return action();

        MciWorkItem item;
        lock (_disposeGate)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(CdDriveService));
            item = new MciWorkItem(
                () => action(),
                new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously));
            _mciQueue.Add(item);
        }

        return AwaitCommandAsync<T>(item).GetAwaiter().GetResult();
    }

    private void InvokeMci(Action action) => InvokeMci<object?>(() =>
    {
        action();
        return null;
    });

    /// <summary>
    /// Queues a command without making its caller wait. Long physical operations such as a
    /// seek can then stay on the device's owner thread without freezing the WPF UI thread.
    /// </summary>
    private Task InvokeMciAsync(Action action) => InvokeMciAsync<object?>(() =>
    {
        action();
        return null;
    });

    internal async Task<T> InvokeMciAsync<T>(Func<T> action)
    {
        if (Thread.CurrentThread == _mciThread) return action();

        MciWorkItem item;
        lock (_disposeGate)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(CdDriveService));
            item = new MciWorkItem(
                () => action(),
                new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously));
            _mciQueue.Add(item);
        }

        return await AwaitCommandAsync<T>(item).ConfigureAwait(false);
    }

    private async Task<T> AwaitCommandAsync<T>(MciWorkItem item)
    {
        try
        {
            return (T)(await item.Completion.Task.WaitAsync(_commandTimeout).ConfigureAwait(false))!;
        }
        catch (TimeoutException)
        {
            // Invalidate before returning. A late seek must never issue its following play.
            Retire();
            throw new TimeoutException("The CD drive did not respond. Reload the disc to try again.");
        }
    }

    private void Retire()
    {
        lock (_disposeGate)
        {
            if (_disposed) return;
            _disposed = true;
            FaultAbandonedWork();
            _mciQueue.Add(new MciWorkItem(() => { CloseCore(); return null; },
                new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously), IsCleanup: true));
            _mciQueue.CompleteAdding();
        }
    }

    public void Dispose()
    {
        MciWorkItem? closeItem = null;
        lock (_disposeGate)
        {
            if (_disposed) return;

            if (Thread.CurrentThread == _mciThread)
            {
                CloseCore();
                _disposed = true;
                _mciQueue.CompleteAdding();
                return;
            }

            closeItem = new MciWorkItem(
                () =>
                {
                    CloseCore();
                    return null;
                },
                new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously), IsCleanup: true);
            _mciQueue.Add(closeItem);
            _disposed = true;
            _mciQueue.CompleteAdding();
        }

        // Both waits are bounded: Dispose runs on the UI thread while a drive that is
        // spinning up (or wedged) can leave a command outstanding for a long time.
        try
        {
            closeItem.Completion.Task.Wait(ShutdownTimeout);
        }
        catch (AggregateException)
        {
            // The close command itself failed; the device is going away regardless.
        }

        // The pump releases its own queue when the final native call returns.
        _mciThread.Join(ShutdownTimeout);
    }

    private sealed class CdTextData
    {
        public string? DiscTitle { get; set; }
        public string? DiscArtist { get; set; }
        public CdTextAvailability Availability { get; set; } = CdTextAvailability.NotOnDisc;
        public Dictionary<int, string> Titles { get; } = new();
        public Dictionary<int, string> Artists { get; } = new();
    }

    private sealed record CdTextPack(
        byte Type,
        int TrackNumber,
        byte SequenceNumber,
        int BlockNumber,
        bool Unicode,
        byte[] Payload);

    private sealed record MciWorkItem(
        Func<object?> Action,
        TaskCompletionSource<object?> Completion,
        bool IsCleanup = false);

    [DllImport("winmm.dll", CharSet = CharSet.Auto)]
    private static extern int mciSendString(string command, StringBuilder? returnValue, int returnLength, IntPtr callback);

    [DllImport("winmm.dll", CharSet = CharSet.Auto)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool mciGetErrorString(int errorCode, StringBuilder errorText, int errorTextSize);

    [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string fileName, uint desiredAccess, uint shareMode,
        IntPtr securityAttributes, uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool DeviceIoControl(SafeFileHandle device, uint controlCode,
        byte[] input, int inputSize, byte[] output, int outputSize, out int bytesReturned, IntPtr overlapped);
}

/// <summary>
/// Whether the disc's own text could be read. A drive that refuses the request tells us
/// nothing, and must not be reported as a disc that simply carries no text.
/// </summary>
public enum CdTextAvailability
{
    NotOnDisc,
    Present,
    Unavailable,
    NoUsableNames
}

public sealed record CdDiscInfo(
    string Title,
    string Artist,
    IReadOnlyList<TrackInfo> Tracks,
    int TrackCount,
    CdTextAvailability CdText,
    CdToc? Toc)
{
    internal CdToc? LookupToc { get; init; }
    public AlbumMetadata? Metadata { get; init; }
    public bool HasCdText => CdText == CdTextAvailability.Present;

    /// <summary>
    /// The disc's own last track number, which is not the last track in
    /// <see cref="Tracks"/> when a data track was filtered off the end.
    /// </summary>
    public int LastTrackNumber => TrackCount;
}

/// <summary>
/// Raw table of contents, in the frame offsets an online lookup is keyed on. MCI reports
/// track lengths but discards the geometry, so this comes from the drive directly.
/// </summary>
public sealed record CdToc
{
    public CdToc(
        int firstTrack,
        int lastTrack,
        int leadOutOffset,
        IReadOnlyList<int> trackOffsets)
    {
        ArgumentNullException.ThrowIfNull(trackOffsets);

        var expectedTrackCount = (long)lastTrack - firstTrack + 1;
        if (firstTrack < 1 || lastTrack > 99 || expectedTrackCount <= 0 ||
            expectedTrackCount != trackOffsets.Count)
            throw new ArgumentException("The track range must match one to 99 track offsets.", nameof(trackOffsets));

        var offsets = trackOffsets.ToArray();
        if (offsets.Any(offset => offset < 0))
            throw new ArgumentException("Track offsets cannot be negative.", nameof(trackOffsets));

        for (var index = 1; index < offsets.Length; index++)
            if (offsets[index] <= offsets[index - 1])
                throw new ArgumentException("Track offsets must be strictly increasing.", nameof(trackOffsets));

        if (leadOutOffset <= offsets[^1] || leadOutOffset > int.MaxValue - 150)
            throw new ArgumentException("The lead-out must follow the final track and allow conversion to absolute frames.", nameof(leadOutOffset));

        FirstTrack = firstTrack;
        LastTrack = lastTrack;
        LeadOutOffset = leadOutOffset;
        TrackOffsets = Array.AsReadOnly(offsets);
    }

    public int FirstTrack { get; }
    public int LastTrack { get; }
    public int LeadOutOffset { get; }
    public IReadOnlyList<int> TrackOffsets { get; }
}

public sealed record CdPlaybackStatus(
    int Track,
    TimeSpan Position,
    bool IsPlaying,
    bool IsPaused)
{
    internal bool UsesDigitalPlayback { get; init; }
    public bool HasEnded { get; init; }
    public static CdPlaybackStatus Stopped { get; } = new(0, TimeSpan.Zero, false, false);
}

public sealed record CdDriveSnapshot(IReadOnlyList<CdDriveOption> Drives, bool IsReliable)
{
    public bool ConfirmsRemoval(string root) => IsReliable && !Drives.Any(drive =>
        drive.IsMediaReady && string.Equals(drive.Root, root, StringComparison.OrdinalIgnoreCase));
}

public sealed record CdDriveOption(string Root, string DisplayName, bool IsMediaReady)
{
    public override string ToString() => DisplayName;
}
