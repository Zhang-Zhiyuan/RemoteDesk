namespace RemoteDesk;

public sealed partial class MainForm
{
    private Button _directSshButton = null!;

    private RemoteDeviceListItem? SelectedDirectEndpoint()
    {
        var row = GetSelectedRemoteDevice();
        return row is not null && DirectSshTarget.SameHost(row.Address, _viewerHostBox.Text) &&
            row.Port == (int)_viewerPortBox.Value ? row : null;
    }

    private IEnumerable<DirectSshPreference> DirectSshHistory(string address, RemoteDeviceListItem? row)
    {
        bool reused = _discoveredHostsBox.Items.OfType<RemoteDeviceListItem>()
            .Any(item => item.ReplacedAtAddress && DirectSshTarget.SameHost(item.Address, address));
        return DirectSshPreference.ForDevice(_settings.Viewer.DirectSshTargets, address, row?.DirectoryDeviceId, reused);
    }

    private static string DirectHostSystem(RemoteDeviceListItem? row) => row?.KnownPlatform switch
    {
        RemoteDevicePlatforms.Windows => "Windows 原生",
        null or "" or RemoteDevicePlatforms.Unknown => "按地址连接（系统待确认）",
        string platform => platform
    };

    private static bool MayChooseWsl(RemoteDeviceListItem? row) =>
        row?.KnownPlatform is null or "" or RemoteDevicePlatforms.Unknown or RemoteDevicePlatforms.Windows;

    private void UpdateDirectSshButton()
    {
        if (_directSshButton is null) return;
        var row = SelectedDirectEndpoint();
        bool wsl = MayChooseWsl(row) && DirectSshHistory(_viewerHostBox.Text.Trim(), row).FirstOrDefault()?.Wsl == true;
        string label = wsl ? "WSL" : row?.KnownPlatform is null or "" or RemoteDevicePlatforms.Unknown ? "选择系统" : DirectHostSystem(row);
        _directSshButton.Text = $"SSH / Codex · {label}…";
        _directSshButton.Enabled = row?.ReplacedAtAddress != true;
        string hint = row?.ReplacedAtAddress == true ? "此地址已由另一设备使用。请选择正在监听的设备。" :
            "选择目标系统并打开终端、VS Code 或 Codex 会话。";
        if (_toolTip.GetToolTip(_directSshButton) != hint) SetToolTip(_directSshButton, hint);
    }

    private Button CreateCodexSessionMenuButton()
    {
        var button = CreateSecondaryButton("远端 Codex 会话 ▾");
        button.Name = "remoteCodexSessions";
        button.AccessibleName = "远端 Codex 会话";
        button.Anchor = AnchorStyles.Right;
        button.AutoSizeMode = AutoSizeMode.GrowAndShrink;
        button.Margin = Padding.Empty;
        var menu = new ContextMenuStrip();
        menu.Items.Add("IP 直连…", null, (_, _) => OpenDirectSsh(codexOnly: true));
        var relay = new ToolStripMenuItem("公网中继");
        menu.Items.Add(relay);
        menu.Opening += (_, _) =>
        {
            while (relay.DropDownItems.Count > 0) relay.DropDownItems[0].Dispose();
            long generation = _relayConfigurationGeneration;
            if (IsRelayConfigured())
            {
                foreach (var device in _relayDevicesList.Items.Cast<ListViewItem>().Select(i => i.Tag).OfType<RelayOnlineDevice>().Where(d => d.SupportsSsh))
                {
                    foreach (var system in SshDestinations(device).Where(s => s.Available))
                    {
                        string label = (device.MachineName + " · " + system.Label).Replace("&", "&&");
                        var entry = relay.DropDownItems.Add(label, null, async (_, _) =>
                        {
                            if (generation == _relayConfigurationGeneration && SelectRelaySshTarget(device.DeviceId, system.Id))
                                await ConfigureSshAliasAsync(openCodex: true);
                            else
                            {
                                _tabs.SelectedTab = _relayPage;
                                SetRelayStatus("中继设备已变化，请刷新在线设备后再选择。", MutedTextColor);
                            }
                        });
                        entry.Enabled = !_isClosing && _sshOpening is null && !_relayOperationInProgress;
                    }
                }
            }
            if (relay.DropDownItems.Count > 0) relay.DropDownItems.Add(new ToolStripSeparator());
            relay.DropDownItems.Add(IsRelayConfigured() ? "查看或刷新在线设备…" : "设置公网中继…", null, async (_, _) =>
            {
                bool alreadyOpen = _tabs.SelectedTab == _relayPage;
                _tabs.SelectedTab = _relayPage;
                if (alreadyOpen && IsRelayConfigured()) await RefreshRelayDevicesAsync(silent: false);
            });
        };
        button.ContextMenuStrip = menu;
        button.Click += (_, _) => menu.Show(button, new Point(0, button.Height));
        button.Disposed += (_, _) => menu.Dispose();
        return button;
    }

