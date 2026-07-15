using System.Diagnostics;
using NAudio.CoreAudioApi;

namespace AuroraCDPlayer.Services;

public static class ProcessAudioSessionService
{
    public static int SetCurrentProcessVolume(double volume)
    {
        var clamped = (float)Math.Clamp(volume, 0d, 1d);
        var changed = 0;

        try
        {
            using var enumerator = new MMDeviceEnumerator();
            using var device = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            var sessions = device.AudioSessionManager.Sessions;
            var processId = (uint)Environment.ProcessId;

            for (var index = 0; index < sessions.Count; index++)
            {
                var session = sessions[index];
                try
                {
                    if (session.GetProcessID != processId) continue;
                    session.SimpleAudioVolume.Volume = clamped;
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

        return changed;
    }

    public static bool TryGetCurrentProcessVolume(out float volume)
    {
        volume = 0;

        try
        {
            using var enumerator = new MMDeviceEnumerator();
            using var device = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            var sessions = device.AudioSessionManager.Sessions;
            var processId = (uint)Environment.ProcessId;

            for (var index = 0; index < sessions.Count; index++)
            {
                var session = sessions[index];
                try
                {
                    if (session.GetProcessID != processId) continue;
                    volume = session.SimpleAudioVolume.Volume;
                    return true;
                }
                catch
                {
                    // Keep looking in case another session for this process is live.
                }
            }
        }
        catch
        {
            // No usable render endpoint/session is available.
        }

        return false;
    }
}
