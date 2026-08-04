using NAudio.Wave;
using System.IO;

namespace AuroraCDPlayer.Services;

public sealed class AudioPlayerService : IDisposable
{
    private IWavePlayer? _output;
    private WaveStream? _reader;
    private bool _stopRequested;

    public event EventHandler? PlaybackEnded;
    public event Action<Exception>? PlaybackFailed;

    public bool IsPlaying => _output?.PlaybackState == PlaybackState.Playing;
    public bool IsPaused => _output?.PlaybackState == PlaybackState.Paused;
    public TimeSpan Position => Read(static reader => reader.CurrentTime);
    public TimeSpan Duration => Read(static reader => reader.TotalTime);
    public float Volume { get; private set; } = 0.8f;

    public TimeSpan GetDuration(string filePath)
    {
        using var reader = CreateReader(filePath);
        return reader.TotalTime;
    }

    public void Play(string filePath)
    {
        Stop();
        try
        {
            _stopRequested = false;
            _reader = CreateReader(filePath);
            _output = new WaveOutEvent { DesiredLatency = 120, Volume = Volume };
            _output.PlaybackStopped += OnPlaybackStopped;
            _output.Init(_reader);
            _output.Play();
        }
        catch
        {
            Stop();
            throw;
        }
    }

    public void Pause() => _output?.Pause();
    public void Resume() => _output?.Play();

    public void Stop()
    {
        _stopRequested = true;

        var output = _output;
        var reader = _reader;
        _output = null;
        _reader = null;

        if (output is not null)
        {
            output.PlaybackStopped -= OnPlaybackStopped;
            try { output.Stop(); }
            catch { /* The audio endpoint may already be unavailable. */ }
            try { output.Dispose(); }
            catch { /* Best-effort teardown. */ }
        }

        try { reader?.Dispose(); }
        catch { /* Best-effort teardown. */ }
    }

    public void Seek(TimeSpan position)
    {
        // Same single-read-then-guard shape as Read(): playback can stop underneath a seek.
        var reader = _reader;
        if (reader is null) return;
        try
        {
            reader.CurrentTime = position < TimeSpan.Zero
                ? TimeSpan.Zero
                : position > reader.TotalTime ? reader.TotalTime : position;
        }
        catch (ObjectDisposedException)
        {
            // The stream was torn down while we were seeking; nothing to seek.
        }
    }

    public void SetVolume(double volume)
    {
        Volume = (float)Math.Clamp(volume, 0, 1);
        if (_output is not null) _output.Volume = Volume;
    }

    /// <summary>
    /// Reads a property of the live reader. Stop() clears the field and only then disposes
    /// the stream, so a caller that grabbed the reference in between would otherwise
    /// dereference a disposed WaveStream. Both the single field read and the catch are
    /// load-bearing: the UI polls this on every timer tick.
    /// </summary>
    private TimeSpan Read(Func<WaveStream, TimeSpan> get)
    {
        var reader = _reader;
        if (reader is null) return TimeSpan.Zero;
        try { return get(reader); }
        catch (ObjectDisposedException) { return TimeSpan.Zero; }
    }

    private static WaveStream CreateReader(string filePath)
    {
        var extension = Path.GetExtension(filePath).ToLowerInvariant();
        return extension == ".flac"
            ? new MediaFoundationReader(filePath)
            : new AudioFileReader(filePath);
    }

    private void OnPlaybackStopped(object? sender, StoppedEventArgs e)
    {
        if (!ReferenceEquals(sender, _output) ||
            _stopRequested)
            return;

        var error = e.Exception;
        Stop();

        if (error is not null)
        {
            PlaybackFailed?.Invoke(error);
            return;
        }

        PlaybackEnded?.Invoke(this, EventArgs.Empty);
    }

    public void Dispose() => Stop();
}