    private void OpenDirectSsh(bool codexOnly = false)
    {
        using var dialog = CreateDirectSshDialog(codexOnly);
        switch (dialog.ShowDialog(this))
        {
            case DialogResult.Yes: _ = ConfigureSshAliasAsync(openCodex: true); break;
            case DialogResult.Retry: _ = ConfigureSshAliasAsync(openEditor: true); break;
            case DialogResult.Continue: _ = OpenSshTerminalAsync(); break;
        }
    }

    private Form CreateDirectSshDialog(bool codexOnly)
    {
        string device = _viewerHostBox.Text.Trim();
        var row = SelectedDirectEndpoint();
        if (row?.ReplacedAtAddress == true) { row = null; device = ""; }
        var history = DirectSshHistory(device, row).ToList();
        // A directory refresh can change the main form while this dialog is open.
        int deskPort = (int)_viewerPortBox.Value;
        string deviceKey = _viewerPasswordBox.Text;
        var previous = history.FirstOrDefault(p => !p.Wsl);
        var previousPairing = history.FirstOrDefault(p => !p.Wsl && p.PairingId.HasValue);
        string? deviceId = row?.DirectoryDeviceId;
        string? relayPin = _settings.Relay.TlsCertificateSha256;
        long relayGeneration = _relayConfigurationGeneration;
        var profiles = _settings.Viewer.SshProfiles.ToList();
        if (!_layoutPreview && deviceId != null && IsRelayConfigured())
        {
            // The user may have set up only a VS Code / command-line alias.
            var route = CreateRelayOptions(deviceId);
            string alias = SshTerminalLauncher.HostKeyAlias(route.TlsCertificateSha256, deviceId);
            if (!profiles.Any(p => p.HostKeyAlias == alias) && CommandLogin(route, alias) is { } saved)
                profiles.Add(saved);
        }
        DirectSshLogin? approved = null;
        string native = DirectHostSystem(row);
        var peer = row?.DirectoryDeviceId is { } knownId ? RelayRow(knownId)?.Tag as RelayOnlineDevice : null;
        bool hasWsl = peer?.WslDestinations.Count > 0;
        string name = row?.DisplayName ?? device;
        string title = codexOnly ? "远端 Codex 会话 · IP 直连" : "SSH 直连";
        var dialog = new Form { Text = name.Length == 0 ? title : $"{title} · {name}", Font = Font, AutoScaleMode = AutoScaleMode.Dpi,
            StartPosition = FormStartPosition.CenterParent, MinimizeBox = false, MaximizeBox = false };
        var panel = new TableLayoutPanel { Dock = DockStyle.Fill, AutoScroll = true, Padding = new Padding(14),
            ColumnCount = 1, RowCount = 0, GrowStyle = TableLayoutPanelGrowStyle.AddRows };
        KeepSshFieldsReachable(panel);
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        void Field(string label, Control input)
        {
            panel.Controls.Add(new Label { Text = label, AutoSize = true, Dock = DockStyle.Top });
            input.Dock = DockStyle.Top; input.AccessibleName = label; panel.Controls.Add(input);
        }
        var system = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList };
        system.Items.Add(native);
        if (MayChooseWsl(row)) system.Items.Add("WSL（Linux 子系统）");
        if (row?.KnownPlatform is null or "" or RemoteDevicePlatforms.Unknown)
            system.Items.AddRange(["Windows 原生", "Linux"]);
        var host = new TextBox { MaxLength = 253 };
        var port = new TextBox { MaxLength = 5, PlaceholderText = "留空使用 SSH 配置，通常为 22" };
        var user = new TextBox { MaxLength = 128, PlaceholderText = "留空使用 SSH 配置" };
        Field("目标系统", system); Field("SSH 主机 / IP", host);
        var useLogin = new CheckBox { Name = "directDeviceLogin", Text = "用设备密钥连接 Windows", AutoSize = true, Dock = DockStyle.Top };
        ResponsiveWindowLayout.ConfigureWrappedCheckBox(useLogin);
        panel.Controls.Add(useLogin);
        Field("SSH 端口", port); Field("系统账号", user);
        var windowsHelp = WindowsSshHelpLink(dialog);
        var autoPair = new Button { Name = "directWindowsPair", Text = "用设备密钥配对 Windows…", AutoSize = true };
        panel.Controls.Add(autoPair);
        panel.Controls.Add(windowsHelp);
        var endpoint = new Label { Name = "sshEndpointPreview", AutoSize = true, Dock = DockStyle.Top, UseMnemonic = false, Margin = new Padding(3, 8, 3, 4) };
        var hint = new Label { Name = "sshEndpointHint", AutoSize = true, Dock = DockStyle.Top, UseMnemonic = false };
        panel.Controls.Add(endpoint); panel.Controls.Add(hint);
        var pair = new LinkLabel { Text = "配置 Linux / WSL 的 SSH 免密登录…", AutoSize = true, Dock = DockStyle.Top };
        panel.Controls.Add(pair);
        panel.ClientSizeChanged += (_, _) => endpoint.MaximumSize = hint.MaximumSize = new Size(
            Math.Max(1, panel.ClientSize.Width - panel.Padding.Horizontal - hint.Margin.Horizontal), 0);
        int? windowsSshPort = row?.WindowsSshPort;
        string reportedPort = windowsSshPort is > 0 ? windowsSshPort.ToString()! : "";
        var drafts = new Dictionary<string, (string Host, string Port, string User)>();
        foreach (var preference in history.Where(p => !p.PairingId.HasValue))
            drafts.TryAdd(preference.Wsl ? "WSL" : native, (DirectSshTarget.SameHost(preference.Target.Host, preference.Device) ? device : preference.Target.Host,
                preference.UseReportedPort && windowsSshPort is not null ? reportedPort : preference.Target.Port?.ToString() ?? "",
                preference.Target.Username));
        var terminal = new Button { Text = "打开终端", AutoSize = true };
        var editor = new Button { Text = "用 VS Code 打开", AutoSize = true };
        var codex = new Button { Text = codexOnly ? "打开 Codex 会话" : "Codex 会话", AutoSize = true };
        bool checkingPort = false;
        string? displayed = null;
        bool IsWsl() => system.SelectedItem as string == "WSL（Linux 子系统）";
        string TargetLabel() => IsWsl() ? "WSL" : system.SelectedItem?.ToString() ?? native;
        bool WindowsOption() => TargetLabel() is "Windows 原生" or "按地址连接（系统待确认）";
        bool SameDevice() => device.Length != 0 && DirectSshTarget.SameHost(host.Text, device);
        int PairPort() => SameDevice() ? deskPort : Protocol.DefaultPort;
        DirectSshLogin? ExistingLogin()
        {
            if (IsWsl()) return null;
            if (approved is not null && WindowsOption() && DirectSshTarget.SameHost(approved.Target.Host, host.Text)) return approved;
            if (!SameDevice()) return null;
            if (WindowsOption() && DirectSshLogin.FromPairing(previousPairing, device, deskPort, deviceId, windowsSshPort) is { } saved)
                return saved;
            if (relayGeneration != _relayConfigurationGeneration || row is null || row.ReplacedAtAddress) return null;
            int? sshPort = row.KnownPlatform == RemoteDevicePlatforms.Linux ? previous?.Target.Port ?? 22 :
                windowsSshPort ?? (previous?.UseReportedPort == true ? previous.Target.Port : null);
            return DirectSshLogin.FromProfile(profiles, relayPin, deviceId, device, sshPort, row.KnownPlatform);
        }
        bool CanUseRelay() => SameDevice() && WindowsOption() && windowsSshPort == 0 &&
            relayGeneration == _relayConfigurationGeneration && peer is { SupportsSsh: true, Platform: RemoteDevicePlatforms.Windows };
        bool UsesLogin() => useLogin.Checked && (WindowsOption() || ExistingLogin() is not null);
        string EndpointText() => string.IsNullOrWhiteSpace(port.Text)
            ? $"{host.Text.Trim()}（端口由 SSH 配置决定，默认 22）"
            : int.TryParse(port.Text, out int number) && number is > 0 and <= 65535
                ? NetworkUtils.FormatEndpoint(host.Text.Trim(), number) : $"{host.Text.Trim()}（端口无效）";
        void RefreshEndpoint()
        {
            var login = ExistingLogin();
            bool use = useLogin.Checked && (WindowsOption() || login != null);
            bool windows = TargetLabel() == "Windows 原生" || use && WindowsOption();
            bool relayOnly = use && CanUseRelay();
            terminal.Text = relayOnly ? "中继打开终端" : "打开终端";
            editor.Text = relayOnly ? "中继打开 VS Code" : "用 VS Code 打开";
            codex.Text = relayOnly ? "中继打开 Codex" : codexOnly ? "打开 Codex 会话" : "Codex 会话";
            useLogin.Visible = WindowsOption() || login != null;
            useLogin.Text = login == null ? "使用设备密钥连接 Windows（首次需被控端确认）" :
                login.TrustedHostAlias == null ? "使用本机已配对的 Windows 登录" : "使用已验证的中继 SSH 登录信息，网络走 IP 直连";
            autoPair.Visible = WindowsOption() && login != null;
            autoPair.Text = "重新配对 Windows…";
            windowsHelp.Text = "Windows 手动登录说明…";
            windowsHelp.Visible = !use && WindowsOption();
            port.ReadOnly = user.ReadOnly = use;
            port.PlaceholderText = use ? "配对时自动获取" : "留空使用 SSH 配置，通常为 22";
            user.PlaceholderText = windows ? "见目标电脑「被控端 → SSH 登录」" : IsWsl() ? "WSL 中的 Linux 用户名" : "留空使用 SSH 配置";
            pair.Visible = !use && !windows && (IsWsl() || row?.KnownPlatform is null or "" or RemoteDevicePlatforms.Unknown or RemoteDevicePlatforms.Linux);
            if (use)
            {
                user.PlaceholderText = "配对时自动获取，无需 Windows 密码";
                bool unavailable = SameDevice() && windowsSshPort == 0;
                endpoint.Text = unavailable ? "Windows SSH 仅监听本机，无法 IP 直连。" :
                    login == null ? $"Windows · {(port.Text.Length > 0 ? EndpointText() : host.Text.Trim())} · RemoteDesk 配对端口 {PairPort()}" :
                    $"{(windows ? "Windows 原生" : TargetLabel())} · {login.Target.Username} @ {NetworkUtils.FormatEndpoint(login.Target.Host, login.Target.Port!.Value)}";
                hint.Text = unavailable ? (relayOnly ? "下方按钮将通过公网中继连接同一台 Windows 电脑。" : "请通过公网中继连接 Windows，或取消勾选后填写已有的外部端口。") :
                    login == null ? "直接选择下方的打开方式。首次配对请在被控电脑核对配对码并允许，之后复用授权。" :
                    "终端、VS Code 和 Codex 共用这次授权。要指定其他账号或端口，请取消勾选。";
                bool valid = false;
                try { _ = DirectSshTarget.Create(host.Text, "", ""); valid = !unavailable || relayOnly; }
                catch (ArgumentException error) { hint.Text = error.Message; }
                if (checkingPort && SameDevice()) { valid = false; hint.Text = "正在向所选电脑查询 Windows SSH 端口…"; }
                terminal.Enabled = editor.Enabled = codex.Enabled = autoPair.Enabled = valid;
                return;
            }
            bool sameHost = DirectSshTarget.SameHost(host.Text, device);
            bool needsPort = sameHost && string.IsNullOrWhiteSpace(port.Text);
            string connection = needsPort && (IsWsl() || windowsSshPort == 0) ? $"{host.Text.Trim()}（请填写映射端口）" :
                needsPort && hasWsl && windowsSshPort is null ? $"{host.Text.Trim()}（Windows SSH 端口待确认）" : EndpointText();
            endpoint.Text = string.IsNullOrWhiteSpace(host.Text) ? "请填写 SSH 地址" : $"目标 {TargetLabel()} · {connection}";
            hint.Text = IsWsl()
                ? "使用 WSL 可达的地址，或 Windows 地址和已映射到 WSL 的 SSH 端口。具体发行版由该入口决定。"
                : !sameHost ? "使用手动填写的 SSH 入口，实际系统取决于它指向的服务。"
                : windowsSshPort switch
                {
                    0 => "Windows sshd 只监听本机。可通过中继进入 Windows，或填写已有的外部转发端口。",
                    > 0 when port.Text == reportedPort => "该端口由目标电脑上的 Windows sshd 监听。",
                    > 0 => $"目标电脑上报的 Windows sshd 端口为 {reportedPort}。当前填写的入口需自行确认。",
                    _ when row?.KnownPlatform == RemoteDevicePlatforms.Windows => "设备未上报 Windows sshd 端口。若 22 已转发到 WSL，请填写 Windows 的独立端口。",
                    _ => "使用该地址的 SSH 服务。系统账号和主机指纹由 SSH 客户端验证。"
                };
            try
            {
                ValidateDirectSshSystem(IsWsl(), DirectSshTarget.Create(host.Text, port.Text, user.Text), device, windowsSshPort, hasWsl);
                terminal.Enabled = editor.Enabled = codex.Enabled = pair.Enabled = true;
            }
            catch (ArgumentException error)
            {
                terminal.Enabled = editor.Enabled = codex.Enabled = pair.Enabled = false;
                if (!string.IsNullOrWhiteSpace(host.Text)) hint.Text = error.Message;
            }
        }
        var manual = (Port: "", User: "");
        bool switching = false;
        void ApplyMode()
        {
            if (UsesLogin())
            {
                var login = ExistingLogin();
                (port.Text, user.Text) = (login?.Target.Port?.ToString() ?? (SameDevice() ? reportedPort : ""), login?.Target.Username ?? "");
            }
            else (port.Text, user.Text) = manual;
            RefreshEndpoint();
        }
        useLogin.CheckedChanged += (_, _) =>
        {
            if (switching) return;
            if (useLogin.Checked) manual = (port.Text, user.Text);
            ApplyMode();
        };
        host.TextChanged += (_, _) =>
        {
            if (switching) return;
            if (useLogin.Checked && !WindowsOption() && ExistingLogin() == null) useLogin.Checked = false;
            else if (useLogin.Checked) ApplyMode();
            else RefreshEndpoint();
        };
        port.TextChanged += (_, _) => RefreshEndpoint();
        user.TextChanged += (_, _) => RefreshEndpoint();
        system.SelectedIndexChanged += (_, _) =>
        {
            bool wsl = IsWsl();
            if (displayed != null) drafts[displayed] = useLogin.Checked
                ? (host.Text, manual.Port, manual.User) : (host.Text, port.Text, user.Text);
            var draft = drafts.GetValueOrDefault(TargetLabel(), (Host: string.IsNullOrWhiteSpace(device) ? host.Text : device, Port: wsl ? "" : reportedPort, User: ""));
            switching = true;
            host.Text = draft.Host;
            manual = (draft.Port, draft.User);
            var login = ExistingLogin();
            useLogin.Checked = login != null && (draft.User.Length == 0 || draft.User == login.Target.Username) &&
                (draft.Port.Length == 0 || draft.Port == login.Target.Port?.ToString()) ||
                WindowsOption() && (TargetLabel() == "Windows 原生" || deviceKey.Length > 0 || previous?.PairingId != null) &&
                (draft.User.Length == 0 && (draft.Port == "" || draft.Port == reportedPort) || previous?.PairingId != null);
            displayed = TargetLabel();
            switching = false;
            ApplyMode();
        };
        system.SelectedIndex = system.Items.Count > 1 && history.FirstOrDefault()?.Wsl == true ? 1 : 0;
        // Relay directory entries contain the desktop port, not the Windows sshd
        // listener. Ask only the selected LAN address, without opening a desktop.
        if (!_layoutPreview && windowsSshPort is null && deviceId != null &&
            row?.KnownPlatform == RemoteDevicePlatforms.Windows && System.Net.IPAddress.TryParse(device, out _))
        {
            dialog.Shown += async (_, _) =>
            {
                checkingPort = true;
                RefreshEndpoint();
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                try
                {
                    var found = await NetworkDiscoveryService.DiscoverAsync(TimeSpan.FromMilliseconds(850), timeout.Token,
                        directTargets: [new DiscoveryProbeTarget(device, deskPort)], includeBroadcast: false);
                    if (dialog.IsDisposed || !dialog.Visible || _isClosing) return;
                    windowsSshPort = DirectSshLogin.ReportedPort(found, device, deskPort, deviceId);
                    reportedPort = windowsSshPort is > 0 ? windowsSshPort.ToString()! : "";
                }
                catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Net.Sockets.SocketException) { }
                finally
                {
                    checkingPort = false;
                    if (!dialog.IsDisposed && dialog.Visible && !_isClosing)
                    {
                        if (useLogin.Checked && SameDevice()) ApplyMode();
                        else RefreshEndpoint();
                    }
                }
            };
        }
        if (peer is { SupportsSsh: true } online)
        {
            string id = online.DeviceId;
            long generation = _relayConfigurationGeneration;
            var link = new LinkLabel { Name = "sshRelayDestination", AutoSize = true, Dock = DockStyle.Top, UseMnemonic = false };
            var systems = new ContextMenuStrip();
            dialog.Disposed += (_, _) => systems.Dispose();
            void SelectRelayTarget(string systemId)
            {
                if (generation != _relayConfigurationGeneration || !SelectRelaySshTarget(id, systemId))
                { hint.Text = "中继上的目标已变化，请刷新设备后再选择。"; return; }
                dialog.DialogResult = codexOnly ? DialogResult.Yes : DialogResult.Cancel;
            }
            void UpdateLink()
            {
                link.Visible = !IsWsl() || online.WslDestinations.Count > 0;
                link.Text = IsWsl() && online.WslDestinations.Count == 1
                    ? $"转到公网中继 · {online.WslDestinations[0].Label}"
                    : IsWsl() ? "选择公网中继上的 WSL 发行版…" : $"转到公网中继 · {native}";
            }
            foreach (var destination in online.WslDestinations.Where(s => s.Available))
                systems.Items.Add(destination.Label, null, (_, _) => SelectRelayTarget(destination.Id));
            link.LinkClicked += (_, _) =>
            {
                if (!IsWsl()) SelectRelayTarget(id);
                else if (online.WslDestinations.Count == 1) SelectRelayTarget(online.WslDestinations[0].Id);
                else systems.Show(link, new Point(0, link.Height));
            };
            system.SelectedIndexChanged += (_, _) => UpdateLink();
            UpdateLink();
            panel.Controls.Add(link);
        }
        var actions = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Bottom, WrapContents = true, Padding = new Padding(8, 8, 8, 20) };
        var cancel = new Button { Text = "取消", AutoSize = true, DialogResult = DialogResult.Cancel };
        void Remember(DirectSshPreference entry)
        {
            _settings.Viewer.DirectSshTargets = _settings.Viewer.DirectSshTargets.Prepend(entry)
                .DistinctBy(p => p.Key).Take(50).ToList();
            if (device.Length == 0) _viewerHostBox.Text = entry.Target.Host;
            TrySaveSettings();
            UpdateDirectSshButton();
        }
        DirectSshLogin? PairDirect()
        {
            if (!WindowsOption()) return null;
            var entry = DirectSshTarget.Create(host.Text, "", "");
            bool same = SameDevice();
            if (same && windowsSshPort == 0)
                throw new IOException("Windows SSH 仅监听本机，请通过公网中继进入 Windows。");
            var target = new WindowsSshPairing.Target(entry.Host, PairPort(), same ? row?.DeviceId ?? deviceId : null);
            Guid id = same && previousPairing is { PairingId: Guid old } && old != Guid.Empty &&
                previousPairing.PairingDeskPort == deskPort && DirectSshTarget.SameHost(previousPairing.Target.Host, entry.Host)
                ? old : Guid.NewGuid();
            var paired = PairWindowsLogin(dialog, target, same ? deviceKey : "", null, id);
            if (paired == null || _isClosing) return null;
            if (paired.Port is not int sshPort)
            {
                if (same)
                {
                    windowsSshPort = 0;
                    RefreshEndpoint();
                }
                throw new IOException("已配对，但 Windows SSH 仅监听本机。请通过公网中继进入 Windows。");
            }
            var login = new DirectSshLogin(id, DirectSshTarget.Create(entry.Host, sshPort.ToString(), paired.Username), paired.IdentityFile, null);
            approved = login;
            Remember(login.Preference(target.DeskPort, target.DeviceId, same ? windowsSshPort : null));
            useLogin.Checked = true;
            ApplyMode();
            return login;
        }
        async Task Launch(bool useEditor, bool openCodex = false)
        {
            try
            {
                if (useLogin.Checked)
                {
                    if (CanUseRelay())
                    {
                        if (_sshOpening is not null || _relayOperationInProgress || !SelectRelaySshTarget(peer!.DeviceId, peer.DeviceId))
                            throw new IOException("中继目标已变化或正在连接，请刷新后重试。");
                        if (deviceKey.Length > 0 && _relayViewerPasswordBox.Text.Length == 0 &&
                            peer.DirectPort == deskPort && peer.DirectAddresses.Any(a => DirectSshTarget.SameHost(a, device)) &&
                            _relayKeySelection == RelayDeviceKeys.Scope(CreateRelayOptions(peer.DeviceId)) + ":" + peer.DeviceId)
                            _relayViewerPasswordBox.Text = deviceKey;
                        dialog.DialogResult = openCodex ? DialogResult.Yes : useEditor ? DialogResult.Retry : DialogResult.Continue;
                        return;
                    }
                    if (!UsesLogin()) throw new IOException("登录信息已变化，请重新选择设备。");
                    var login = ExistingLogin() ?? PairDirect();
                    if (login == null || _isClosing) return;
                    if (login.TrustedHostAlias is { } alias)
                    {
                        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                        panel.Enabled = terminal.Enabled = editor.Enabled = codex.Enabled = false;
                        try
                        {
                            bool known = await SshHostKeyReview.HasTrustedHostAsync(SshCommandProfiles.KnownHostsPath, alias, timeout.Token);
                            if (dialog.IsDisposed || !dialog.Visible || _isClosing) return;
                            if (relayGeneration != _relayConfigurationGeneration || login != ExistingLogin())
                                throw new IOException("登录信息已变化，请重新选择设备。");
                            if (!known)
                                throw new IOException(WindowsOption()
                                    ? "未找到这台电脑已确认的 SSH 主机指纹。请点「重新配对 Windows」，或先在中继核对主机指纹。"
                                    : "未找到已确认的 SSH 主机指纹。请先在中继核对，或取消勾选后使用自己的 SSH 配置。");
                        }
                        finally
                        {
                            if (!dialog.IsDisposed && dialog.Visible)
                            {
                                panel.Enabled = true;
                                RefreshEndpoint();
                            }
                        }
                    }
                    string platform = WindowsOption() ? RemoteDevicePlatforms.Windows : RemoteDevicePlatforms.Linux;
                    DesktopUserLaunch.OpenPairedDirectSsh(login, useEditor, openCodex, platform);
                    if (login.TrustedHostAlias != null) Remember(login.Preference(deskPort, deviceId, windowsSshPort));
                    SetViewerStatus($"已请求{(openCodex ? " Codex 会话" : useEditor ? " VS Code " : "终端")}直连 {platform} · {EndpointText()}。", SuccessTextColor);
                    dialog.DialogResult = DialogResult.OK;
                    return;
                }
                var target = DirectSshTarget.Create(host.Text, port.Text, user.Text);
                bool wsl = IsWsl();
                ValidateDirectSshSystem(wsl, target, device, windowsSshPort, hasWsl);
                if (openCodex) DesktopUserLaunch.OpenDirectCodex(target, TargetLabel() switch {
                    "WSL" or "Linux" => RemoteDevicePlatforms.Linux, "Windows 原生" => RemoteDevicePlatforms.Windows, _ => row?.KnownPlatform });
                else DesktopUserLaunch.OpenDirectSsh(target, useEditor);
                var entry = new DirectSshPreference(device.Length == 0 ? target.Host : device, wsl, target)
                { DeviceId = row?.DirectoryDeviceId, UseReportedPort = !wsl && target.Port is > 0 && target.Port == windowsSshPort && DirectSshTarget.SameHost(target.Host, device) };
                Remember(entry);
                SetViewerStatus($"已请求{(openCodex ? " Codex 会话" : useEditor ? " VS Code " : "终端")}直连 {TargetLabel()} · {EndpointText()}。", SuccessTextColor);
                dialog.DialogResult = DialogResult.OK;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                if (!dialog.IsDisposed) hint.Text = ex is OperationCanceledException ? "读取 SSH 主机指纹超时，请重试。" : ex.Message;
            }
        }
        terminal.Click += async (_, _) => await Launch(false);
        editor.Click += async (_, _) => await Launch(true);
        codex.Click += async (_, _) => await Launch(false, openCodex: true);
        autoPair.Click += async (_, _) =>
        {
            try
            {
                if (PairDirect() != null && codexOnly) await Launch(false, openCodex: true);
            }
            catch (Exception e) { hint.Text = e.Message; }
        };
        pair.LinkClicked += (_, _) =>
        {
            if (TargetLabel() == "Windows 原生") return;
            try
            {
                var target = DirectSshTarget.Create(host.Text, port.Text, user.Text);
                ValidateDirectSshSystem(IsWsl(), target, device, windowsSshPort, hasWsl);
                DesktopUserLaunch.PairDirectSshKey(target);
                hint.Text = "请在打开的终端查看公钥登录检查结果。";
            }
            catch (Exception ex) when (ex is IOException or ArgumentException or InvalidOperationException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
            { hint.Text = ex.Message; }
        };
        // Keep all buttons parented so that the dialog also disposes the hidden actions.
        terminal.Visible = editor.Visible = !codexOnly;
        actions.Controls.AddRange([terminal, editor, codex, cancel]); ConfigureWrappingDialogActions(actions);
        dialog.Controls.Add(panel); dialog.Controls.Add(actions); dialog.AcceptButton = codexOnly ? codex : terminal; dialog.CancelButton = cancel;
        ResponsiveWindowLayout.ConfigureDialog(dialog, new Size(560, 545), new Size(340, 310));
        return dialog;
    }

    private ListViewItem? RelayRow(string deviceId) => _relayDevicesList.Items.Cast<ListViewItem>()
        .FirstOrDefault(item => item.Tag is RelayOnlineDevice device && RemoteDeviceIdentity.Same(device.DeviceId, deviceId));

    private bool SelectRelaySshTarget(string deviceId, string systemId)
    {
        var item = RelayRow(deviceId);
        if (item?.Tag is not RelayOnlineDevice { SupportsSsh: true } device ||
            (systemId != device.DeviceId && !device.WslDestinations.Any(s => s.Id == systemId && s.Available))) return false;
        _tabs.SelectedTab = _relayPage;
        _relayDevicesList.SelectedItems.Clear();
        item.Selected = item.Focused = true;
        item.EnsureVisible();
        SelectedSshSystem(device);
        _sshSystem.SelectedItem = _sshSystem.Items.Cast<SshDestination>().Single(s => s.Id == systemId);
        UpdateRelayActionState();
        _sshTerminalButton.Focus();
        return true;
    }

    internal static void ValidateDirectSshSystem(bool wsl, DirectSshTarget target, string address, int? windowsPort, bool hasWsl = false)
    {
        if (!DirectSshTarget.SameHost(target.Host, address)) return;
        if (wsl && target.Port is null)
            throw new ArgumentException("使用 Windows 地址连接 WSL 时，请填写映射到 WSL 的 SSH 端口。");
        if (wsl && windowsPort is > 0 && target.Port == windowsPort)
            throw new ArgumentException("此端口由 Windows sshd 监听。请选择 Windows 原生，或填写 WSL 的映射端口。");
        if (!wsl && windowsPort == 0 && target.Port is null)
            throw new ArgumentException("Windows sshd 只监听本机。请选择中继中的 Windows 原生，或填写已配置的外部转发端口。");
        if (!wsl && hasWsl && windowsPort is null && target.Port is null)
            throw new ArgumentException("此电脑同时提供 Windows 和 WSL，尚未上报 Windows 直连端口。请填写已知的 Windows SSH 端口，或选择中继中的 Windows 原生。");
    }
}
