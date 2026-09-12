using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
using System.Threading;

namespace AuroraCDPlayer.Services;

/// <summary>
/// Observes Windows render-endpoint changes. Callbacks deliberately do no COM work and only
/// signal the UI, which debounces the burst of events produced while a Bluetooth device moves
/// through paired, connected, active, and default states.
/// </summary>
internal interface IAudioEndpointMonitor : IDisposable
{
    event EventHandler? EndpointChanged;
    bool TryRegister();
    AudioEndpointSnapshot GetSnapshot();
}

public sealed class AudioEndpointMonitor : IMMNotificationClient, IAudioEndpointMonitor
{
    private readonly object _registrationGate = new();
    private MMDeviceEnumerator? _enumerator;
    private int _disposed;
    private int _registrationInProgress;

    public event EventHandler? EndpointChanged;

    public AudioEndpointMonitor(bool registerImmediately = true)
    {
        if (registerImmediately) TryRegister();
    }

    /// <summary>
    /// Restores notifications if registration failed while the Windows Audio service was
    /// unavailable. Safe to call from each serialized endpoint probe.
    /// </summary>
    public bool TryRegister()
    {
        if (Volatile.Read(ref _disposed) != 0) return false;
        if (Volatile.Read(ref _enumerator) is not null) return true;
        if (Interlocked.CompareExchange(ref _registrationInProgress, 1, 0) != 0) return false;

        MMDeviceEnumerator? candidate = null;
        try
        {
            candidate = new MMDeviceEnumerator();
            candidate.RegisterEndpointNotificationCallback(this);

            lock (_registrationGate)
            {
                if (_disposed == 0)
                {
                    _enumerator = candidate;
                    candidate = null;
                    return true;
                }
            }
            ReleaseEnumerator(candidate);
            return false;
        }
        catch
        {
            if (candidate is not null) ReleaseEnumerator(candidate);
            return false;
        }
        finally
        {
            Volatile.Write(ref _registrationInProgress, 0);
        }
    }

    AudioEndpointSnapshot IAudioEndpointMonitor.GetSnapshot() => GetDefaultRenderEndpoint();

    public static AudioEndpointSnapshot GetDefaultRenderEndpoint()
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            using var device = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            string? name;
            try { name = device.FriendlyName; }
            catch { name = null; }
            return new AudioEndpointSnapshot(
                device.State == DeviceState.Active,
                device.ID,
                name);
        }
        catch
        {
            return AudioEndpointSnapshot.Unavailable;
        }
    }

    public void OnDeviceStateChanged(string deviceId, DeviceState newState) => SignalChange();
    public void OnDeviceAdded(string pwstrDeviceId) => SignalChange();
    public void OnDeviceRemoved(string deviceId) => SignalChange();

    public void OnDefaultDeviceChanged(DataFlow flow, Role role, string defaultDeviceId)
    {
        if (flow == DataFlow.Render && role is Role.Multimedia or Role.Console)
            SignalChange();
    }

    public void OnPropertyValueChanged(string pwstrDeviceId, PropertyKey key) => SignalChange();

    private void SignalChange()
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        try { EndpointChanged?.Invoke(this, EventArgs.Empty); }
        catch { /* Exceptions must never escape a Windows Core Audio callback. */ }
    }

    public void Dispose()
    {
        MMDeviceEnumerator? enumerator;
        lock (_registrationGate)
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            enumerator = _enumerator;
            _enumerator = null;
        }
        if (enumerator is null) return;
        ReleaseEnumerator(enumerator);
    }

    private void ReleaseEnumerator(MMDeviceEnumerator enumerator)
    {
        try { enumerator.UnregisterEndpointNotificationCallback(this); }
        catch { /* Registration may have failed, or the audio service may be shutting down. */ }
        try { enumerator.Dispose(); }
        catch { /* best-effort */ }
    }
}

public sealed record AudioEndpointSnapshot(bool IsAvailable, string? Id, string? Name)
{
    public static AudioEndpointSnapshot Unavailable { get; } = new(false, null, null);
}
