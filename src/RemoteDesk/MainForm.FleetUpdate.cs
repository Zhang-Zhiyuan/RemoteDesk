using System.Text.Json;

namespace RemoteDesk;

public sealed partial class MainForm
{
    private readonly CheckBox _fleetAutoUpdate = new() { Text = "本机空闲时自动安装中继上的新版", AutoSize = true };
    private Button _fleetCheck = null!;
    private bool _fleetWorking;
    private DateTime _nextFleetAttempt;
    private Form? _fleetCenter;

    private bool CanApplyFleetUpdate(RelayConnectionOptions options) =>
        !_isClosing && !IsDisposed && _settings.Relay.AutoUpdate && _settings.Relay.RegisterThisDevice &&
        string.Equals(_settings.Relay.TlsCertificateSha256, options.TlsCertificateSha256, StringComparison.OrdinalIgnoreCase) &&
        (_hostServer.IsRunning || Volatile.Read(ref _sshHostOptions).IsAvailable) && !_hostServer.HasConnectedClients &&
        !_relayHostConnector.HasActiveBridges && !_viewerClient.IsConnected && !_viewerActionInProgress &&
        !IsViewerReconnecting() && _additionalScreens.Count == 0 && _sshOpening is null &&
        !_sshTerminals.Any(terminal => terminal.IsActive) && !_relayOperationInProgress && !_relayDeploymentQueued;

