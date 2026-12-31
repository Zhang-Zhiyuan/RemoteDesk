using System.ComponentModel;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text.Json;
using RemoteDesk;

// A private window station owns a separate clipboard. Never open or save the
// user's interactive WinSta0 clipboard for an automated test.
internal static class ClipboardSystemProbe
{
    internal static int Run(bool relayFiles = false, bool shortcuts = false, bool contextMenus = false, bool keyboardModifiers = false)
    {
        using var config = JsonDocument.Parse(Console.ReadLine()!);
        string output = config.RootElement.GetProperty("output").GetString()!;
        RelayConnectionOptions? ownedRelay = Program.RelayOptions(config.RootElement);
        if (ownedRelay is not null && (!config.RootElement.TryGetProperty("owned", out var owned) || !owned.GetBoolean() ||
            !IPAddress.TryParse(ownedRelay.ServerAddress, out var address) || !IPAddress.IsLoopback(address)))
            throw new InvalidOperationException("Explicit fixture relay must be owned loopback.");
        Directory.CreateDirectory(output);
        nint station = CreatePrivateClipboardStation();
        if (station == 0 || !SetProcessWindowStation(station)) throw new Win32Exception();
        nint desktop = CreateDesktop("Default", null, 0, 0, 0x000F01FF, 0);
        if (desktop == 0) throw new Win32Exception();
        // The process deliberately exits on this private station. Switching its
        // worker threads back would risk a late clipboard call touching WinSta0.
        // The STA entry thread can already own an OLE window. Use a fresh
        // thread with no windows/hooks to attach to the private desktop first.
        int result = 1;
        Exception? failure = null;
        var worker = new Thread(() => {
            try {
                if (!SetThreadDesktop(desktop)) throw new Win32Exception();
                result = (keyboardModifiers ? KeyboardModifierProbe.RunAsync(output, desktop) : shortcuts || contextMenus ? ClipboardShortcutProbe.RunAsync(output, desktop, contextMenus) : relayFiles ? FileClipboardRelayProbe.RunAsync(output,
                    config.RootElement.GetProperty("expectedServer").GetString()!,
                    interactiveFileUi: config.RootElement.TryGetProperty("interactiveFileUi", out var fileUi) && fileUi.GetBoolean(),
                    ownedRelay: ownedRelay, privateDesktop: desktop,
                    sshFixture: config.RootElement.TryGetProperty("sshFixture", out var ssh) ? ssh.Clone() : null) : RunAsync(output)).GetAwaiter().GetResult();
            } catch (Exception error) { failure = error; }
        });
        worker.Start();
        worker.Join();
        if (failure != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        return result;
    }

    private static async Task<int> RunAsync(string output)
    {
        const string sample = "Windows 中文😀\r\n第二行\t缩进\n";
        var checks = new List<object>();
        void Check(string name, bool pass)
        {
            checks.Add(new { name, passed = pass });
            if (!pass) throw new InvalidOperationException(name);
        }
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(35));
        await ClipboardTextService.SetTextAsync(sample);
        Check("real Windows clipboard Unicode/newline roundtrip", await ClipboardTextService.GetTextAsync() == sample);
        var hostClipboard = new RemoteHostServer.ViewerSessionState
        {
            Capabilities = RemoteDeviceCapabilities.ClipboardText | RemoteDeviceCapabilities.ClipboardSnapshotV1
        };
        async Task<RemoteControlMessage> Snapshot(string id, string revision = "") =>
            RemoteMessageCodec.DecodeControl((await RemoteHostServer.BuildClipboardSnapshotResponseAsync(
                RemoteMessageCodec.DecodeControl(RemoteMessageCodec.EncodeClipboardSnapshotRequest(id, revision)),
                hostClipboard, timeout.Token))!);
        var firstSnapshot = await Snapshot("first");
        Check("real Windows host snapshot returns Unicode and content revision", firstSnapshot.Success &&
            firstSnapshot.Text == sample && firstSnapshot.ClipboardRevision == ClipboardAutoSyncCoordinator.Revision(sample));
        var unchangedSnapshot = await Snapshot("unchanged", firstSnapshot.ClipboardRevision!);
        Check("real host cached clipboard snapshot omits unchanged text", unchangedSnapshot.Success &&
            !unchangedSnapshot.ClipboardChanged && unchangedSnapshot.ClipboardHasText && unchangedSnapshot.Text == "");
        await ClipboardTextService.SetTextAsync("Windows host changed 中文😀");
        var changedSnapshot = await Snapshot("changed", firstSnapshot.ClipboardRevision!);
        Check("real host clipboard sequence invalidates stale cached text", changedSnapshot.Success &&
            changedSnapshot.ClipboardChanged && changedSnapshot.Text == "Windows host changed 中文😀");
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var cases = System.Threading.Channels.Channel.CreateUnbounded<ReadCase>();
        var shutdown = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task host = Task.Run(async () =>
        {
            using var peer = await listener.AcceptTcpClientAsync(timeout.Token);
            await using var stream = peer.GetStream();
            using var writeLock = new SemaphoreSlim(1, 1);
            var auth = await Protocol.AuthenticateServerDetailedAsync(stream, "synthetic-clipboard", timeout.Token);
            using var session = auth.Session!;
            try
            {
                while (!shutdown.Task.IsCompleted)
                {
                    var message = await Protocol.ReadMessageAsync(stream, session, timeout.Token);
                    if (message.Type != MessageType.Control) continue;
                    var control = RemoteMessageCodec.DecodeControl(message.PayloadMemory);
                    if (control.Kind != RemoteControlKind.ClipboardGetText) continue;
                    var next = await cases.Reader.ReadAsync(timeout.Token);
                    next.Received.TrySetResult(true);
                    await next.Release.Task.WaitAsync(timeout.Token);
                    await Protocol.WriteMessageAsync(stream, MessageType.Control,
                        RemoteMessageCodec.EncodeClipboardText(next.Text), session, writeLock, timeout.Token);
                }
            }
            catch (Exception error) when (shutdown.Task.IsCompleted && error is IOException or SocketException) { }
        });
        using var viewer = new RemoteViewerClient(allowLocalConnectionsForTesting: true);
        await viewer.ConnectAsync("127.0.0.1", ((IPEndPoint)listener.LocalEndpoint).Port, "synthetic-clipboard", ViewerVideoMode.StableJpeg);
        async Task Read(string reply, string? copiedWhileWaiting, string expected, string name)
        {
            var test = new ReadCase(reply);
            await cases.Writer.WriteAsync(test, timeout.Token);
            var done = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            void Status(string text) => done.TrySetResult(text);
            viewer.ClipboardStatusReceived += Status;
            try
            {
                await viewer.ReadRemoteClipboardAsync(notifyRequest: false);
                await test.Received.Task.WaitAsync(timeout.Token);
                if (copiedWhileWaiting != null) await ClipboardTextService.SetTextAsync(copiedWhileWaiting);
                test.Release.TrySetResult(true);
                await done.Task.WaitAsync(timeout.Token);
                Check(name, await ClipboardTextService.GetTextAsync() == expected);
            }
            finally { viewer.ClipboardStatusReceived -= Status; }
        }
        await Read("远端回传😀\n两行", null, "远端回传😀\n两行", "encrypted viewer reply writes real Windows clipboard");
        await Read("", null, "远端回传😀\n两行", "empty remote clipboard does not clear local data");
        await Read("stale remote", "用户新复制的中文", "用户新复制的中文", "in-flight old reply cannot replace a newer local copy");
        shutdown.TrySetResult(true);
        await viewer.DisconnectAsync();
        await host.WaitAsync(timeout.Token);
        string fixture = Path.GetFullPath(Path.Combine(output, "剪贴板文件😀.txt"));
        await File.WriteAllTextAsync(fixture, "owned file clipboard fixture", timeout.Token);
        uint sequence = await ClipboardTextService.SetFileDropListAsync([fixture], static () => true);
        Check("file drop sequence remains valid after the STA writer returns",
            sequence != 0 && sequence == ClipboardTextService.ReadClipboardSequenceNumber());
        Check("real Windows file clipboard keeps Unicode paths",
            (await ClipboardTextService.GetFileDropListAsync()).SequenceEqual([fixture]));
        foreach (string change in new[] { "none", "in-flight", "queued" })
        {
            bool pasted = false;
            using var receiver = new FileTransferReceiver(_ => { }, () => output,
                readPasteTarget: () => new(17, 18, null),
                trySendPasteShortcut: current =>
                {
                    // Simulate the user copying new data while Ctrl+V waits for
                    // the native worker. No OS keystrokes are ever injected.
                    if (change == "queued") ClipboardTextService.SetTextAsync("newer-copy").GetAwaiter().GetResult();
                    return pasted = current();
                });
            receiver.BeginClipboardFilePasteBatch();
            receiver.Start(RemoteMessageCodec.DecodeControl(
                RemoteMessageCodec.EncodeFileTransferStart("probe", "拖放😀.txt", 0)));
            if (change == "in-flight") await ClipboardTextService.SetTextAsync("newer-copy");
            await receiver.CompleteAsync(RemoteMessageCodec.DecodeControl(
                RemoteMessageCodec.EncodeFileTransferComplete("probe")), timeout.Token);
            await receiver.CommitClipboardFilePasteBatchAsync(timeout.Token);
            Check(change != "none" ? $"new clipboard blocks {change} drop paste" : "stable clipboard allows queued drop paste",
                change != "none" ? !pasted && await ClipboardTextService.GetTextAsync() == "newer-copy"
                        : pasted && (await ClipboardTextService.GetFileDropListAsync()).Single() == receiver.LastCompletedFilePath);
        }
        using (var receiver = new FileTransferReceiver(_ => { }, () => output))
        {
            receiver.BeginReturnedClipboardFileBatch();
            receiver.Start(RemoteMessageCodec.DecodeControl(
                RemoteMessageCodec.EncodeFileTransferStart("return", "已取回.txt", 0)));
            await ClipboardTextService.SetTextAsync("copied-while-receiving");
            await receiver.CompleteAsync(RemoteMessageCodec.DecodeControl(
                RemoteMessageCodec.EncodeFileTransferComplete("return")), timeout.Token);
            var batch = await receiver.CommitReturnedClipboardFileBatchWithResultAsync();
            Check("download preserves newer local clipboard and the saved copy",
                !batch.ClipboardUpdated && File.Exists(batch.LocalPaths.Single()) &&
                await ClipboardTextService.GetTextAsync() == "copied-while-receiving");
        }
        Program.Save(Path.Combine(output, "windows-clipboard.json"), new {
            complete = true, scope = "private Windows window station and clipboard; authenticated synthetic loopback peer; no interactive user clipboard access", checks });
        return 0;
    }

    private sealed class ReadCase(string text)
    {
        internal string Text { get; } = text;
        internal TaskCompletionSource<bool> Received { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource<bool> Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private static nint CreatePrivateClipboardStation()
    {
        const uint createOnly = 1, access = 0x000F037F;
        nint station = CreateWindowStation($"RemoteDeskProbe-{Guid.NewGuid():N}", createOnly, access, 0);
        if (station != 0) return station;
        int error = Marshal.GetLastWin32Error();
        if (error is not (5 or 1314)) throw new Win32Exception(error);

        // Standard accounts get a logon-derived station name. Wait for exclusive
        // ownership so concurrent probes cannot replace each other's clipboard.
        long deadline = Environment.TickCount64 + 90_000;
        while (true)
        {
            station = CreateWindowStation(null, createOnly, access, 0);
            if (station != 0) return station;
            error = Marshal.GetLastWin32Error();
            if (error != 183 || Environment.TickCount64 >= deadline) throw new Win32Exception(error);
            Thread.Sleep(100);
        }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateWindowStation(string? name, uint flags, uint access, nint security);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetProcessWindowStation(nint station);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateDesktop(string name, string? device, nint devmode, uint flags, uint access, nint security);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetThreadDesktop(nint desktop);
}
