namespace RemoteDesk;

public sealed partial class MainForm
{
    private bool _relayDeploymentQueued;
    private CancellationTokenSource? _cancelDeploymentWait;
    private TableLayoutPanel _relayDeploymentNotice = null!;
    private Label _relayDeploymentMessage = null!;
    private Button _relayDeploymentAction = null!;
    private sealed class DeploymentWaitCanceledException : Exception { }

    private void AddRelayDeploymentNotice(TableLayoutPanel parent)
    {
        _relayDeploymentMessage = CreateStatusLine(string.Empty);
        _relayDeploymentMessage.Dock = DockStyle.Fill;
        _relayDeploymentMessage.TextAlign = ContentAlignment.MiddleLeft;
        _relayDeploymentAction = CreateSecondaryButton("取消等待");
        _relayDeploymentAction.Click += (_, _) =>
        {
            if (_cancelDeploymentWait is { } waiting)
            {
                _relayDeploymentAction.Enabled = false;
                waiting.Cancel();
            }
            else _relayDeploymentNotice.Visible = false;
        };
        _relayDeploymentNotice = new BufferedTableLayoutPanel
        {
            Name = "relayDeploymentNotice", Visible = false, Dock = DockStyle.Top,
            AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, RowCount = 1, ColumnCount = 2,
            BackColor = SurfaceMutedColor, Margin = new Padding(0, 6, 0, 0), Padding = new Padding(8, 4, 8, 4)
        };
        _relayDeploymentNotice.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        _relayDeploymentNotice.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        _relayDeploymentNotice.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        _relayDeploymentNotice.Controls.Add(_relayDeploymentMessage, 0, 0);
        _relayDeploymentNotice.Controls.Add(_relayDeploymentAction, 1, 0);
        parent.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        parent.Controls.Add(_relayDeploymentNotice, 0, 3);
        parent.SetColumnSpan(_relayDeploymentNotice, 2);
    }

    private void ShowDeploymentNotice(string message, bool dismiss = false)
    {
        if (_isClosing || IsDisposed) return;
        _relayDeploymentMessage.Text = message;
        _relayDeploymentAction.Text = dismiss ? "关闭" : "取消等待";
        _relayDeploymentAction.Enabled = true;
        _relayDeploymentAction.Visible = dismiss || _cancelDeploymentWait is not null;
        _relayDeploymentNotice.Visible = true;
    }

    private Func<Func<bool>, CancellationToken, Task> CreateDeploymentWait(RelayProvisionRequest request)
    {
        var options = CreateRelayOptions(_settings.Relay.DeviceId);
        if (!StringComparer.OrdinalIgnoreCase.Equals(options.ServerAddress, request.ServerAddress) ||
            options.Port != request.RelayPort || _settings.Relay.SshPort != request.SshPort)
            throw new InvalidOperationException("中继设置已变更，请重新打开部署窗口。");
        var ui = TaskScheduler.FromCurrentSynchronizationContext();
        var monitor = new RelayDeploymentWait(TimeProvider.System);
        return (connected, token) => Task.Factory.StartNew(
            () => WaitOnUiAsync(connected, token), token, TaskCreationOptions.None, ui).Unwrap();

        async Task WaitOnUiAsync(Func<bool> connected, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(token);
            _cancelDeploymentWait = wait;
            _relayOperationInProgress = false;
            UpdateRelayActionState();
            ShowDeploymentNotice("中继正在使用，等待空闲后自动升级。请保持 RemoteDesk 运行。");
            try
            {
                await monitor.WaitAsync(
                    ct => connected() ? RelayDeploymentHealth.ReadAsync(options, ct)
                        : throw new IOException("管理 SSH 已断开，请重新发起部署。"),
                    () => _viewerClient.IsConnected || _viewerActionInProgress || IsViewerReconnecting() ||
                        _sshOpening is not null || _sshTerminals.Any(terminal => terminal.IsActive) ||
                        _relayHostConnector.HasActiveBridges || _fleetWorking,
                    message => ShowDeploymentNotice(message), wait.Token);
                wait.Token.ThrowIfCancellationRequested();
            }
            catch (OperationCanceledException) when (wait.IsCancellationRequested && !token.IsCancellationRequested)
            {
                throw new DeploymentWaitCanceledException();
            }
            finally
            {
                _cancelDeploymentWait = null;
                _relayOperationInProgress = true;
                if (!_isClosing && !IsDisposed)
                {
                    _relayDeploymentAction.Visible = false;
                    UpdateRelayActionState();
                }
            }
            // Cancellation and this transition are serialized by the UI thread.
            ShowDeploymentNotice("中继已空闲，正在重新检查并应用更新…");
        }
    }
}
