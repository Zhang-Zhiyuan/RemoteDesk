using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Pipes;
using System.Reflection;
using System.Security.Principal;
using System.Text.Json;
using RemoteDesk.NativeDetail;

namespace RemoteDesk;

// A vendor MFT may fault on a Media Foundation work-queue thread even after
// ShutdownObject returns. Keep the entire GPU graph in a disposable process.
// Only independent H.264 frames, manifests and bounded optional tiles cross
// this local pipe. The parent retains the session, input and FFmpeg fallback.
internal sealed partial class NativeDetailCaptureWorker
{
    internal const string HelperArgument = "--native-detail-worker";
    private static bool _helperAvailable;
    private const int MaxHeader = 16 * 1024;
    private const int PipeBuffer = 256 * 1024;
    private static string PipeName(Guid id) => $"RemoteDesk.NativeCapture.{id:N}";

    internal bool HelperLost { get; private set; }

    internal sealed record Start(NativeCaptureProfile Profile, long SequenceSeed);
    internal sealed record Control(NativeDetailRequest Request, NativeDetailFeedback? Receipt,
        long InputAt, bool Enhance, bool Track, bool Backlogged);
    internal sealed record Packet(int ManifestBytes, int PayloadBytes, int Tile = -1,
        long CapturedAt = 0, long SubmittedAt = 0, long CompletedAt = 0,
        string? Diagnostics = null, string? Failure = null);

