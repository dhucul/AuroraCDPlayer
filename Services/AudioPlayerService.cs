using NAudio;
using NAudio.Wave;
using System.IO;
using System.Runtime.InteropServices;

namespace AuroraCDPlayer.Services;

public sealed class AudioPlayerService : IDisposable
{
    private readonly Func<IWavePlayer> _createOutput;
    private readonly Func<string, WaveStream> _createReader;

    public AudioPlayerService() : this(() => new WaveOutEvent { DesiredLatency = 120 }, CreateReader) { }
    internal AudioPlayerService(Func<IWavePlayer> createOutput, Func<string, WaveStream> createReader)
    {
        _createOutput = createOutput;
        _createReader = createReader;
    }

    private readonly object _sessionGate = new();
    private PlaybackSession? _session;
    private long _nextSessionId;

    public event Action<AudioPlaybackEnded>? PlaybackEnded;
    public event Action<AudioPlaybackFailure>? PlaybackFailed;

    public bool IsPlaying => ReadOutputState() == PlaybackState.Playing;
    public bool IsPaused => ReadOutputState() == PlaybackState.Paused;
    public TimeSpan Position => ReadReader(static reader => reader.CurrentTime);
    public TimeSpan Duration => ReadReader(static reader => reader.TotalTime);
    public float Volume { get; private set; } = 0.8f;

    public TimeSpan GetDuration(string filePath)
    {
        using var reader = _createReader(filePath);
        return reader.TotalTime;
    }

    /// <summary>
    /// Starts a new playback session and returns its identity. Reader/decoder failures retain
    /// their original type; failures after the reader is ready are wrapped as output failures
    /// so the UI does not mistake a missing or corrupt file for disconnected speakers.
    /// </summary>
    public long Play(string filePath, TimeSpan? position = null)
    {
        Stop();

        WaveStream? reader = null;
        try
        {
            reader = _createReader(filePath);
            if (position is not null)
                reader.CurrentTime = ClampPosition(reader, position.Value);
        }
        catch
        {
            try { reader?.Dispose(); } catch { /* best-effort */ }
            throw;
        }

        IWavePlayer? output = null;
        PlaybackSession? session = null;
        var installed = false;
        try
        {
            output = _createOutput();
            output.Init(reader);
            output.Volume = Volume;

            session = new PlaybackSession(
                Interlocked.Increment(ref _nextSessionId),
                filePath,
                output,
                reader);
            output.PlaybackStopped += OnPlaybackStopped;
            InstallSession(session);
            installed = true;
            output.Play();
            return session.Id;
        }
        catch (Exception error)
        {
            if (session is not null)
            {
                if (installed)
                {
                    var owned = TryTakeSession(session);
                    if (owned is not null) DisposeSession(owned, stopOutput: true);
                }
                else
                {
                    DisposeSession(session, stopOutput: true);
                }
            }
            else
            {
                DisposeUninstalled(output, reader);
            }

            throw new AudioOutputException("The default audio output could not be opened.", error);
        }
    }

    public void Pause() => ControlOutput(static output => output.Pause());
    public void Resume() => ControlOutput(static output => output.Play());

    public void Stop()
    {
        var session = TakeCurrentSession();
        if (session is not null) DisposeSession(session, stopOutput: true);
    }

    public void Seek(TimeSpan position)
    {
        lock (_sessionGate)
        {
            if (_session is not { } session) return;
            try
            {
                session.Reader.CurrentTime = ClampPosition(session.Reader, position);
            }
            catch (ObjectDisposedException)
            {
                // Defensive only: owned readers are never disposed while still installed.
            }
        }
    }

    public void SetVolume(double volume)
    {
        Volume = (float)Math.Clamp(volume, 0, 1);
        ControlOutput(output => output.Volume = Volume);
    }

    private PlaybackState ReadOutputState()
    {
        lock (_sessionGate)
        {
            if (_session is not { } session) return PlaybackState.Stopped;
            try { return session.Output.PlaybackState; }
            catch (ObjectDisposedException) { return PlaybackState.Stopped; }
        }
    }

    private TimeSpan ReadReader(Func<WaveStream, TimeSpan> get)
    {
        lock (_sessionGate)
        {
            if (_session is not { } session) return TimeSpan.Zero;
            try { return get(session.Reader); }
            catch (ObjectDisposedException) { return TimeSpan.Zero; }
        }
    }

    private static WaveStream CreateReader(string filePath)
    {
        var extension = Path.GetExtension(filePath).ToLowerInvariant();
        return extension == ".flac"
            ? new FlacReader(filePath)
            : new AudioFileReader(filePath);
    }

    private sealed class FlacReader : MediaFoundationReader
    {
        private readonly long _decodedLength;
        public FlacReader(string path) : base(path)
        {
            if (base.Length > 0) return;
            try
            {
                using var file = File.OpenRead(path);
                Span<byte> header = stackalloc byte[42];
                file.ReadExactly(header);
                if (!header[..4].SequenceEqual("fLaC"u8) || (header[4] & 127) != 0 ||
                    header[5] != 0 || header[6] != 0 || header[7] != 34 || file.Length <= 42) return;
                var info = System.Buffers.Binary.BinaryPrimitives.ReadUInt64BigEndian(header[18..]);
                var rate = (long)(info >> 44);
                var samples = (long)(info & 0xFFFFFFFFFUL);
                if (rate == WaveFormat.SampleRate) _decodedLength = samples * WaveFormat.BlockAlign;
            }
            catch (IOException) { /* Duration is optional for streams without readable metadata. */ }
            catch (UnauthorizedAccessException) { /* Playback can still use the open decoder. */ }
        }