    private async Task HandleFleetOfferAsync(RelayConnectionOptions options, JsonElement offer, CancellationToken token)
    {
        if (_fleetWorking || token.IsCancellationRequested || _isClosing || IsDisposed ||
            !offer.TryGetProperty("version", out var value) || value.ValueKind != JsonValueKind.String ||
            value.GetString() is not { Length: <= 17 } offeredVersion || !Version.TryParse(offeredVersion, out var candidate) ||
            candidate <= FleetUpdate.InstalledVersion) return;
        void Report(string stage, int? percent = null)
        {
            if (!token.IsCancellationRequested) _relayHostConnector.ReportUpdate(new(stage, offeredVersion, percent));
        }
        string Deferred() => !_settings.Relay.AutoUpdate ? "disabled" :
            _viewerClient.IsConnected || _viewerActionInProgress || IsViewerReconnecting() || _additionalScreens.Count > 0 ? "viewing" :
            _hostServer.HasConnectedClients ? "hosting" :
            _relayHostConnector.HasActiveSsh || _sshOpening is not null || _sshTerminals.Any(t => t.IsActive) ? "ssh" : "busy";
        if (!CanApplyFleetUpdate(options)) { Report(Deferred()); return; }
        if (DateTime.UtcNow < _nextFleetAttempt) return;
        _fleetWorking = true;
        string? file = null;
        try
        {
            using var publisher = FleetUpdate.LoadPublisher();
            var update = FleetUpdate.Verify(offer, publisher);
            if (update.Version <= FleetUpdate.InstalledVersion ||
                RemoteDeskBuildInfo.CompareBuildStamps(update.Build, RemoteDeskBuildInfo.BuildStamp) is not > 0)
            { Report("invalid"); return; }
            if (!await Task.Run(() => RemoteUpdater.CanApplyRemoteUpdate, token)) { Report("unsupported"); return; }
            string target = RemoteUpdater.GetCurrentPackagePath();
            string directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RemoteDesk", "FleetUpdate");
            Directory.CreateDirectory(directory);
            if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0) throw new IOException("更新目录指向其他位置。");
            string retry = Path.Combine(directory, "attempt");
            var previous = new FileInfo(retry);
            if (previous.Exists && (previous.Attributes & FileAttributes.ReparsePoint) == 0 && previous.Length == 64 &&
                previous.LastWriteTimeUtc.AddHours(1) > DateTime.UtcNow && File.ReadAllText(retry) == update.Sha256)
            { Report("retry"); return; }
            SetRelayStatus($"正在下载 RemoteDesk {update.Version}，空闲时安装。", MutedTextColor);
            foreach (var orphan in new DirectoryInfo(directory).EnumerateFiles("*.exe"))
                if (Guid.TryParseExact(Path.GetFileNameWithoutExtension(orphan.Name), "N", out _) &&
                    (orphan.Attributes & FileAttributes.ReparsePoint) == 0 && orphan.LastWriteTimeUtc < DateTime.UtcNow.AddHours(-1))
                    RemoteUpdater.DeleteRejectedReceivedPackage(orphan.FullName);
            file = Path.Combine(directory, $"{Guid.NewGuid():N}.exe");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromMinutes(10));
            Report("download", 0);
            await update.DownloadAsync(options, file, timeout.Token, percent =>
            {
                if (percent == 100) Report("verify");
                else Report("download", percent);
            });
            if (token.IsCancellationRequested) return;
            void ShowDeferred()
            {
                Report(Deferred());
                if (!_isClosing && !IsDisposed && _settings.Relay.AutoUpdate)
                    SetRelayStatus($"已暂缓安装 RemoteDesk {update.Version}，空闲后将重新检查。", MutedTextColor);
            }
            if (!CanApplyFleetUpdate(options))
            {
                ShowDeferred();
                return;
            }
            int port = _hostServer.IsRunning ? _hostServer.ListeningPort : 0;
            // The helper has already received its health check and resume
            // arguments. Don't resume a listener the user has since stopped.
            bool Idle() => !token.IsCancellationRequested && !IsDisposed &&
                (bool)Invoke(new Func<bool>(() => !token.IsCancellationRequested && CanApplyFleetUpdate(options) &&
                    (_hostServer.IsRunning ? _hostServer.ListeningPort : 0) == port));
            try
            {
                Report("install");
                await Task.Run(() => RemoteUpdater.ScheduleApplyAndRestart(file, target, Environment.ProcessId, port,
                    msg => _diagnosticLog.Append("UPDATE", msg), Environment.Exit, update.Sha256, update.Build, Idle, retry), token);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                ShowDeferred();
                return;
            }
            file = null; // The updater now owns this file, including rollback and cleanup.
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (FleetDownloadBusyException busy)
        {
            _nextFleetAttempt = DateTime.UtcNow.AddSeconds(busy.RetrySeconds);
            Report("capacity");
            if (!_isClosing && !IsDisposed)
                SetRelayStatus($"中继下载繁忙，约 {busy.RetrySeconds} 秒后自动重试。", MutedTextColor);
        }
        catch (Exception ex)
        {
            Report(ex switch
            {
                System.Security.Cryptography.CryptographicException or InvalidDataException or FormatException => "invalid",
                OperationCanceledException or EndOfStreamException or TimeoutException or System.Net.Sockets.SocketException => "network",
                IOException { HResult: unchecked((int)0x80070070) } => "space",
                _ => "failed"
            });
            _nextFleetAttempt = DateTime.UtcNow.AddMinutes(2);
            if (!_isClosing && !IsDisposed) SetRelayStatus($"自动更新稍后重试：{ex.Message}", DangerColor);
        }
        finally
        {
            if (file is not null) RemoteUpdater.DeleteRejectedReceivedPackage(file);
            _fleetWorking = false;
        }
    }

    private void ShowFleetCenter()
    {
        if (_fleetCenter is { IsDisposed: false })
        {
            _fleetCenter.WindowState = FormWindowState.Normal;
            _fleetCenter.Activate();
            return;
        }
        _fleetCenter = CreateFleetCenter();
        _fleetCenter.Show(this);
    }

    internal Form CreateFleetCenter()
    {
        int Px(int size) => LogicalToDeviceUnits(size);
        var bounds = Screen.FromControl(this).WorkingArea;
        var window = new Form
        {
            Text = "更新中心 · RemoteDesk", StartPosition = FormStartPosition.CenterParent,
            Size = new Size(Math.Min(bounds.Width, Px(870)), Math.Min(bounds.Height, Px(530))),
            Font = Font, BackColor = SurfaceBackColor, Padding = new Padding(Px(14)),
            AutoScaleMode = AutoScaleMode.Dpi
        };
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3, AutoScroll = true };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        var actions = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, WrapContents = true };
        var refresh = CreateSecondaryButton("刷新状态");
        var notify = CreatePrimaryButton("通知设备检查更新");
        actions.Controls.AddRange([refresh, notify]);
        ConfigureWrappedActionRow(actions);
        var status = CreateStatusLine("正在读取在线设备…");
        status.Dock = DockStyle.Fill;
        var table = new DataGridView
        {
            Dock = DockStyle.Fill, ReadOnly = true, RowHeadersVisible = false, MultiSelect = false,
            AllowUserToAddRows = false, AllowUserToDeleteRows = false, AllowUserToResizeRows = false,
            SelectionMode = DataGridViewSelectionMode.FullRowSelect, BackgroundColor = SurfaceBackColor,
            BorderStyle = BorderStyle.None, AutoSizeRowsMode = DataGridViewAutoSizeRowsMode.AllCells,
            ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.AutoSize,
            AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill
        };
        table.DefaultCellStyle.WrapMode = DataGridViewTriState.True;
        table.DefaultCellStyle.Padding = new Padding(Px(4));
        foreach (var (name, width) in new[] { ("设备", 140), ("平台", 90), ("当前版本", 95), ("中继版本", 95), ("更新状态", 210) })
        {
            var column = table.Columns[table.Columns.Add(name, name)];
            column.MinimumWidth = Px(width);
            column.FillWeight = width;
            column.SortMode = DataGridViewColumnSortMode.NotSortable;
        }
        // Keep the reason next to the device name on narrow and high-DPI screens.
        table.Columns["更新状态"]!.DisplayIndex = 1;
        layout.Controls.Add(actions, 0, 0);
        layout.Controls.Add(table, 0, 1);
        layout.Controls.Add(status, 0, 2);
        window.Controls.Add(layout);
        var cancel = CancellationTokenSource.CreateLinkedTokenSource(_relayOperationCancellation.Token);
        var token = cancel.Token;
        var timer = new System.Windows.Forms.Timer { Interval = 5000 };
        bool working = false;
        string result = "";
        (string Id, string Name, string Platform, string Build, FleetStatus State)[]? snapshot = null;
        async Task Refresh(bool check)
        {
            if (working || token.IsCancellationRequested || window.WindowState == FormWindowState.Minimized) return;
            working = true;
            refresh.Enabled = notify.Enabled = false;
            try
            {
                if (!IsRelayConfigured()) { window.Close(); return; }
                var options = CreateRelayOptions(_settings.Relay.DeviceId);
                if (check)
                {
                    status.Text = "正在通知设备检查更新…";
                    result = await CheckFleetAsync(options, token);
                }
                var devices = await RelayTunnelClient.ListDevicesAsync(options, token);
                if (token.IsCancellationRequested) return;
                if (!IsRelayConfigured() || options != CreateRelayOptions(_settings.Relay.DeviceId)) { window.Close(); return; }
                var rows = devices.Select(d => (d.DeviceId, d.MachineName, d.Platform, d.BuildDisplay, d.UpdateStatus)).ToArray();
                if (snapshot is null || !snapshot.SequenceEqual(rows))
                {
                    PopulateFleetRows(table, devices, options.DeviceId);
                    snapshot = rows;
                }
                status.Text = $"{DateTime.Now:HH:mm:ss} · 在线 {devices.Count} 台 · 已是最新 {devices.Count(d => d.UpdateStatus.Stage == "current")} 台。"
                    + result + "每 5 秒刷新，设备空闲后按本机设置安装。";
                status.ForeColor = MutedTextColor;
            }
            catch (Exception error)
            {
                if (token.IsCancellationRequested) return;
                result = "";
                status.Text = $"刷新失败，当前列表可能已过期。{error.Message}";
                status.ForeColor = DangerColor;
            }
            finally
            {
                working = false;
                if (!token.IsCancellationRequested) refresh.Enabled = notify.Enabled = true;
            }
        }
        refresh.Click += async (_, _) => await Refresh(false);
        notify.Click += async (_, _) => await Refresh(true);
        timer.Tick += async (_, _) => await Refresh(false);
        window.Shown += async (_, _) => { timer.Start(); await Refresh(false); };
        window.Disposed += (_, _) =>
        {
            timer.Dispose(); cancel.Cancel(); cancel.Dispose();
            if (_fleetCenter == window) _fleetCenter = null;
        };
        return window;
    }

    internal static void PopulateFleetRows(DataGridView table, IEnumerable<RelayOnlineDevice> devices, string localId)
    {
        int top = table.FirstDisplayedScrollingRowIndex;
        int left = table.HorizontalScrollingOffset;
        string? selected = table.CurrentRow?.Tag as string;
        table.Rows.Clear();
        foreach (var device in devices)
        {
            var update = device.UpdateStatus;
            string name = device.MachineName + (device.DeviceId == localId ? "（本机）" : "");
            int index = table.Rows.Add(name, device.Platform, device.BuildDisplay,
                update.Target.Length > 0 ? update.Target : "—", update.Display);
            table.Rows[index].Tag = device.DeviceId;
            if (selected == device.DeviceId) table.CurrentCell = table.Rows[index].Cells[0];
        }
        if (top > 0 && top < table.RowCount) table.FirstDisplayedScrollingRowIndex = top;
        if (left > 0) table.HorizontalScrollingOffset = left;
    }

    private static async Task<string> CheckFleetAsync(RelayConnectionOptions options, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(12));
        var (client, stream) = await RelayTls.ConnectAsync(options, timeout.Token);
        using (client)
        using (stream)
        {
            await RelayTls.WriteJsonAsync(stream, new { version = 1, role = "update-check", token = options.AccessToken }, timeout.Token);
            using var reply = await RelayTls.ReadJsonAsync(stream, timeout.Token);
            RelayTls.EnsureSuccess(reply.RootElement);
            return $"已通知 {reply.RootElement.GetProperty("notified").GetInt32()} 台可升级设备。";
        }
    }
}