    private async Task RunIsolatedAsync(long seed, CancellationToken stop)
    {
        stop.ThrowIfCancellationRequested();
        if (!_helperAvailable || Environment.ProcessPath is not { } exe ||
            WindowsSecureDesktopNative.IsSystem)
            throw new InvalidOperationException("原生补清需要交互式 RemoteDesk 进程。");

        var id = Guid.NewGuid();
        using var pipe = new NamedPipeServerStream(PipeName(id), PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, PipeBuffer, MaxHeader);
        var start = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true };
        if (Path.GetFileNameWithoutExtension(exe).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, Assembly.GetEntryAssembly()!.GetName().Name + ".dll"));
        start.ArgumentList.Add(HelperArgument);
        start.ArgumentList.Add(id.ToString("N"));
        using var child = Process.Start(start) ?? throw new IOException("补清进程未能启动。");
        using var job = WindowsKillOnCloseJob.TryCreateAndAssign(child);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        Task? send = null, receive = null;
        try
        {
            await pipe.WaitForConnectionAsync(timeout.Token).ConfigureAwait(false);
            if (WindowsSecureDesktopNative.PipeClientProcessId(pipe.SafePipeHandle) != child.Id || child.HasExited)
                throw new IOException("补清进程身份不匹配。");
            await WriteHeaderAsync(pipe, new Start(Profile, seed), timeout.Token).ConfigureAwait(false);
            send = SendControlsAsync(pipe, timeout.Token);
            receive = ReceiveFramesAsync(pipe, seed, timeout);
            Task finished = await Task.WhenAny(send, receive).ConfigureAwait(false);
            await finished.ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (!stop.IsCancellationRequested)
            {
                // Do not repeatedly start a failing driver during this connection.
                HelperLost = ex is EndOfStreamException or OperationCanceledException || child.HasExited;
                string failure = ex is OperationCanceledException ? "编码进程未及时出图" :
                    ex is EndOfStreamException ? "编码进程意外退出" : ex.Message;
                Volatile.Write(ref _failure, failure);
            }
        }
        finally
        {
            timeout.Cancel();
            pipe.Dispose();
            await IgnorePipeCloseAsync(send).ConfigureAwait(false);
            await IgnorePipeCloseAsync(receive).ConfigureAwait(false);
            // A blocked driver must not hold up an input session or the next capture.
            try
            {
                await child.WaitForExitAsync().WaitAsync(TimeSpan.FromMilliseconds(1200)).ConfigureAwait(false);
            }
            catch (TimeoutException) { if (!child.HasExited) child.Kill(); }
        }
    }

    private static async Task IgnorePipeCloseAsync(Task? operation)
    {
        if (operation is null) return;
        try { await operation.ConfigureAwait(false); }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException or
            InvalidDataException or JsonException) { }
    }

    private async Task SendControlsAsync(Stream pipe, CancellationToken token)
    {
        Control? previous = null;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            if (_request() is not { Enabled: true } request || !Fits(request, Profile)) return;
            var current = new Control(request, _receipt(), _input.LastActivityAt, _allowDetail(),
                _allowContentTracking(), Volatile.Read(ref _sendQueueFull) || Volatile.Read(ref _compressedCount) >= 2);
            if (current != previous)
            {
                await WriteHeaderAsync(pipe, current, token).ConfigureAwait(false);
                previous = current;
            }
            await Task.Delay(5, token).ConfigureAwait(false);
        }
    }

    private static bool Fits(NativeDetailRequest request, NativeCaptureProfile profile) =>
        request.Context.Width == profile.NativeSize.Width && request.Context.Height == profile.NativeSize.Height;

    private async Task ReceiveFramesAsync(Stream pipe, long sequence, CancellationTokenSource timeout)
    {
        var token = timeout.Token;
        while (true)
        {
            Packet frame = await ReadHeaderAsync<Packet>(pipe, token).ConfigureAwait(false);
            if (frame.Failure is not null) throw new IOException(frame.Failure);
            if (frame.ManifestBytes is < 54 or > NativeDetailSessionProtocol.MaximumManifestBytes ||
                frame.Tile < -1 || frame.PayloadBytes <= 0 ||
                frame.PayloadBytes > (frame.Tile < 0 ? NativeDetailSessionProtocol.MaximumAccessUnitBytes :
                    DetailContext.TileEdge * DetailContext.TileEdge * 4))
                throw new InvalidDataException("补清帧长度无效。");
            byte[] metadata = new byte[frame.ManifestBytes];
            await pipe.ReadExactlyAsync(metadata, token).ConfigureAwait(false);
            var manifest = DetailWire.DecodeManifest(metadata);
            if (manifest.Context.Width != Profile.NativeSize.Width || manifest.Context.Height != Profile.NativeSize.Height ||
                manifest.Sequence > long.MaxValue / 166_667L)
                throw new InvalidDataException("补清帧尺寸或序号无效。");
            byte[] bytes = GC.AllocateUninitializedArray<byte>(frame.PayloadBytes);
            await pipe.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
            if (frame.Tile >= 0)
            {
                var rect = manifest.Context.Tile(frame.Tile);
                if (bytes.Length != rect.Width * rect.Height * 4)
                    throw new InvalidDataException("补清分片尺寸无效。");
                // The preceding base temporarily uses the last send credit on
                // narrow links. Credit is checked again when sending a tile.
                if (_allowContentTracking() && IsCurrent(manifest, frame.Tile))
                    _raw.Writer.TryWrite((manifest, frame.Tile, bytes));
                continue;
            }
            if (manifest.Sequence <= sequence || frame.CapturedAt <= 0 || frame.SubmittedAt < frame.CapturedAt ||
                frame.CompletedAt < frame.SubmittedAt || frame.CompletedAt > Stopwatch.GetTimestamp())
                throw new InvalidDataException("补清帧顺序无效。");
            timeout.CancelAfter(TimeSpan.FromSeconds(2));
            sequence = manifest.Sequence;
            _observeSequence(sequence);
            if (frame.Diagnostics is not null) Volatile.Write(ref _remoteDiagnostics, frame.Diagnostics);
            if (_request()?.Context != manifest.Context || token.IsCancellationRequested) continue;
            PublishFrame(new(manifest, new(sequence * 166_667L, Profile.OutputSize, bytes,
                frame.SubmittedAt, frame.CompletedAt), frame.CapturedAt));
        }
    }

    internal static bool TryRunHelper(string[] args)
    {
        if (args.Length == 0 || args[0] != HelperArgument) { _helperAvailable = true; return false; }
        Environment.ExitCode = 1;
        if (args.Length != 2 || !Guid.TryParseExact(args[1], "N", out var id)) return true;
        try
        {
            // DXGI desktop coordinates must match the parent on scaled displays.
            Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
            RunHelperAsync(id).GetAwaiter().GetResult();
            Environment.ExitCode = 0;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { /* The owner already has its fallback. */ }
        return true;
    }

    private static async Task RunHelperAsync(Guid id)
    {
        if (WindowsSecureDesktopNative.IsSystem) return;
        using var pipe = new NamedPipeClientStream(".", PipeName(id), PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, TokenImpersonationLevel.Identification);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        await pipe.ConnectAsync(stop.Token).ConfigureAwait(false);
        var owner = WindowsSecureDesktopNative.ProcessIdentity(WindowsSecureDesktopNative.PipeServerProcessId(pipe.SafePipeHandle));
        var self = WindowsSecureDesktopNative.ProcessIdentity((uint)Environment.ProcessId);
        if (owner != self || owner.Session == 0 || !WindowsInteractiveDesktopProbe.InspectCurrent().IsAvailable) return;
        Start start = await ReadHeaderAsync<Start>(pipe, stop.Token).ConfigureAwait(false);
        var profile = start.Profile;
        var options = new MediaFoundationD3D11H264EncoderOptions(profile.NativeSize, profile.OutputSize,
            profile.FramesPerSecond, profile.BitrateBitsPerSecond);
        if (options.Validate() is not null || start.SequenceSeed < 0 || start.SequenceSeed >= long.MaxValue / 166_667L) return;
        Control state = await ReadControlAsync(pipe, profile, stop.Token).ConfigureAwait(false);
        stop.CancelAfter(Timeout.Infinite);
        using var resolution = WindowsTimerResolution.TryAcquireInteractive();
        var activity = new RemoteInteractionActivity();
        if (state.InputAt > 0) activity.Record(state.InputAt);
        var worker = new NativeDetailCaptureWorker(profile, start.SequenceSeed, () => Volatile.Read(ref state).Request,
            () => Volatile.Read(ref state).Enhance, () => Volatile.Read(ref state).Track,
            () => Volatile.Read(ref state).Receipt, _ => { }, () => { }, activity, insideHelper: true);
        Volatile.Write(ref worker._sendQueueFull, state.Backlogged);
        async Task ListenAsync()
        {
            while (true)
            {
                var next = await ReadControlAsync(pipe, profile, stop.Token).ConfigureAwait(false);
                if (next.InputAt > 0) activity.Record(next.InputAt);
                Volatile.Write(ref worker._sendQueueFull, next.Backlogged);
                Volatile.Write(ref state, next);
            }
        }
        Task listen = ListenAsync(), output = worker.SendFramesAsync(pipe, stop.Token);
        try
        {
            await Task.WhenAny(listen, output, worker.Completion).ConfigureAwait(false);
            if (worker.Failure is not null && !listen.IsCompleted && !output.IsCompleted)
            {
                // Only the output loop may write to the pipe.
                if (worker._frameReady.CurrentCount == 0) worker._frameReady.Release();
                await output.ConfigureAwait(false);
            }
        }
        finally
        {
            worker.Stop();
            stop.Cancel();
            pipe.Dispose();
            await worker.Completion.WaitAsync(TimeSpan.FromMilliseconds(900)).ConfigureAwait(false);
            await IgnorePipeCloseAsync(listen).ConfigureAwait(false);
            await IgnorePipeCloseAsync(output).ConfigureAwait(false);
        }
    }

    private async Task SendFramesAsync(Stream pipe, CancellationToken token)
    {
        long nextStatsAt = 0;
        while (true)
        {
            await _frameReady.WaitAsync(token).ConfigureAwait(false);
            if (Failure is { } failure)
            {
                await WriteHeaderAsync(pipe, new Packet(0, 0, Failure: failure), token).ConfigureAwait(false);
                return;
            }
            if (TakeLatest() is not { } frame) continue;
            byte[] manifest = DetailWire.EncodeManifest(frame.Manifest);
            var video = frame.Video;
            long now = Environment.TickCount64;
            string? diagnostics = now >= nextStatsAt ? LocalDiagnostics : null;
            if (diagnostics is not null) nextStatsAt = now + 1500;
            await WriteHeaderAsync(pipe, new Packet(manifest.Length, video.AnnexBBytes.Length, -1,
                frame.CapturedAt, video.SubmittedAtTimestamp, video.CompletedAtTimestamp, diagnostics), token).ConfigureAwait(false);
            await pipe.WriteAsync(manifest, token).ConfigureAwait(false);
            await pipe.WriteAsync(video.AnnexBBytes, token).ConfigureAwait(false);
            for (int i = 0; i < 2 && _raw.Reader.TryRead(out var tile); i++)
            {
                if (!IsCurrent(tile.Manifest, tile.Tile)) continue;
                byte[] metadata = DetailWire.EncodeManifest(tile.Manifest);
                await WriteHeaderAsync(pipe, new Packet(metadata.Length, tile.Rgba.Length, tile.Tile), token).ConfigureAwait(false);
                await pipe.WriteAsync(metadata, token).ConfigureAwait(false);
                await pipe.WriteAsync(tile.Rgba, token).ConfigureAwait(false);
            }
        }
    }

    internal static async Task<Control> ReadControlAsync(Stream pipe, NativeCaptureProfile profile, CancellationToken token)
    {
        Control state = await ReadHeaderAsync<Control>(pipe, token).ConfigureAwait(false);
        state.Request.Context.Validate();
        state.Request.Viewport.Validate(state.Request.Context);
        if (!state.Request.Enabled || !Fits(state.Request, profile)) throw new InvalidDataException("无效的补清请求。");
        return state;
    }

    internal static async Task WriteHeaderAsync<T>(Stream pipe, T value, CancellationToken token)
    {
        byte[] data = JsonSerializer.SerializeToUtf8Bytes(value);
        if (data.Length is <= 0 or > MaxHeader) throw new InvalidDataException("补清消息过长。");
        byte[] length = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(length, data.Length);
        await pipe.WriteAsync(length, token).ConfigureAwait(false);
        await pipe.WriteAsync(data, token).ConfigureAwait(false);
    }

    internal static async Task<T> ReadHeaderAsync<T>(Stream pipe, CancellationToken token) where T : class
    {
        byte[] prefix = new byte[4];
        await pipe.ReadExactlyAsync(prefix, token).ConfigureAwait(false);
        int length = BinaryPrimitives.ReadInt32LittleEndian(prefix);
        if (length is <= 0 or > MaxHeader) throw new InvalidDataException("无效的补清消息长度。");
        byte[] data = new byte[length];
        await pipe.ReadExactlyAsync(data, token).ConfigureAwait(false);
        return JsonSerializer.Deserialize<T>(data) ?? throw new InvalidDataException("缺少补清消息。");
    }
}
