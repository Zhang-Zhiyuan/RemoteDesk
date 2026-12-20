namespace RemoteDesk;

// WGC may go silent immediately after the last change. Keep at most one
// independent frame until a newer surface arrives or the normal TCP admission
// checks let it through. A new surface wakes the same mailbox immediately.
internal sealed class StaticH264Tail : IDisposable
{
    private FfmpegDesktopH264Frame? _pending;
    private CancellationToken _credit;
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

    internal void Defer(FfmpegDesktopH264Frame frame, CancellationToken credit = default)
    {
        _pending = frame;
        _credit = credit;
        _retryDelay = Retrying ? Math.Min(250, _retryDelay * 2) : 50;
    }

    internal ValueTask<FfmpegDesktopH264Frame?> ReadLatestAsync(
        FfmpegDesktopH264Capture capture, CancellationToken ct) =>
        _credit.CanBeCanceled
            ? ReadWithCreditAsync(capture.ReadLatestFrameAsync, ct)
            : capture.ReadLatestFrameAsync(WaitMilliseconds, ct);

    // Only a rejected TCP reservation can wake this wait. Keep one mailbox
    // reader so a late read cannot consume a new surface after an ACK wins.
    internal async ValueTask<FfmpegDesktopH264Frame?> ReadWithCreditAsync(
        Func<int, CancellationToken, ValueTask<FfmpegDesktopH264Frame?>> read, CancellationToken ct)
    {
        var credit = _credit;
        ct.ThrowIfCancellationRequested();
        FfmpegDesktopH264Frame? fresh;
        if (credit.IsCancellationRequested)
            fresh = await read(0, ct).ConfigureAwait(false);
        else
        {
            using var wake = CancellationTokenSource.CreateLinkedTokenSource(ct, credit);
            try { fresh = await read(WaitMilliseconds, wake.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (credit.IsCancellationRequested && !ct.IsCancellationRequested)
            {
                // The ACK and a newer surface may have arrived together.
                fresh = await read(0, ct).ConfigureAwait(false);
            }
        }

        if (!ct.IsCancellationRequested) return fresh;
        fresh?.Dispose();
        throw new OperationCanceledException(ct);
    }

    internal FfmpegDesktopH264Frame? Select(FfmpegDesktopH264Frame? fresh, bool running)
    {
        var pending = _pending;
        _pending = null;
        _credit = default;
        Retrying = pending != null && fresh == null && running;
        if (Retrying) return pending;
        pending?.Dispose();
        return fresh;
    }

    internal void DisposePending()
    {
        _pending?.Dispose();
        _pending = null;
        _credit = default;
        Retrying = false;
    }

    public void Dispose() => DisposePending();
}
