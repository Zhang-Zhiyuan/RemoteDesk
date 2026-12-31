namespace RemoteDesk;

public sealed partial class MainForm
{
    private Button _viewerInputPauseButton = null!;

    private Button CreateViewerFileMenuButton()
    {
        var button = CreateSecondaryButton("文件传输 ▾");
        button.Name = "viewerFileMenuButton";
        button.AccessibleName = "文件传输";
        button.ContextMenuStrip = _viewerFileMenu;
        SetToolTip(button, "发送或取回文件。断开连接后仍可查看传输任务、打开本机接收目录。");
        button.Click += (_, _) => _viewerFileMenu.Show(button, new Point(0, button.Height));
        _viewerFileMenu.Opening += (_, _) =>
        {
            _viewerFileMenu.Font = button.Font;
            UpdateViewerFileMenu(_viewerClient.IsConnected, NormalizeCapabilities(_connectedViewerCapabilities));
        };
        button.Disposed += (_, _) => _viewerFileMenu.Dispose();
        return button;
    }

    private void UpdateViewerFileMenu(bool connected, RemoteDeviceCapabilities capabilities) =>
        _viewerFileMenu.UpdateState(connected, capabilities, _viewerClient.IsLocalInputPaused,
            _selectingOrSendingFiles || _pastingClipboardFilesFromMain,
            _pullingRemoteFilesFromMain || _viewerClient.IsRemoteClipboardFileRequestPending,
            _remoteFilePullStatusStage);

    private void OnViewerLocalInputPausedChanged(bool paused) => OnUi(() =>
    {
        ApplyViewerCapabilityState(_viewerClient.IsConnected);
        SetViewerStatus(paused
            ? "仅观看已开启。键鼠和远端粘贴已暂停，仍可通过“文件传输”收发文件。"
            : "本地输入暂停已关闭；是否可控制取决于远端权限。", MutedTextColor);
    });

    private void ShowTransferTasks()
    {
        if (!_isClosing && !IsDisposed) FileTransferTasksWindow.ShowFor(_viewerClient);
    }
}

internal sealed class ViewerFileMenu : ContextMenuStrip
{
    internal ToolStripMenuItem SendFiles { get; } = new("发送文件…");
    internal ToolStripMenuItem SendFolder { get; } = new("发送文件夹…");
    internal ToolStripMenuItem SendClipboardFiles { get; } = new("发送已复制的文件…") { ShortcutKeyDisplayString = "Ctrl+V" };
    internal ToolStripMenuItem Pull { get; } = new(RemoteFilePullUi.DefaultButtonText) { ShortcutKeyDisplayString = RemoteFilePullUi.ShortcutText };
    internal ToolStripMenuItem Tasks { get; } = new("传输任务") { ToolTipText = "查看进度、取消任务，或定位已取回的文件。" };
    internal ToolStripMenuItem OpenDirectory { get; } = new("打开本机接收目录");
    internal ToolStripLabel Notice { get; } = new() { Enabled = false };

    internal ViewerFileMenu()
    {
        ShowImageMargin = false;
        Items.AddRange(new ToolStripItem[] {
            Notice, SendFiles, SendFolder, SendClipboardFiles, Pull, new ToolStripSeparator(), Tasks, OpenDirectory });
        UpdateState(false, default, false, false, false, RemoteFilePullStatusStage.Other);
    }

    internal void UpdateState(bool connected, RemoteDeviceCapabilities capabilities, bool paused,
        bool sending, bool pulling, RemoteFilePullStatusStage stage)
    {
        bool send = capabilities.HasFlag(RemoteDeviceCapabilities.FileReceive);
        bool pull = capabilities.HasFlag(RemoteDeviceCapabilities.FileSend);
        bool checksum = capabilities.HasFlag(RemoteDeviceCapabilities.FileChecksum);
        SendFiles.Enabled = SendFolder.Enabled = SendClipboardFiles.Enabled = connected && send && !sending;
        Pull.Enabled = connected && pull && !pulling;
        Pull.Text = pulling && connected
            ? stage == RemoteFilePullStatusStage.Receiving ? "正在取回文件…" : "等待远端文件…"
            : RemoteFilePullUi.DefaultButtonText;
        string check = checksum ? " 支持 SHA-256 校验。" : "";
        SendFiles.ToolTipText = "选择本机文件，确认后发到远端接收目录。" + check;
        SendFolder.ToolTipText = "选择本机文件夹，打包为 ZIP 发到远端接收目录。" + check;
        SendClipboardFiles.ToolTipText = "发送在资源管理器中复制的文件或文件夹。" + check;
        Pull.ToolTipText = RemoteFilePullUi.BuildAvailableToolTip(checksum);
        Notice.Text = !connected ? "连接远程桌面后可收发文件"
            : !send && !pull ? "此设备不支持文件传输"
            : sending ? "正在发送，可在传输任务中查看进度"
            : !send ? "此设备仅支持取回文件"
            : !pull ? "此设备仅支持发送文件到远端"
            : paused ? "仅观看中，仍可确认收发文件" : "";
        Notice.Available = Notice.Text.Length > 0;
    }
}
