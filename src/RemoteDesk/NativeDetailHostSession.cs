using System.Diagnostics;
using System.Net.Sockets;
using RemoteDesk.NativeDetail;

namespace RemoteDesk;

// Starts/stops a single driver owner outside all socket/input callbacks.
internal sealed class NativeDetailHostSession : IAsyncDisposable
{
    private readonly CancellationTokenSource _stop = new();
    private readonly Action _selectionChanged;
    private readonly Action<string> _log;
    private readonly RemoteInteractionActivity _input;
    private readonly Func<NativeCaptureProfile, NativeCaptureProfile> _adjustProfile;
    private readonly Task _manager;
    private readonly object _requestGate = new();
    private NativeDetailRequest? _request;
    private NativeCaptureProfile? _profile;
    private NativeDetailCaptureWorker? _worker;
    // A healthy detail encoder already produces independent H.264 frames.
    // Retain only its base output until FFmpeg has a first frame, never its tiles.
    private sealed record Handoff(NativeDetailCaptureWorker Worker, NativeDetailRequest Source, long Until);
    private Handoff? _handoff;
    internal NativeDetailCaptureWorker? HandoffWorker => Volatile.Read(ref _handoff)?.Worker;
    private NativeDetailRequest? CaptureRequest()
    {
        var request = Request;
        return request is { Enabled: true } ? request : Volatile.Read(ref _handoff)?.Source;
    }

    // Called under _requestGate before withdrawing the active request.
    private bool RetainBase()
    {
        if (_handoff is not null) return true;
        if (Worker is not { IsReady: true } worker || Request is not { Enabled: true } source ||
            worker.LatestManifest?.Context != source.Context) return false;
        Volatile.Write(ref _handoff, new Handoff(worker, source,
            VideoFeedbackClock.NowMilliseconds + (long)RemoteHostServer.HardwareH264ProbeDeadline.TotalMilliseconds));
        return true;
    }

