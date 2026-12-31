using System.Runtime.CompilerServices;

namespace RemoteDesk;

// A non-modal view of client-owned operations. Closing this window never
// cancels files or the desktop connection; cancellation names an exact task.
internal sealed class FileTransferTasksWindow : Form
{
    private static readonly ConditionalWeakTable<RemoteViewerClient, FileTransferTasksWindow> Windows = new();
    private readonly Func<IReadOnlyList<RemoteFileTransferTaskSnapshot>> _readTasks;
    private readonly Func<Guid, long, Task<bool>> _cancelTask;
    private readonly ListView _tasks;
    private readonly TextBox _details;
    private readonly Label _summary;
    private readonly ProgressBar _progress;
    private readonly Button _cancel;
    private readonly Button _copyFiles;
    private readonly Button _locateFiles;
    private readonly Button _close;
    private long _fileActionRevision;
    private readonly System.Windows.Forms.Timer _refreshTimer = new() { Interval = 250 };
    private readonly HashSet<Guid> _cancellationPending = [];
    private string? _actionNotice;
    private Guid? _actionNoticeTask;
    private Guid? _detailsTask;
    private static readonly int[] DefaultColumnWidths = [70, 240, 230, 150];
    private readonly double[] _logicalColumnWidths = Array.ConvertAll(DefaultColumnWidths, width => (double)width);
    private bool _applyingColumnWidths;
    private bool _compactColumns;
    private bool _reconcilingTasks;

    internal static void ShowFor(RemoteViewerClient client)
    {
        if (Windows.TryGetValue(client, out var existing) && !existing.IsDisposed)
        {
            if (existing.WindowState == FormWindowState.Minimized) existing.WindowState = FormWindowState.Normal;
            existing.Show();
            existing.Activate();
            return;
        }
        Windows.Remove(client);
        var window = new FileTransferTasksWindow(() => client.FileTransferTasks, client.CancelFileTransferAsync);
        Windows.Add(client, window);
        window.FormClosed += (_, _) => Windows.Remove(client);
        // Independent task window: minimizing the main/viewer window must not
        // hide the user's progress/cancel controls with it.
        window.Show();
    }

