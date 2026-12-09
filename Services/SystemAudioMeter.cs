using NAudio.CoreAudioApi;
using NAudio.Wave;
using System.Threading;

namespace AuroraCDPlayer.Services;

/// <summary>
/// Meters the PC's own audio output through WASAPI loopback, so the UI can react to whatever
/// is actually being heard — including a physical CD, whose samples the app never sees, since
/// MCI hands the disc straight to the sound card. Exposes the latest RMS level (0..1). It is
/// best-effort: if loopback cannot start (or the render device drops), <see cref="IsRunning"/>
/// stays false and callers fall back to their own behaviour.
/// </summary>
public sealed class SystemAudioMeter : IDisposable
{
    /// <summary>A reading older than this (ms) is treated as silence, not a held level.</summary>
    private const long LevelStaleMs = 200;

    private sealed class CaptureSession(IWaveIn capture)
    {
        public IWaveIn Capture { get; } = capture;
        public float Level;
        public long LastDataTicks = Environment.TickCount64;
    }

    private readonly Func<IWaveIn> _createCapture;
    private CaptureSession? _session;
    private bool _disposed;

    public SystemAudioMeter() : this(() => new WasapiLoopbackCapture()) { }
    internal SystemAudioMeter(Func<IWaveIn> createCapture) => _createCapture = createCapture;

    // Capture ownership is the running state; no separate flag can overwrite a stop callback.
    public bool IsRunning => Volatile.Read(ref _session) is not null;
    public float Level => Volatile.Read(ref _session) is { } session &&
        Environment.TickCount64 - Interlocked.Read(ref session.LastDataTicks) <= LevelStaleMs
            ? Volatile.Read(ref session.Level) : 0;
    public long IdleMs => Volatile.Read(ref _session) is { } session
        ? Environment.TickCount64 - Interlocked.Read(ref session.LastDataTicks) : long.MaxValue;

    public void Restart() { Stop(); Start(); }

    // Lifecycle requests are owned by the UI thread. Callbacks only detach their own session.
    public void Start()
    {
        if (_disposed || IsRunning) return;
        CaptureSession? session = null;
        try
        {
            session = new CaptureSession(_createCapture());
            session.Capture.DataAvailable += OnDataAvailable;
            session.Capture.RecordingStopped += OnRecordingStopped;
            Volatile.Write(ref _session, session);
            session.Capture.StartRecording();
        }
        catch
        {
            if (session is not null && ReferenceEquals(
                Interlocked.CompareExchange(ref _session, null, session), session))
                Release(session.Capture);
        }
    }

    public void Stop()
    {
        var session = Interlocked.Exchange(ref _session, null);
        if (session is not null) Release(session.Capture);
    }

    private void Release(IWaveIn capture)
    {
        capture.DataAvailable -= OnDataAvailable;
        capture.RecordingStopped -= OnRecordingStopped;
        try { capture.StopRecording(); } catch { /* best-effort */ }
        try { capture.Dispose(); } catch { /* best-effort */ }
    }

    private void OnDataAvailable(object? sender, WaveInEventArgs e)
    {
        var session = Volatile.Read(ref _session);
        if (session is null || !ReferenceEquals(sender, session.Capture)) return;
        var format = session.Capture.WaveFormat;

        if (e.Buffer is null || e.BytesRecorded <= 0 || e.BytesRecorded > e.Buffer.Length) return;
        double sumSquares = 0;
        var count = 0;

        // Shared-mode loopback is virtually always 32-bit IEEE float; 16-bit PCM is handled
        // as a fallback in case a device reports it.
        if (format.Encoding == WaveFormatEncoding.IeeeFloat && format.BitsPerSample == 32)
        {
            for (var i = 0; i + 4 <= e.BytesRecorded; i += 4)
            {
                var sample = BitConverter.ToSingle(e.Buffer, i);
                if (!float.IsFinite(sample)) continue;
                sumSquares += (double)sample * sample;
                count++;
            }
        }
        else if (format.Encoding == WaveFormatEncoding.Pcm && format.BitsPerSample == 16)
        {
            for (var i = 0; i + 2 <= e.BytesRecorded; i += 2)
            {
                var sample = BitConverter.ToInt16(e.Buffer, i) / 32768f;
                sumSquares += (double)sample * sample;
                count++;
            }
        }
        else return;

        if (count == 0) return;
        Volatile.Write(ref session.Level, (float)Math.Min(1, Math.Sqrt(sumSquares / count)));
        Interlocked.Exchange(ref session.LastDataTicks, Environment.TickCount64);
    }

    private void OnRecordingStopped(object? sender, StoppedEventArgs e)
    {
        var session = Volatile.Read(ref _session);
        if (session is null || !ReferenceEquals(sender, session.Capture) ||
            !ReferenceEquals(Interlocked.CompareExchange(ref _session, null, session), session)) return;
        // Detach ownership before disposal; a late callback cannot affect a replacement capture.
        _ = Task.Run(() => Release(session.Capture));
    }

    public void Dispose() { _disposed = true; Stop(); }
}
