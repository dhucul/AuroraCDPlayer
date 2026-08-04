using System.Diagnostics;
using NAudio.CoreAudioApi;

namespace AuroraCDPlayer.Services;

public static class ProcessAudioSessionService
{
    public static int SetCurrentProcessVolume(double volume)
    {
        var clamped = (float)Math.Clamp(volume, 0d, 1d);
        var changed = 0;

        object? sessionManager = null;
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            using var device = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);

            // Held so it can be released below. The session manager owns an enumerator of
            // its own, and the caller drives this on a retry loop - leaving one per attempt
            // to the finalizer accumulates COM references for as long as the app runs.
            var manager = device.AudioSessionManager;
            sessionManager = manager;
            var sessions = manager.Sessions;
            var processId = (uint)Environment.ProcessId;

            for (var index = 0; index < sessions.Count; index++)
            {
                using var session = sessions[index];
                try
                {
                    if (session.GetProcessID != processId) continue;
                    // One wrapper, one write: the property builds a fresh COM object per read.
                    var simpleVolume = session.SimpleAudioVolume;
                    simpleVolume.Volume = clamped;
                    changed++;
                }
                catch
                {
                    // Audio sessions can disappear while the endpoint is being enumerated.
                }
            }
        }
        catch
        {
            // The playback code retries while Windows is creating the MCI session.
        }
        finally
        {
            // Typed as object so this compiles whether or not the NAudio build in use
            // makes the session manager disposable.
            try { (sessionManager as IDisposable)?.Dispose(); }
            catch { /* best-effort teardown */ }
        }

        return changed;
    }
}