    internal void EndHandoff(NativeDetailCaptureWorker worker)
    {
        lock (_requestGate)
        {
            if (HandoffWorker != worker) return;
            worker.Stop();
            Volatile.Write(ref _handoff, null);
        }
    }
    private long _sequence;
    private int _disposed;
    private long _retryAt;
    private NativeDetailFeedback? _receipt;
    internal bool DatagramBase { get => Volatile.Read(ref _datagramBase); set => Volatile.Write(ref _datagramBase, value); }
    private bool _datagramBase;
    internal NativeDetailUdpLinkBudget UdpLink { get; } = new();
    private Task<bool> _udpChunkWrite = Task.FromResult(false);
    // Only the capture sender enters here. Once a fragment has acquired the lock and begun
    // its socket write, keep sending UDP bases independently. Never enqueue another writer.
    internal bool TryWriteUdpChunk(NetworkStream stream, byte[] payload, SecureSession session, SemaphoreSlim writeLock,
        Func<bool> mayWrite, CancellationToken token)
    {
        if (!_udpChunkWrite.IsCompleted) return false;
        _udpChunkWrite.GetAwaiter().GetResult();
        _udpChunkWrite = Protocol.TryWriteNativeChunkAsync(stream, payload, session, writeLock, mayWrite,
            () => UdpLink.RecordChunk(payload.Length + 25), token, datagramBase: true);
        return !_udpChunkWrite.IsCompleted || _udpChunkWrite.GetAwaiter().GetResult();
    }
    internal long DetailBitsPerSecond(long now, int wireBytes = 0)
    {
        bool extended = Request?.Extended == true, udp = DatagramBase;
        if (wireBytes == 0) wireBytes = (extended && !udp ? DetailWire.NarrowLinkChunkBytes : 512) +
            DetailWire.ChunkHeaderBytes + DetailWire.OuterRecordBytes;
        return udp ? UdpLink.DetailBitsPerSecond(now, wireBytes, extended) : Link.DetailBitsPerSecond(now, wireBytes, extended);
    }
    internal void ObserveFeedback(NativeDetailFeedback feedback, bool datagramBase = false)
    {
        long now = VideoFeedbackClock.NowMilliseconds;
        bool accepted = datagramBase ? UdpLink.Observe(feedback, now) : Link.Observe(feedback, now);
        if (accepted && DatagramBase == datagramBase) Volatile.Write(ref _receipt, feedback);
    }
    internal NativeDetailHostSession(Action selectionChanged, RemoteInteractionActivity input, Action<string> log,
        Func<NativeCaptureProfile, NativeCaptureProfile>? adjustProfile = null)
    {
        _selectionChanged = selectionChanged; _input = input; _log = log;
        _adjustProfile = adjustProfile ?? (profile => profile); _manager = Task.Run(ManageAsync);
    }
    internal NativeDetailLinkBudget Link { get; } = new();
    internal NativeDetailRequest? Request => Volatile.Read(ref _request);
    internal NativeDetailCaptureWorker? Worker => Volatile.Read(ref _worker);
    internal bool MayStart => VideoFeedbackClock.NowMilliseconds >= Interlocked.Read(ref _retryAt);
    internal void Suspend(string reason)
    {
        lock (_requestGate)
        {
            if (!RetainBase()) Worker?.Stop();
            Interlocked.Exchange(ref _retryAt, VideoFeedbackClock.NowMilliseconds + 30_000);
        }
        _log(reason);
        if (Volatile.Read(ref _disposed) == 0) _selectionChanged();
    }
    internal void Configure(NativeCaptureProfile? profile) => Volatile.Write(ref _profile, profile);
    internal bool Interacting => _input.LastActivityAt > 0 &&
        Stopwatch.GetElapsedTime(_input.LastActivityAt).TotalMilliseconds < 300;
    internal bool CanEnhance => HandoffWorker is null && !Interacting && DetailBitsPerSecond(VideoFeedbackClock.NowMilliseconds) > 0;
    internal bool Accept(NativeDetailRequest request)
    {
        request.Context.Validate(); request.Viewport.Validate(request.Context);
        bool resume;
        lock (_requestGate)
        {
            if (_disposed != 0 || (_request is { } prior && (request.Context.Epoch < prior.Context.Epoch ||
                (request.Context.Epoch == prior.Context.Epoch && request.Context.Request <= prior.Context.Request)))) return false;
            if (!request.Enabled) RetainBase();
            resume = request.Enabled && MayStart && _handoff is not null;
            Volatile.Write(ref _request, request);
            if (resume) Volatile.Write(ref _handoff, null);
        }
        if (resume) _selectionChanged();
        return true;
    }
    private async Task ManageAsync()
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                NativeCaptureProfile? profile = Volatile.Read(ref _profile);
                if (profile is not null) profile = _adjustProfile(profile);
                NativeDetailRequest? request = Request;
                bool wanted = profile is not null && request is { Enabled: true } &&
                    profile.NativeSize.Width == request.Context.Width && profile.NativeSize.Height == request.Context.Height;
                NativeDetailCaptureWorker? worker = Worker;
                bool canStart = MayStart;
                var handoff = Volatile.Read(ref _handoff);
                if (worker is not null && handoff?.Worker == worker)
                {
                    if (worker.Profile == profile && worker.IsReady && VideoFeedbackClock.NowMilliseconds < handoff.Until)
                    {
                        await Task.Delay(25, _stop.Token).ConfigureAwait(false);
                        continue;
                    }
                    EndHandoff(worker);
                }
                if (worker is not null && (!wanted || !canStart || worker.Profile != profile || worker.Completion.IsCompleted))
                {
                    bool wasReady = worker.IsReady;
                    Volatile.Write(ref _worker, null); worker.Stop();
                    if (wasReady) _selectionChanged();
                    await worker.Completion.ConfigureAwait(false);
                    if (worker.Failure is { } failure)
                    {
                        Interlocked.Exchange(ref _retryAt, worker.HelperLost ? long.MaxValue : VideoFeedbackClock.NowMilliseconds + 30_000);
                        _log("原生补清硬件不可用，保留正常画面：" + failure);
                        if (!wasReady) _selectionChanged();
                    }
                    // A display change or disconnect can arrive during shutdown.
                    // Re-read the request, profile and retry deadline before launching.
                    continue;
                }
                if (wanted && worker is null && MayStart)
                {
                    var next = new NativeDetailCaptureWorker(profile!, Interlocked.Read(ref _sequence), CaptureRequest,
                        () => CanEnhance, () => HandoffWorker is null && !Interacting, () => Volatile.Read(ref _receipt),
                        value => Interlocked.Exchange(ref _sequence, value),
                        () => { if (Volatile.Read(ref _disposed) == 0) _selectionChanged(); }, _input);
                    Volatile.Write(ref _worker, next);
                }
                await Task.Delay(25, _stop.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        finally
        {
            NativeDetailCaptureWorker? worker = Interlocked.Exchange(ref _worker, null);
            if (worker is not null) { worker.Stop(); await worker.Completion.ConfigureAwait(false); }
        }
    }
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _stop.Cancel();
        try { await _manager.ConfigureAwait(false); await _udpChunkWrite.ConfigureAwait(false); }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or IOException) { }
        finally { _stop.Dispose(); }
    }
}
