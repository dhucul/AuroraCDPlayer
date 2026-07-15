using NAudio.Wave;
using System.IO;

namespace AuroraCDPlayer.Services;

public sealed class AudioPlayerService : IDisposable
{
    private IWavePlayer? _output;
    private WaveStream? _reader;
    private bool _stopRequested;

    public event EventHandler? PlaybackEnded;

    public bool IsPlaying => _output?.PlaybackState == PlaybackState.Playing;
    public bool IsPaused => _output?.PlaybackState == PlaybackState.Paused;
    public TimeSpan Position => _reader?.CurrentTime ?? TimeSpan.Zero;
    public TimeSpan Duration => _reader?.TotalTime ?? TimeSpan.Zero;
    public float Volume { get; private set; } = 0.8f;

    public TimeSpan GetDuration(string filePath)
    {
        using var reader = CreateReader(filePath);
        return reader.TotalTime;
    }

    public void Play(string filePath)
    {
        Stop();
        _stopRequested = false;
        _reader = CreateReader(filePath);
        _output = new WaveOutEvent { DesiredLatency = 120, Volume = Volume };
        _output.PlaybackStopped += OnPlaybackStopped;
        _output.Init(_reader);
        _output.Play();
    }

    public void Pause() => _output?.Pause();
    public void Resume() => _output?.Play();

    public void Stop()
    {
        _stopRequested = true;
        if (_output is not null)
        {
            _output.PlaybackStopped -= OnPlaybackStopped;
            _output.Stop();
            _output.Dispose();
            _output = null;
        }

        _reader?.Dispose();
        _reader = null;
    }

    public void Seek(TimeSpan position)
    {
        if (_reader is null) return;
        _reader.CurrentTime = position < TimeSpan.Zero
            ? TimeSpan.Zero
            : position > _reader.TotalTime ? _reader.TotalTime : position;
    }

    public void SetVolume(double volume)
    {
        Volume = (float)Math.Clamp(volume, 0, 1);
        if (_output is not null) _output.Volume = Volume;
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
        if (!_stopRequested && e.Exception is null)
            PlaybackEnded?.Invoke(this, EventArgs.Empty);
    }

    public void Dispose() => Stop();
}
