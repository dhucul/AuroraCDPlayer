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

    private WasapiLoopbackCapture? _capture;
    private float _level;
    private long _lastDataTicks;
    private int _isRunning;

    /// <summary>True while loopback is capturing; false if it never started or has stopped.</summary>
    public bool IsRunning => Volatile.Read(ref _isRunning) != 0;

    /// <summary>
    /// Most recent RMS level (0..1) of the system output, or 0 when not running. Loopback can
    /// stop delivering buffers once the output goes silent; a stale reading would otherwise
    /// freeze the disc at the last level, so anything older than <see cref="LevelStaleMs"/> is
    /// reported as silence.
    /// </summary>
    public float Level =>
        Environment.TickCount64 - Interlocked.Read(ref _lastDataTicks) > LevelStaleMs
            ? 0f
            : Volatile.Read(ref _level);

    /// <summary>
    /// Milliseconds since the last buffer arrived. Loopback only delivers while the output is
    /// rendering, and a capture started during silence never latches onto audio that starts
    /// later — so a large idle time while sound is expected means the capture must be
    /// re-acquired (see <see cref="Restart"/>).
    /// </summary>
    public long IdleMs => Environment.TickCount64 - Interlocked.Read(ref _lastDataTicks);

    /// <summary>Force a fresh capture, to latch onto audio that started after the last Start().</summary>
    public void Restart()
    {
        Stop();
        Start();
    }

    public void Start()
    {
        if (IsRunning) return;
        Stop(); // clear any stale capture left by a dropped device before re-acquiring
        try
        {
            _capture = new WasapiLoopbackCapture();
            _capture.DataAvailable += OnDataAvailable;
            _capture.RecordingStopped += OnRecordingStopped;
            _capture.StartRecording();
            Volatile.Write(ref _isRunning, 1);
            // Grace period: don't count the fresh capture as idle until it has had a chance to
            // deliver, so the re-acquire loop doesn't immediately restart it again.
            Interlocked.Exchange(ref _lastDataTicks, Environment.TickCount64);
        }
        catch
        {
            // No default render device, or loopback unavailable — leave IsRunning false.
            Stop();
        }
    }

    public void Stop()
    {
        Volatile.Write(ref _isRunning, 0);
        Volatile.Write(ref _level, 0f);
        // Atomic grab-and-null so this and a concurrent OnRecordingStopped can't both dispose
        // the same capture — the loser gets null and returns.
        var capture = Interlocked.Exchange(ref _capture, null);
        if (capture is null) return;
        capture.DataAvailable -= OnDataAvailable;
        capture.RecordingStopped -= OnRecordingStopped;
        try { capture.StopRecording(); } catch { /* best-effort */ }
        try { capture.Dispose(); } catch { /* best-effort */ }
    }

    private void OnDataAvailable(object? sender, WaveInEventArgs e)
    {
        if (sender is not WasapiLoopbackCapture capture ||
            !ReferenceEquals(capture, Volatile.Read(ref _capture)))
            return;

        var format = capture.WaveFormat;

        double sumSquares = 0;
        var count = 0;

        // Shared-mode loopback is virtually always 32-bit IEEE float; 16-bit PCM is handled
        // as a fallback in case a device reports it.
        if (format.Encoding == WaveFormatEncoding.IeeeFloat && format.BitsPerSample == 32)
        {
            for (var i = 0; i + 4 <= e.BytesRecorded; i += 4)
            {
                var sample = BitConverter.ToSingle(e.Buffer, i);
                sumSquares += (double)sample * sample;
                count++;
            }
        }
        else if (format.BitsPerSample == 16)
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
        Volatile.Write(ref _level, (float)Math.Sqrt(sumSquares / count));
        Interlocked.Exchange(ref _lastDataTicks, Environment.TickCount64);
    }

    private void OnRecordingStopped(object? sender, StoppedEventArgs e)
    {
        if (sender is not WasapiLoopbackCapture stopped ||
            !ReferenceEquals(
                Interlocked.CompareExchange(ref _capture, null, stopped),
                stopped))
            return;

        // Fires on an unexpected stop — the output device was toggled, disabled, or changed
        // (our own Stop() unsubscribes first, so it never lands here). Tear the dead capture
        // down so a later Start()/Restart() re-acquires cleanly; the atomic exchange stops a
        // concurrent Stop() and this handler both disposing it. Dispose off the capture thread
        // to avoid re-entering it. Re-acquisition is driven by the Timer_Tick loop.
        //
        // The flag is only cleared if the slot is still empty. The exchange above and this
        // write are not one transaction, so a Start() that lands between them installs a
        // live capture and sets _isRunning = 1 - clearing it unconditionally would then
        // report "stopped" over a working capture, and the next tick would tear that
        // perfectly good capture down and re-acquire, churning the audio device.
        if (Volatile.Read(ref _capture) is null)
        {
            Volatile.Write(ref _isRunning, 0);
            Volatile.Write(ref _level, 0f);
        }
        stopped.DataAvailable -= OnDataAvailable;
        stopped.RecordingStopped -= OnRecordingStopped;
        Task.Run(() => { try { stopped.Dispose(); } catch { /* best-effort */ } });
    }

    public void Dispose() => Stop();
}
