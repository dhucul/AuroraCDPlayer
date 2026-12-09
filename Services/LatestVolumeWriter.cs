namespace AuroraCDPlayer.Services;

/// <summary>One writer owns all session-volume side effects, including creation retries.</summary>
internal sealed class LatestVolumeWriter(Func<double, int> write, int attempts = 12, int delayMs = 125) : IDisposable
{
    private readonly object _gate = new();
    private double _desired;
    private bool _watchForSessions;
    private long _version;
    private bool _running;
    private bool _disposed;
    private Task _completion = Task.CompletedTask;
    internal Task Completion { get { lock (_gate) return _completion; } }

    public void Request(double volume, bool watchForSessions = false)
    {
        lock (_gate)
        {
            if (_disposed) return;
            _desired = Math.Clamp(volume, 0, 1);
            _watchForSessions = watchForSessions;
            _version++;
            if (_running) return;
            _running = true;
            _completion = Task.Run(RunAsync);
        }
    }

    private async Task RunAsync()
    {
        long observed = -1;
        var remaining = 0;
        while (true)
        {
            double volume;
            bool watchForSessions;
            lock (_gate)
            {
                if (_disposed || (observed == _version && remaining == 0))
                {
                    _running = false;
                    return;
                }
                if (observed != _version) { observed = _version; remaining = Math.Max(1, attempts); }
                volume = _desired;
                watchForSessions = _watchForSessions;
            }
            try { if (write(volume) > 0 && !watchForSessions) remaining = 1; }
            catch { /* Disappearing Windows sessions are retried within the creation window. */ }
            remaining--;
            if (remaining > 0) await Task.Delay(delayMs).ConfigureAwait(false);
        }
    }

    public void Dispose() { lock (_gate) _disposed = true; }
}