    internal FileTransferTasksWindow(Func<IReadOnlyList<RemoteFileTransferTaskSnapshot>> readTasks,
        Func<Guid, long, Task<bool>> cancelTask)
    {
        _readTasks = readTasks;
        _cancelTask = cancelTask;
        Text = "文件传输任务";
        Font = new Font("Microsoft YaHei UI", 9.25F, FontStyle.Regular, GraphicsUnit.Point);
        AutoScaleMode = AutoScaleMode.Dpi;
        AutoScaleDimensions = new SizeF(96, 96);
        StartPosition = FormStartPosition.CenterScreen;
        var root = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(14), ColumnCount = 1, RowCount = 5 };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        _summary = new Label { AutoSize = true, Dock = DockStyle.Top, UseMnemonic = false,
            Text = "暂无传输任务。发送或取回文件后，这里会显示进度和保存回执。", Margin = new Padding(0, 0, 0, 8) };
        _tasks = new ListView { Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true,
            MultiSelect = false, HideSelection = false, ShowItemToolTips = true,
            MinimumSize = new Size(0, 140), AccessibleName = "文件传输任务列表" };
        foreach (string heading in new[] { "方向", "文件 / 任务", "进度", "状态" })
            _tasks.Columns.Add(heading, DefaultColumnWidths[_tasks.Columns.Count]);
        _tasks.HandleCreated += (_, _) => ApplyColumnWidths();
        _tasks.DpiChangedAfterParent += (_, _) => ApplyColumnWidths();
        _tasks.FontChanged += (_, _) => ApplyColumnWidths();
        _tasks.ClientSizeChanged += (_, _) => ApplyColumnWidths();
        _tasks.VisibleChanged += (_, _) => ApplyColumnWidths();
        _tasks.ColumnWidthChanged += (_, e) =>
        {
            if (!_applyingColumnWidths && !_compactColumns && e.ColumnIndex >= 0 && e.ColumnIndex < _logicalColumnWidths.Length)
                _logicalColumnWidths[e.ColumnIndex] = _tasks.Columns[e.ColumnIndex].Width * 96d / _tasks.DeviceDpi;
        };
        _details = new TextBox { Dock = DockStyle.Top, Multiline = true, ReadOnly = true,
            ScrollBars = ScrollBars.Vertical, WordWrap = true, Height = 115,
            AccessibleName = "所选传输任务的完整文件名、实际保存位置和状态" };
        _progress = new ProgressBar { Dock = DockStyle.Top, Height = 18, Maximum = 100,
            AccessibleName = "所选任务传输进度" };
        _cancel = new WrappingActionButton { Text = "取消所选任务", AutoSize = true, Enabled = false,
            AccessibleDescription = "已完成的文件会保留。",
            Padding = new Padding(8, 4, 8, 4) };
        _copyFiles = new WrappingActionButton { Text = "复制文件", AutoSize = true, Visible = false,
            AccessibleDescription = "也可以按 Ctrl+C，或把已完成的取回任务拖到本机文件夹。",
            Padding = new Padding(8, 4, 8, 4) };
        _locateFiles = new WrappingActionButton { Text = "定位文件", AutoSize = true, Visible = false,
            AccessibleDescription = "在资源管理器中选中本次取回的文件，不打开文件。",
            Padding = new Padding(8, 4, 8, 4) };
        _close = new WrappingActionButton { Text = "关闭", AutoSize = true,
            Padding = new Padding(8, 4, 8, 4) };
        var actions = new FlowLayoutPanel { Dock = DockStyle.Top, Margin = new Padding(0, 8, 0, 0) };
        actions.Controls.Add(_cancel);
        actions.Controls.Add(_copyFiles);
        actions.Controls.Add(_locateFiles);
        actions.Controls.Add(_close);
        MainForm.ConfigureWrappingDialogActions(actions);
        root.Controls.Add(_summary, 0, 0);
        root.Controls.Add(_tasks, 0, 1);
        root.Controls.Add(_details, 0, 2);
        root.Controls.Add(_progress, 0, 3);
        root.Controls.Add(actions, 0, 4);
        FileTransferDialogLayout.Attach(this, root, _tasks);
        ResponsiveWindowLayout.TrackDpiAndResizeBounds(this, new Size(900, 560), new Size(440, 280));
        _tasks.SelectedIndexChanged += (_, _) =>
        {
            if (_reconcilingTasks) return;
            Interlocked.Increment(ref _fileActionRevision);
            _actionNotice = null;
            UpdateSelectedTask();
        };
        _tasks.ItemDrag += (_, e) =>
        {
            if (e.Button == MouseButtons.Left && e.Item is ListViewItem { Tag: RemoteFileTransferTaskSnapshot task })
                DragReceivedFiles(task);
        };
        _tasks.KeyDown += async (_, e) =>
        {
            if (e.KeyData != (Keys.Control | Keys.C) || !_copyFiles.Visible) return;
            e.SuppressKeyPress = true;
            await CopyReceivedFilesAsync();
        };
        _copyFiles.Click += async (_, _) => await CopyReceivedFilesAsync();
        _tasks.ItemActivate += async (_, _) => await LocateReceivedFilesAsync();
        _locateFiles.Click += async (_, _) => await LocateReceivedFilesAsync();
        _cancel.Click += async (_, _) => await CancelSelectedTaskAsync();
        _close.Click += (_, _) => Close();
        CancelButton = _close;
        _refreshTimer.Tick += (_, _) => { if (Visible && WindowState != FormWindowState.Minimized) RefreshTasks(); };
        Shown += (_, _) => { RefreshTasks(); _refreshTimer.Start(); };
    }

    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        ResponsiveWindowLayout.ApplyTo(this, new Size(900, 560), new Size(440, 280), applyPreferredBounds: true);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            Interlocked.Increment(ref _fileActionRevision);
            _refreshTimer.Dispose();
        }
        base.Dispose(disposing);
    }

    internal ListView TasksForTests => _tasks;
    internal Button CancelForTests => _cancel;
    internal TextBox DetailsForTests => _details;

    internal static string[] ReceivedFiles(RemoteFileTransferTaskSnapshot task)
    {
        if (!task.CanReuseFiles) return [];
        // A file can disappear or be replaced with a directory while the
        // transfer remains in history. Never silently drag a partial batch.
        foreach (var file in task.LocalFiles)
            if (!file.Unchanged()) return [];
        return task.LocalFiles.Select(file => file.Path).ToArray();
    }

    private void ReportFileAction(RemoteFileTransferTaskSnapshot task, string message)
    {
        if (IsDisposed || Disposing) return;
        _actionNoticeTask = task.TaskId;
        _actionNotice = message;
        UpdateSelectedTask();
    }

    private const string MissingFiles = "部分文件已更改、移动或不可用，请在接收目录核对后再操作。";

    private void DragReceivedFiles(RemoteFileTransferTaskSnapshot task)
    {
        if (!task.CanReuseFiles) return;
        Interlocked.Increment(ref _fileActionRevision);
        try
        {
            var files = ReceivedFiles(task);
            if (files.Length == 0) { ReportFileAction(task, MissingFiles); return; }
            var effect = _tasks.DoDragDrop(RemoteViewerWindow.CreateRemoteDragOutDataObject(files), DragDropEffects.Copy);
            ReportFileAction(task, effect == DragDropEffects.Copy
                ? $"已拖出 {files.Length} 个文件，接收目录中的副本仍保留。" : "未完成拖放，可重新拖出或复制文件。");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException ||
                                   RemoteViewerWindow.IsRemoteDragOutOleException(ex))
        {
            ReportFileAction(task, "无法拖出文件：" + ex.Message);
        }
    }

    private async Task LocateReceivedFilesAsync()
    {
        if (_tasks.SelectedItems.Count != 1 ||
            _tasks.SelectedItems[0].Tag is not RemoteFileTransferTaskSnapshot { CanReuseFiles: true } task) return;
        long revision = Interlocked.Increment(ref _fileActionRevision);
        try
        {
            var files = await Task.Run(() => ReceivedFiles(task));
            if (revision != Interlocked.Read(ref _fileActionRevision)) return;
            if (files.Length == 0) { ReportFileAction(task, MissingFiles); return; }
            ReceivedFileSelection.Show(files);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException ||
                                   RemoteViewerWindow.IsRemoteDragOutOleException(ex))
        {
            if (revision == Interlocked.Read(ref _fileActionRevision))
                ReportFileAction(task, "无法定位文件：" + ex.Message);
        }
    }

    private async Task CopyReceivedFilesAsync()
    {
        if (_tasks.SelectedItems.Count != 1 ||
            _tasks.SelectedItems[0].Tag is not RemoteFileTransferTaskSnapshot { CanReuseFiles: true } task) return;
        long revision = Interlocked.Increment(ref _fileActionRevision);
        uint sequence = ClipboardTextService.ReadClipboardSequenceNumber();
        bool Current() => revision == Interlocked.Read(ref _fileActionRevision);
        try
        {
            var files = await Task.Run(() => ReceivedFiles(task));
            if (!Current()) return;
            if (files.Length == 0) { ReportFileAction(task, MissingFiles); return; }
            uint written = await ClipboardTextService.SetFileDropListAsync(files, () =>
                Current() && sequence == ClipboardTextService.ReadClipboardSequenceNumber());
            if (Current()) ReportFileAction(task, written == 0
                ? "剪贴板已变化，请重新复制。"
                : $"已复制 {files.Length} 个文件，可在本机文件夹按 Ctrl+V。");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or TimeoutException ||
                                   RemoteViewerWindow.IsRemoteDragOutOleException(ex))
        {
            if (Current()) ReportFileAction(task, "无法复制文件：" + ex.Message);
        }
    }

    private void ApplyColumnWidths()
    {
        if (_tasks.IsDisposed || !_tasks.IsHandleCreated || _tasks.Columns.Count != 4 || _applyingColumnWidths) return;
        _applyingColumnWidths = true;
        try
        {
            // ListView scales its font but not its native column widths. Retain
            // user resizing in logical units rather than repeatedly multiplying
            // rounded physical widths when moving between monitors.
            string[] samples = ["发送", "文件 / 任务", "1023.99 MB / 1023.99 MB · 32/32 项", "传输结束（见回执）"];
            int Measure(string text) => TextRenderer.MeasureText(text, _tasks.Font).Width +
                ResponsiveWindowLayout.ScaleLogical(12, _tasks.DeviceDpi);
            int available = Math.Max(0, _tasks.ClientSize.Width - 2);
            // Use the natural columns, not a manually expanded column, to decide when
            // to compact. A user's wide layout is restored when the window grows again.
            int[] widths = new int[4];
            int naturalWidth = 0;
            for (int i = 0; i < _tasks.Columns.Count; i++)
            {
                int minimum = Measure(samples[i]);
                naturalWidth += Math.Max(minimum, ResponsiveWindowLayout.ScaleLogical(DefaultColumnWidths[i], _tasks.DeviceDpi));
                widths[i] = Math.Max(minimum, (int)Math.Round(_logicalColumnWidths[i] * _tasks.DeviceDpi / 96d));
            }
            bool compact = _tasks.Visible && available > 0 && available < naturalWidth;
            bool modeChanged = compact != _compactColumns;
            _compactColumns = compact;
            if (compact)
            {
                // A compact row must still distinguish an upload from a pull,
                // even when both have the same file name.
                widths[0] = Measure("方向");
                widths[2] = Measure("100%");
                widths[3] = Math.Min(Measure("等待回执"), available / 2);
                int nameMinimum = Measure("文件 / 任务");
                if (widths[0] + widths[2] + widths[3] + nameMinimum > available) widths[2] = 0;
                widths[1] = Math.Max(nameMinimum, available - widths[0] - widths[2] - widths[3]);
            }
            for (int i = 0; i < widths.Length; i++)
                if (_tasks.Columns[i].Width != widths[i]) _tasks.Columns[i].Width = widths[i];
            if (modeChanged)
            {
                foreach (ListViewItem row in _tasks.Items)
                {
                    var task = (RemoteFileTransferTaskSnapshot)row.Tag!;
                    row.SubItems[2].Text = ListProgress(task);
                    row.SubItems[3].Text = ListState(task);
                }
                UpdateSelectedTask();
            }
        }
        finally { _applyingColumnWidths = false; }
    }

    internal void RefreshTasks()
    {
        if (IsDisposed || Disposing) return;
        IReadOnlyList<RemoteFileTransferTaskSnapshot> tasks = _readTasks();
        var previous = _tasks.Items.Cast<ListViewItem>().ToDictionary(item => ((RemoteFileTransferTaskSnapshot)item.Tag!).TaskId);
        bool sameOrder = _tasks.Items.Count == tasks.Count;
        for (int i = 0; sameOrder && i < tasks.Count; i++)
            sameOrder = ((RemoteFileTransferTaskSnapshot)_tasks.Items[i].Tag!).TaskId == tasks[i].TaskId;
        Guid? selected = (_tasks.SelectedItems.Count > 0 ? _tasks.SelectedItems[0].Tag as RemoteFileTransferTaskSnapshot : null)?.TaskId;
        Guid? focused = (_tasks.FocusedItem?.Tag as RemoteFileTransferTaskSnapshot)?.TaskId;
        var rows = tasks.Select(task =>
        {
            var row = previous.TryGetValue(task.TaskId, out var old) ? old : new ListViewItem();
            while (row.SubItems.Count < 4) row.SubItems.Add("");
            SetCell(0, task.Direction == RemoteFileTransferDirection.Upload ? "发送" : "取回");
            SetCell(1, task.DisplayName);
            SetCell(2, ListProgress(task));
            SetCell(3, ListState(task));
            row.Tag = task;
            if (row.ToolTipText != task.Status) row.ToolTipText = task.Status;
            return row;
            void SetCell(int index, string value) { if (row.SubItems[index].Text != value) row.SubItems[index].Text = value; }
        }).ToArray();
        if (!sameOrder)
        {
            // Native Clear/Add emits a temporary empty selection. Reconcile
            // the final selection once so a new task cannot erase the current
            // receipt selection or cancellation feedback while it is read.
            _reconcilingTasks = true;
            _tasks.BeginUpdate();
            try
            {
                _tasks.Items.Clear();
                _tasks.Items.AddRange(rows);
                var selection = rows.FirstOrDefault(row => ((RemoteFileTransferTaskSnapshot)row.Tag!).TaskId == selected)
                    ?? rows.LastOrDefault();
                if (selected.HasValue && (selection?.Tag as RemoteFileTransferTaskSnapshot)?.TaskId != selected)
                    Interlocked.Increment(ref _fileActionRevision);
                if (selection is not null) selection.Selected = true;
                var focus = rows.FirstOrDefault(row => ((RemoteFileTransferTaskSnapshot)row.Tag!).TaskId == focused);
                if (focus is not null) focus.Focused = true;
            }
            finally
            {
                try { _tasks.EndUpdate(); }
                finally { _reconcilingTasks = false; }
            }
        }
        int active = tasks.Count(task => !task.IsTerminal);
        string closeText = active == 0 ? "关闭" : "关闭面板（传输继续）";
        if (_close.Text != closeText) _close.Text = closeText;
        string summary = tasks.Count == 0 ? "暂无传输任务。发送或取回文件后，这里会显示进度和保存回执。"
            : $"进行中 {active} 项 · 共 {tasks.Count} 项";
        if (_summary.Text != summary) _summary.Text = summary;
        UpdateSelectedTask();
    }

    private void UpdateSelectedTask()
    {
        var task = _tasks.SelectedItems.Count > 0 ? _tasks.SelectedItems[0].Tag as RemoteFileTransferTaskSnapshot : null;
        bool reusable = task?.CanReuseFiles == true;
        _copyFiles.Visible = _locateFiles.Visible = reusable;
        _cancel.Visible = task is { IsTerminal: false };
        _cancel.Enabled = task is { CanCancel: true, IsTerminal: false } && !_cancellationPending.Contains(task.TaskId);
        string details = task is null ? "选择一项任务可查看详情和取消。" :
            $"任务：{task.DisplayName}\r\n当前文件：{task.CurrentFileName}\r\n{task.Status}" +
            (_compactColumns ? $"\r\n{(task.Direction == RemoteFileTransferDirection.Upload ? "发送" : "取回")}进度：{FormatProgress(task)}" : "") +
            (string.IsNullOrWhiteSpace(task.Destination) ? "" : $"\r\n保存位置：{task.Destination}") +
            (string.IsNullOrWhiteSpace(task.CancellationUnavailableReason) ? "" : $"\r\n取消说明：{task.CancellationUnavailableReason}");
        if (reusable) details = $"拖出此行或按 Ctrl+C 复制 {task!.LocalFiles.Count} 个文件，双击定位。\r\n" + details;
        if (!string.IsNullOrWhiteSpace(_actionNotice) && task?.TaskId == _actionNoticeTask)
            details = _actionNotice + "\r\n" + details;
        if (_details.Text != details)
        {
            // Progress can change while the user selects a receipt path to copy.
            // Keep selections in unchanged prefix/suffix text, never remap a
            // changed filename or carry a selection over to another task.
            string previous = _details.Text;
            int start = _details.SelectionStart, length = _details.SelectionLength;
            int preservedStart = -1;
            if (task is not null && _detailsTask == task.TaskId && length > 0)
            {
                int prefix = 0, suffix = 0, common = Math.Min(previous.Length, details.Length);
                while (prefix < common && previous[prefix] == details[prefix]) prefix++;
                while (suffix < common - prefix && previous[^(suffix + 1)] == details[^(suffix + 1)]) suffix++;
                if (start + length <= prefix) preservedStart = start;
                else if (start >= previous.Length - suffix) preservedStart = start + details.Length - previous.Length;
            }
            _details.Text = details;
            if (preservedStart >= 0) _details.Select(preservedStart, length);
        }
        else if (_detailsTask != task?.TaskId)
            _details.Select(0, 0);
        _detailsTask = task?.TaskId;
        bool indeterminate = task is { IsTerminal: false, TotalBytes: null };
        ProgressBarStyle style = indeterminate ? ProgressBarStyle.Marquee : ProgressBarStyle.Continuous;
        if (_progress.Style != style) _progress.Style = style;
        if (_progress.MarqueeAnimationSpeed != (indeterminate ? 30 : 0))
            _progress.MarqueeAnimationSpeed = indeterminate ? 30 : 0;
        int percent = task is null ? 0 : ProgressPercent(task);
        if (_progress.Value != percent) _progress.Value = percent;
    }

    internal async Task CancelSelectedTaskAsync()
    {
        if (_tasks.SelectedItems.Count == 0 || _tasks.SelectedItems[0].Tag is not RemoteFileTransferTaskSnapshot task ||
            !task.CanCancel || task.IsTerminal || !_cancellationPending.Add(task.TaskId)) return;
        UpdateSelectedTask();
        try
        {
            bool requested = await _cancelTask(task.TaskId, task.ConnectionGeneration);
            _actionNotice = requested ? "已请求取消，正在等待当前任务停止。" : "任务已结束、连接已改变，或当前阶段不支持取消。";
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or OperationCanceledException)
        { _actionNotice = "取消未完成：" + ex.Message; }
        finally
        {
            _actionNoticeTask = task.TaskId;
            _cancellationPending.Remove(task.TaskId);
            if (!IsDisposed && !Disposing) RefreshTasks();
        }
    }

    internal static string FormatProgress(RemoteFileTransferTaskSnapshot task) =>
        $"{FormatBytes(task.BytesTransferred)} / {(task.TotalBytes.HasValue ? FormatBytes(task.TotalBytes.Value) : "总量待确认")} · {task.CompletedItems}/{task.TotalItems} 项";

    private static int ProgressPercent(RemoteFileTransferTaskSnapshot task) => task.TotalBytes is > 0
        ? (int)Math.Clamp((decimal)task.BytesTransferred * 100 / task.TotalBytes.Value, 0, 100)
        : task.State == RemoteFileTransferTaskState.Completed ? 100 : 0;

    private string ListProgress(RemoteFileTransferTaskSnapshot task) => !_compactColumns ? FormatProgress(task) :
        task.TotalBytes.HasValue ? $"{ProgressPercent(task)}%" : "—";

    private string ListState(RemoteFileTransferTaskSnapshot task) => (_compactColumns, task.State) switch
    {
        (true, RemoteFileTransferTaskState.Transferring) => task.Direction == RemoteFileTransferDirection.Upload ? "正在发送" : "正在取回",
        (true, RemoteFileTransferTaskState.AwaitingReceipt) => "等待回执",
        (true, RemoteFileTransferTaskState.Completed) => "传输结束",
        _ => FormatState(task.State)
    };

    private static string FormatBytes(long value) => value >= 1024L * 1024 * 1024 ? $"{value / (1024d * 1024 * 1024):0.##} GB"
        : value >= 1024 * 1024 ? $"{value / (1024d * 1024):0.##} MB"
        : value >= 1024 ? $"{value / 1024d:0.##} KB" : $"{Math.Max(0, value)} B";

    internal static string FormatState(RemoteFileTransferTaskState state) => state switch
    {
        RemoteFileTransferTaskState.Queued => "等待发送",
        RemoteFileTransferTaskState.Preparing => "正在准备",
        RemoteFileTransferTaskState.AwaitingConfirmation => "等待确认",
        RemoteFileTransferTaskState.Transferring => "正在传输",
        RemoteFileTransferTaskState.AwaitingReceipt => "等待保存回执",
        RemoteFileTransferTaskState.Cancelling => "正在取消",
        RemoteFileTransferTaskState.Completed => "传输结束（见回执）",
        RemoteFileTransferTaskState.Cancelled => "已取消",
        _ => "未完成"
    };
}
