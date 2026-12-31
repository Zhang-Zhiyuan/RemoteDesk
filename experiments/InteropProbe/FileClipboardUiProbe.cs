using System.Reflection;
using System.Runtime.InteropServices;
using RemoteDesk;

// Only the owned viewer's confirmation dialog is operated. Explicit generated
// paths enter the product file-paste flow after clipboard reading, so the
// interactive user's clipboard is neither read nor changed.
internal static class FileClipboardUiProbe
{
    internal static Task<IReadOnlyList<object>> RunAsync(RemoteViewerClient client, string source, string received,
        nint privateDesktop = default, TimeSpan? operationTimeout = null)
    {
        // A real public relay can take longer than the loopback fixture's
        // twenty seconds to transfer one MiB. Bound the test separately from
        // the product's own transfer/receipt deadlines; never cancel an active
        // upload merely because a LAN-only fixture budget was reused for WAN.
        TimeSpan scenarioTimeout = operationTimeout ?? TimeSpan.FromSeconds(20);
        if (scenarioTimeout <= TimeSpan.Zero || scenarioTimeout > TimeSpan.FromMinutes(2))
            throw new ArgumentOutOfRangeException(nameof(operationTimeout));
        var done = new TaskCompletionSource<IReadOnlyList<object>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            FieldInfo? interactiveCache = null;
            try
            {
                if (privateDesktop != 0)
                {
                    if (!SetThreadDesktop(privateDesktop)) throw new System.ComponentModel.Win32Exception();
                    // Test harness only: WinForms disallows ShowDialog on any
                    // non-visible station even with a real private message loop.
                    // Permit that loop without making the station interactive,
                    // switching WinSta0 or changing OS permissions/clipboard.
                    if (SystemInformation.UserInteractive) throw new InvalidOperationException("Expected an isolated non-visible station.");
                    interactiveCache = typeof(SystemInformation).GetField("s_isUserInteractive", BindingFlags.Static | BindingFlags.NonPublic)
                        ?? throw new MissingFieldException("WinForms private-station probe no longer supported.");
                    interactiveCache.SetValue(null, true);
                }
                else if (GetForegroundWindow() == 0) throw new InvalidOperationException("Interactive desktop unavailable for confirmation test");
                using var window = new RemoteViewerWindow(client, "Isolated file clipboard fixture", true, true, true, false, false, false)
                    { ShowInTaskbar = false };
                window.Shown += async (_, _) =>
                {
                    try { done.TrySetResult(await CheckAsync(window, client, source, received, scenarioTimeout, privateDesktop != 0)); }
                    catch (Exception error) { done.TrySetException(error); }
                    finally { window.Close(); }
                };
                Application.Run(window);
            }
            catch (Exception error) { done.TrySetException(error); }
            finally { interactiveCache?.SetValue(null, false); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return done.Task.WaitAsync(scenarioTimeout + scenarioTimeout + TimeSpan.FromSeconds(5));
    }

    private static async Task<IReadOnlyList<object>> CheckAsync(RemoteViewerWindow window, RemoteViewerClient client,
        string source, string received, TimeSpan operationTimeout, bool privateDesktop)
    {
        Invoke(window, "UninstallSystemKeyboardCapture");
        var picture = window.Controls.OfType<PictureBox>().Single();
        var results = new List<object>();
        if (privateDesktop) await CheckReturnedFilesAsync(client, picture, source, received, results);
        foreach (bool drag in privateDesktop ? new[] { false, true } : new[] { false })
        foreach (bool accept in new[] { false, true })
        {
            if (drag) client.SetLocalInputPaused(true);
            var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            string[] before = Directory.GetFiles(received);
            bool sawConfirmation = false, transferredBeforeConfirmation = false, exactPreview = false, exactResult = false;
            using var timer = new System.Windows.Forms.Timer { Interval = 25 };
            timer.Tick += (_, _) =>
            {
                var dialog = Application.OpenForms.OfType<FileTransferConfirmationDialog>()
                    .SingleOrDefault(form => form.Owner == window);
                if (dialog is null) {
                    var completed = Application.OpenForms.OfType<FileTransferResultDialog>().SingleOrDefault(form => form.Owner == window);
                    if (completed is null) return;
                    string detail = Descendants(completed).OfType<TextBox>()
                        .Single(control => control.AccessibleName == "实际保存位置和传输结果").Text;
                    var actualFiles = Directory.GetFiles(received).Except(before).ToArray();
                    exactResult = actualFiles.Length == 1 && detail.Contains(actualFiles[0], StringComparison.Ordinal);
                    SaveDialog(completed, Path.Combine(Path.GetDirectoryName(received)!, "result-dialog.png"));
                    timer.Stop();
                    completed.AcceptButton!.PerformClick();
                    finished.TrySetResult();
                    return;
                }
                sawConfirmation = true;
                transferredBeforeConfirmation |= Directory.GetFiles(received).Length != before.Length;
                var grid = Descendants(dialog).OfType<DataGridView>().Single();
                exactPreview = grid.Rows.Cast<DataGridViewRow>().Any(row => row.DataBoundItem is FileTransferConfirmationItem item &&
                    item.DestinationPath.Contains(Path.Combine(received, Path.GetFileName(source)), StringComparison.Ordinal));
                SaveDialog(dialog, Path.Combine(Path.GetDirectoryName(received)!, accept ? "confirm-send.png" : "confirm-cancel.png"));
                if (!accept) timer.Stop();
                (accept ? dialog.AcceptButton : dialog.CancelButton)!.PerformClick();
                if (!accept) finished.TrySetResult();
            };
            timer.Start();
            picture.Focus();
            using var deadline = new CancellationTokenSource(operationTimeout);
            if (drag)
            {
                if (!picture.AllowDrop) throw new InvalidOperationException("Receive-only peer has no registered drop target");
                var data = ShellFileDropProbe.GetFileData(source);
                foreach (string stage in new[] { "OnDragEnter", "OnDragOver", "OnDragDrop" })
                    if (RaiseDrag(picture, stage, data) != DragDropEffects.Copy)
                        throw new InvalidOperationException("Receive-only drop rejected at " + stage);
                await finished.Task.WaitAsync(deadline.Token);
                while ((bool)typeof(RemoteViewerWindow).GetField("_dragFileTransferInProgress",
                    BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(window)!)
                    await Task.Delay(20, deadline.Token);
            }
            else if (privateDesktop && accept)
            {
                // Queue a real paste behind a busy writer. This avoids relying
                // on WAN bandwidth to trigger the delayed progress window.
                var writer = (SemaphoreSlim)typeof(RemoteViewerClient).GetField("_fileTransferLock",
                    BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(client)!;
                await writer.WaitAsync(deadline.Token);
                Task paste;
                try
                {
                    window.Activate();
                    paste = (Task)Invoke(window, "PasteClipboardFilesToRemoteAsync", (object)new[] { source })!;
                    // A hidden station has no system foreground window. Give
                    // the viewer activity within its own thread's input queue.
                    SetActiveWindow(window.Handle);
                    picture.Focus();
                    bool initialFocus = window.ContainsFocus;
                    FileTransferTasksWindow? panel = null;
                    // Show() posts Shown, which populates the native ListView.
                    for (int i = 0; i < 100 && !paste.IsCompleted; i++)
                    {
                        await Task.Delay(30, deadline.Token);
                        panel = Application.OpenForms.OfType<FileTransferTasksWindow>().SingleOrDefault();
                        if (panel?.TasksForTests.SelectedItems.Count == 1) break;
                    }
                    if (panel is null || !panel.Visible || panel.TasksForTests.SelectedItems.Count != 1 ||
                        panel.TasksForTests.SelectedItems[0].Tag is not RemoteFileTransferTaskSnapshot
                        { State: RemoteFileTransferTaskState.Queued } || !window.ContainsFocus)
                        throw new InvalidOperationException($"Delayed panel: visible={panel?.Visible}, " +
                            $"selected={panel?.TasksForTests.SelectedItems.Count}, focus={initialFocus} -> {window.ContainsFocus}," +
                            $" panelFocus={panel?.ContainsFocus}, panelControl={panel?.ActiveControl?.GetType().Name}");
                    SaveDialog(panel, Path.Combine(Path.GetDirectoryName(received)!, "queued-task.png"));
                    panel.Close();
                    results.Add(new { name = "slow paste shows a non-activating task panel; closing it allows the writer to continue", passed = true });
                }
                finally { writer.Release(); }
                await paste.WaitAsync(deadline.Token);
            }
            else await ((Task)Invoke(window, "PasteClipboardFilesToRemoteAsync", (object)new[] { source })!).WaitAsync(deadline.Token);
            string[] added = Directory.GetFiles(received).Except(before).ToArray();
            bool passed = sawConfirmation && exactPreview && !transferredBeforeConfirmation && (accept
                ? exactResult && added.Length == 1 && File.ReadAllBytes(added[0]).SequenceEqual(File.ReadAllBytes(source))
                : added.Length == 0);
            results.Add(new { name = drag
                    ? accept ? "watch-only viewer drop saves exact bytes" : "cancelled viewer drop sends nothing"
                    : accept ? "relay file-paste confirmation saves exact bytes" : "cancelled file-paste confirmation sends nothing",
                passed, sawConfirmation, transferredBeforeConfirmation, exactPreview, exactResult });
            if (!passed)
            {
                object bar = window.GetType().GetField("_statusBar", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(window)!;
                object? status = bar.GetType().GetProperty("StatusText")?.GetValue(bar);
                throw new InvalidOperationException($"File clipboard confirmation failed (accept={accept}, sawDialog={sawConfirmation}, early={transferredBeforeConfirmation}, added={added.Length}, status={status})");
            }
        }
        return results;
    }

    // Deliver a real FileDrop data object through the WinForms control events.
    // No physical cursor movements, ordinary Explorer or interactive clipboard.
    private static DragDropEffects RaiseDrag(Control target, string stage, DataObject data)
    {
        var point = target.PointToScreen(new Point(target.Width / 2, target.Height / 2));
        var args = new DragEventArgs(data, stage == "OnDragDrop" ? 0 : 1, point.X, point.Y,
            DragDropEffects.Copy | DragDropEffects.Move, DragDropEffects.None);
        typeof(Control).GetMethod(stage, BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(target, [args]);
        return args.Effect;
    }

    private static async Task CheckReturnedFilesAsync(RemoteViewerClient client, Control target,
        string source, string received, List<object> results)
    {
        using var panel = new FileTransferTasksWindow(() => client.FileTransferTasks, client.CancelFileTransferAsync);
        panel.Show();
        panel.RefreshTasks();
        var row = panel.TasksForTests.Items.Cast<ListViewItem>()
            .Single(item => item.Tag is RemoteFileTransferTaskSnapshot { CanReuseFiles: true });
        row.Selected = true;
        var paths = FileTransferTasksWindow.ReceivedFiles((RemoteFileTransferTaskSnapshot)row.Tag!);
        if (paths.Length != 1 || !File.ReadAllBytes(paths[0]).SequenceEqual(File.ReadAllBytes(source)))
            throw new InvalidOperationException("Returned task differs from fixture");
        var data = RemoteViewerWindow.CreateRemoteDragOutDataObject(paths);
        if (RaiseDrag(target, "OnDragEnter", data) != DragDropEffects.None)
            throw new InvalidOperationException("Viewer accepted its own drag-out");
        results.Add(new { name = "viewer rejects round trip of its own drag-out", passed = true });
        // Read the standard Shell HDROP medium. Copy it to a separate, owned
        // folder and compare bytes instead of relying on a displayed receipt.
        var format = new System.Runtime.InteropServices.ComTypes.FORMATETC {
            cfFormat = 15, dwAspect = System.Runtime.InteropServices.ComTypes.DVASPECT.DVASPECT_CONTENT,
            lindex = -1, tymed = System.Runtime.InteropServices.ComTypes.TYMED.TYMED_HGLOBAL };
        ((System.Runtime.InteropServices.ComTypes.IDataObject)data).GetData(ref format, out var medium);
        try
        {
            var path = new System.Text.StringBuilder(32768);
            if (DragQueryFile(medium.unionmember, uint.MaxValue, null, 0) != 1 ||
                DragQueryFile(medium.unionmember, 0, path, (uint)path.Capacity) == 0 || path.ToString() != paths[0])
                throw new InvalidOperationException("Invalid Shell drag-out paths");
            string dest = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(received)!, "drop-target")).FullName;
            string saved = Path.Combine(dest, Path.GetFileName(paths[0]));
            await ShellFileDropProbe.CopyIntoFolderAsync(data, dest, saved);
            if (!File.Exists(paths[0]) || !File.ReadAllBytes(saved).SequenceEqual(File.ReadAllBytes(source)))
                throw new InvalidOperationException("Drag-out file mismatch");
        }
        finally { ReleaseStgMedium(ref medium); }
        results.Add(new { name = "Windows Shell folder copied the exact CF_HDROP file and preserved the received copy", passed = true });
        await ClipboardTextService.SetTextAsync("owned private clipboard");
        await (Task)Invoke(panel, "CopyReceivedFilesAsync")!;
        if (!(await ClipboardTextService.GetFileDropListAsync()).SequenceEqual(paths))
            throw new InvalidOperationException("Task did not restore the private clipboard");
        results.Add(new { name = "copy the completed download again after the clipboard changes", passed = true });
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern uint DragQueryFile(nint handle, uint index, System.Text.StringBuilder? path, uint length);
    [DllImport("ole32.dll")]
    private static extern void ReleaseStgMedium(ref System.Runtime.InteropServices.ComTypes.STGMEDIUM medium);

    private static object? Invoke(object instance, string name, params object[] args) =>
        instance.GetType().GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(instance, args);
    // Dialogs may wrap their content in a scrolling viewport. Find the owned
    // semantic control rather than assuming its layout container is a Form child.
    private static IEnumerable<Control> Descendants(Control parent)
    {
        foreach (Control child in parent.Controls)
        {
            yield return child;
            foreach (Control nested in Descendants(child)) yield return nested;
        }
    }
    [DllImport("user32.dll")] private static extern nint SetActiveWindow(nint hwnd);
    private static void SaveDialog(Form dialog, string path)
    {
        using var bitmap = new Bitmap(dialog.Width, dialog.Height);
        dialog.DrawToBitmap(bitmap, new Rectangle(Point.Empty, dialog.Size));
        bitmap.Save(path, System.Drawing.Imaging.ImageFormat.Png);
    }
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll", SetLastError = true)] private static extern bool SetThreadDesktop(nint desktop);
}
