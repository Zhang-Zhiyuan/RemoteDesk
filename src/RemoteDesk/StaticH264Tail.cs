namespace RemoteDesk;

// WGC may go silent immediately after the last change. Keep at most one
// independent frame until a newer surface arrives or the normal TCP admission
// checks let it through. A new surface wakes the same mailbox immediately.
internal sealed class StaticH264Tail : IDisposable
{
    private FfmpegDesktopH264Frame? _pending;
    private int _retryDelay;
    internal bool Retrying { get; private set; }
    internal int WaitMilliseconds => _pending is null ? Timeout.Infinite : _retryDelay;

    internal readonly struct FrameScope(StaticH264Tail owner, FfmpegDesktopH264Frame frame) : IDisposable
    {
        public void Dispose()
        {
            if (owner._pending != frame) frame.Dispose();
        }
    }

    internal FrameScope Own(FfmpegDesktopH264Frame frame) => new(this, frame);

    // A direct viewer can advertise UDP while sending video over TCP, e.g.
    // during handshake, after fallback or when only UDP input remains active.
    internal static bool CanDefer(FfmpegDesktopCaptureBackend backend, int gopLength,
        RemoteDeviceCapabilities capabilities, bool udpVideoActive) =>
        !udpVideoActive && backend == FfmpegDesktopCaptureBackend.WindowsGraphicsCaptureMonitor &&
        gopLength == 1 && capabilities.HasFlag(RemoteDeviceCapabilities.ReliableVideoFeedback);

    internal bool ShouldTransmitIndependent(InteractiveH264FrameController controller,
        long producedAt, long lastInputAt, bool udpVideoActive)
    {
        // Retesting a skipped frame against the same source timestamp would
        // reject it forever. The normal TCP pacing and credit checks still run.
        return Retrying ? !udpVideoActive :
            controller.ShouldTransmitFrame(producedAt, lastInputAt, udpVideoActive);
    }

    internal void Defer(FfmpegDesktopH264Frame frame)
    {
        _pending = frame;
        _retryDelay = Retrying ? Math.Min(250, _retryDelay * 2) : 50;
    }

    internal FfmpegDesktopH264Frame? Select(FfmpegDesktopH264Frame? fresh, bool running)
    {
        var pending = _pending;
        _pending = null;
        Retrying = pending != null && fresh == null && running;
        if (Retrying) return pending;
        pending?.Dispose();
        return fresh;
    }

    internal void DisposePending()
    {
        _pending?.Dispose();
        _pending = null;
        Retrying = false;
    }

    public void Dispose() => DisposePending();
}