        public override long Length => base.Length > 0 ? base.Length : _decodedLength;
    }

    private static TimeSpan ClampPosition(WaveStream reader, TimeSpan position) =>
        position < TimeSpan.Zero
            ? TimeSpan.Zero
            : position > reader.TotalTime ? reader.TotalTime : position;

    private void ControlOutput(Action<IWavePlayer> command)
    {
        IWavePlayer? failedOutput = null;
        Exception? failure = null;

        lock (_sessionGate)
        {
            if (_session is not { } session) return;
            try
            {
                command(session.Output);
            }
            catch (Exception error)
            {
                failedOutput = session.Output;
                failure = error;
            }
        }

        if (failedOutput is not null && failure is not null)
            HandleUnexpectedStop(failedOutput, failure, AudioPlaybackFailureKind.OutputDevice);
    }

    private void OnPlaybackStopped(object? sender, StoppedEventArgs e)
    {
        if (sender is not IWavePlayer output) return;
        var kind = e.Exception is not null && IsOutputDeviceError(e.Exception)
            ? AudioPlaybackFailureKind.OutputDevice
            : AudioPlaybackFailureKind.Media;
        HandleUnexpectedStop(output, e.Exception, kind);
    }

    private void HandleUnexpectedStop(
        IWavePlayer output,
        Exception? error,
        AudioPlaybackFailureKind failureKind)
    {
        var session = TryTakeSession(output);
        if (session is null) return;

        // This callback now owns the detached reader, so its position cannot suddenly come
        // from a newer Play() while the old output is reporting its final event.
        var position = ReadPosition(session.Reader);
        DisposeSession(session, stopOutput: false);

        if (error is not null)
        {
            try
            {
                PlaybackFailed?.Invoke(new AudioPlaybackFailure(
                    session.Id,
                    session.FilePath,
                    error,
                    position,
                    failureKind));
            }
            catch
            {
                // Subscriber failures must not escape NAudio's callback thread.
            }
            return;
        }

        try { PlaybackEnded?.Invoke(new AudioPlaybackEnded(session.Id, session.FilePath)); }
        catch { /* Subscriber failures must not escape NAudio's callback thread. */ }
    }

    private void InstallSession(PlaybackSession session)
    {
        lock (_sessionGate)
        {
            if (_session is not null)
                throw new InvalidOperationException("A playback session is already active.");
            _session = session;
        }
    }

    private PlaybackSession? TakeCurrentSession()
    {
        lock (_sessionGate)
        {
            var session = _session;
            _session = null;
            return session;
        }
    }

    private PlaybackSession? TryTakeSession(PlaybackSession expected)
    {
        lock (_sessionGate)
        {
            if (!ReferenceEquals(_session, expected)) return null;
            _session = null;
            return expected;
        }
    }

    private PlaybackSession? TryTakeSession(IWavePlayer expectedOutput)
    {
        lock (_sessionGate)
        {
            if (_session is not { } session ||
                !ReferenceEquals(session.Output, expectedOutput))
                return null;
            _session = null;
            return session;
        }
    }

    private void DisposeSession(PlaybackSession session, bool stopOutput)
    {
        session.Output.PlaybackStopped -= OnPlaybackStopped;
        if (stopOutput)
        {
            try { session.Output.Stop(); }
            catch { /* The audio endpoint may already be unavailable. */ }
        }
        try { session.Output.Dispose(); }
        catch { /* Best-effort endpoint teardown. */ }
        try { session.Reader.Dispose(); }
        catch { /* Best-effort stream teardown. */ }
    }

    private static void DisposeUninstalled(IWavePlayer? output, WaveStream reader)
    {
        if (output is not null)
        {
            try { output.Stop(); } catch { /* best-effort */ }
            try { output.Dispose(); } catch { /* best-effort */ }
        }
        try { reader.Dispose(); } catch { /* best-effort */ }
    }

    private static TimeSpan ReadPosition(WaveStream reader)
    {
        try { return reader.CurrentTime; }
        catch (Exception) { return TimeSpan.Zero; } // Position is optional during terminal cleanup.
    }

    private static bool IsOutputDeviceError(Exception error)
    {
        if (error is AudioOutputException or MmException) return true;
        if (error is not COMException com) return false;

        // WASAPI device invalidated, Windows Audio service stopped, or resources invalidated.
        return com.HResult is unchecked((int)0x88890004) or
                              unchecked((int)0x88890010) or
                              unchecked((int)0x88890026);
    }

    public void Dispose() => Stop();

    private sealed record PlaybackSession(
        long Id,
        string FilePath,
        IWavePlayer Output,
        WaveStream Reader);
}

public enum AudioPlaybackFailureKind
{
    Media,
    OutputDevice
}

public sealed record AudioPlaybackEnded(long SessionId, string FilePath);

public sealed record AudioPlaybackFailure(
    long SessionId,
    string FilePath,
    Exception Error,
    TimeSpan Position,
    AudioPlaybackFailureKind Kind);

public sealed class AudioOutputException(string message, Exception innerException)
    : Exception(message, innerException);
