namespace RemoteDesk;

internal sealed class FileTransferResultDialog : Form
{
    private readonly Size _preferredSize;

    internal FileTransferResultDialog(string heading, string details)
    {
        _preferredSize = details.Length < 450 ? new Size(680, 330) : new Size(820, 475);
        Text = "文件传输结果";
        Font = new Font("Microsoft YaHei UI", 9.25f);
        StartPosition = FormStartPosition.CenterParent;
        MinimizeBox = false;
        ShowInTaskbar = false;
        AutoScaleMode = AutoScaleMode.Dpi;
        AutoScaleDimensions = new SizeF(96, 96);
        var root = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(14), ColumnCount = 1, RowCount = 2 };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        root.Controls.Add(new Label { AutoSize = true, Dock = DockStyle.Fill, UseMnemonic = false, Text = heading,
            Padding = new Padding(0, 0, 0, 10) }, 0, 0);
        var resultDetails = new TextBox { Multiline = true, ReadOnly = true, Dock = DockStyle.Fill,
            BackColor = SystemInformation.HighContrast ? SystemColors.Window : Color.FromArgb(248, 250, 252),
            MinimumSize = new Size(0, 120), AccessibleName = "实际保存位置和传输结果",
            ScrollBars = ScrollBars.Vertical, WordWrap = true, Text = details };
        root.Controls.Add(resultDetails, 0, 1);
        var close = new Button { Text = "关闭", DialogResult = DialogResult.OK };
        var copy = new Button { Text = "复制结果", Enabled = details.Length > 0 };
        copy.Click += async (_, _) =>
        {
            copy.Enabled = false;
            uint sequence = ClipboardTextService.ReadClipboardSequenceNumber();
            string label;
            try
            {
                uint written = await ClipboardTextService.SetTextAndGetSequenceAsync(details, () =>
                    !IsDisposed && !Disposing && sequence == ClipboardTextService.ReadClipboardSequenceNumber());
                label = written != 0 ? "已复制结果" : "重新复制";
            }
            catch (Exception ex) when (ex is OperationCanceledException or TimeoutException ||
                RemoteViewerWindow.IsRemoteDragOutOleException(ex)) { label = "复制失败，重试"; }
            if (IsDisposed || Disposing) return;
            copy.Text = label;
            copy.Enabled = true;
        };
        var actions = new FlowLayoutPanel { FlowDirection = FlowDirection.RightToLeft };
        actions.Controls.AddRange([close, copy]);
        FileTransferDialogLayout.Attach(this, root, resultDetails, actions, close);
        ResponsiveWindowLayout.TrackDpiAndResizeBounds(this, _preferredSize, new Size(440, 270));
        AcceptButton = CancelButton = close;
        ActiveControl = close;
    }

    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        ResponsiveWindowLayout.ApplyTo(this, _preferredSize, new Size(440, 270), applyPreferredBounds: true);
    }

    internal static string FormatHeading(RemoteFilePasteResult result)
    {
        var parts = new List<string>();
        int saved = result.Results?.Count(item => item.Success && item.SaveConfirmed) ?? 0;
        if (result.Cancelled) parts.Add("已取消");
        if (saved > 0) parts.Add($"已确认保存 {saved} 项");
        if (result.SentFiles > saved) parts.Add($"已发送 {result.SentFiles - saved} 项，保存待核实");
        if (result.FailedFiles > 0) parts.Add($"未完成 {result.FailedFiles} 项");
        if (result.SkippedMissing + result.SkippedDirectories > 0)
            parts.Add($"已跳过 {result.SkippedMissing + result.SkippedDirectories} 项");
        if (result.Truncated) parts.Add("超过上限的项目未发送");
        return parts.Count > 0 ? string.Join("  ·  ", parts) : "没有可发送的文件";
    }

    internal static string FormatDetails(RemoteFilePasteResult result, string destinationNote, bool remotePasteRequested)
    {
        var lines = new List<string>();
        if (result.Cancelled) lines.Add("已保存的文件保留，未开始的项目没有发送。\r\n");
        if (result.Results is not null)
            foreach (var item in result.Results.OrderBy(item => !item.Success ? 0 : item.SaveConfirmed ? 2 : 1))
            {
                string state = !item.Success ? "未完成" : item.SaveConfirmed ? "已保存" : "已发送，保存待核实";
                lines.Add($"{state}：{item.Name}\r\n{item.Details}\r\n");
            }
        else if (!string.IsNullOrWhiteSpace(result.FailureMessage)) lines.Add(result.FailureMessage);
        if (result.SkippedMissing > 0) lines.Add($"跳过 {result.SkippedMissing} 个不可访问项目。");
        if (result.Truncated) lines.Add("选择数量超过本次上限，未列入的项目没有发送。");
        if (result.ArchivedDirectories > 0) lines.Add("文件夹已打包为 ZIP，接收端不会自动解压。");
        if (remotePasteRequested) lines.Add("已请求在远端当前窗口粘贴。回执仅说明接收副本的位置，无法确认目标窗口是否接受粘贴。");
        if (!string.IsNullOrWhiteSpace(destinationNote)) lines.Add(destinationNote);
        return string.Join("\r\n", lines).TrimEnd('\r', '\n');
    }

    internal static void ShowResults(IWin32Window owner, RemoteFilePasteResult result, string destinationNote, bool remotePasteRequested = false)
    {
        using var dialog = new FileTransferResultDialog(FormatHeading(result),
            FormatDetails(result, destinationNote, remotePasteRequested));
        dialog.ShowDialog(owner);
    }
}
