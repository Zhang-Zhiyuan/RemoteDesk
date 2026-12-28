namespace RemoteDesk;

internal enum HostPowerState { Disabled, Stopped, Battery, Unknown, Active, Unavailable }

// Owned by the UI thread. User-initiated sleep invalidates a Windows power
// request even though its handle is still open. Recreate it on resume.
internal sealed class WindowsHostPower(Func<IDisposable?> acquire) : IDisposable
{
    private IDisposable? _request;

    internal HostPowerState Update(bool enabled, bool listening, PowerLineStatus power, bool resumed = false)
    {
        if (resumed || !enabled || !listening || power != PowerLineStatus.Online) Dispose();
        if (!enabled) return HostPowerState.Disabled;
        if (!listening) return HostPowerState.Stopped;
        if (power == PowerLineStatus.Offline) return HostPowerState.Battery;
        if (power != PowerLineStatus.Online) return HostPowerState.Unknown;
        _request ??= acquire();
        return _request == null ? HostPowerState.Unavailable : HostPowerState.Active;
    }

    public void Dispose()
    {
        _request?.Dispose();
        _request = null;
    }
}
