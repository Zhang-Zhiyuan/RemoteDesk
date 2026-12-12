using System.Net;

namespace RemoteDesk;

public sealed partial class MainForm
{
    // TableLayoutPanel can report its old height after labels rewrap at a
    // new DPI. Include the actual last row, even if it is initially disabled.
    private static void KeepSshFieldsReachable(TableLayoutPanel panel)
    {
        bool pending = false;
        void Schedule()
        {
            if (pending || !panel.IsHandleCreated || panel.IsDisposed || !panel.Visible) return;
            pending = true;
            panel.BeginInvoke((Action)(() =>
            {
                pending = false;
                if (panel.IsDisposed || !panel.Visible) return;
                int bottom = panel.Controls.Cast<Control>().Where(c => c.Visible)
                    .Select(c => c.Bottom + c.Margin.Bottom - panel.AutoScrollPosition.Y)
                    .DefaultIfEmpty(0).Max();
                var extent = new Size(0, bottom + panel.Padding.Bottom);
                if (panel.AutoScrollMinSize != extent) panel.AutoScrollMinSize = extent;
            }));
        }
        panel.Layout += (_, _) => Schedule();
        panel.VisibleChanged += (_, _) => Schedule();
    }

    private Button CreateWindowsSshLoginButton()
    {
        var button = CreateSecondaryButton("SSH 登录…");
        SetToolTip(button, "查看这台电脑的 Windows 用户名和 SSH 端口，授权或撤销控制端公钥。");
        button.Click += (_, _) =>
        {
            using var dialog = CreateWindowsSshLoginDialog(Font);
            dialog.ShowDialog(this);
        };
        return button;
    }

    private static Form CreateSshHelp(string title, Font font, int height, out TableLayoutPanel body)
    {
        var dialog = new Form { Text = title, Font = font, AutoScaleMode = AutoScaleMode.Dpi,
            StartPosition = FormStartPosition.CenterParent, MinimizeBox = false, MaximizeBox = false };
        var panel = new TableLayoutPanel { Dock = DockStyle.Fill, AutoScroll = true, Padding = new Padding(16),
            AutoSize = false, ColumnCount = 1, RowCount = 0, GrowStyle = TableLayoutPanelGrowStyle.AddRows };
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        KeepSshFieldsReachable(panel);
        panel.ClientSizeChanged += (_, _) =>
        {
            foreach (Label label in panel.Controls.OfType<Label>())
                label.MaximumSize = new Size(Math.Max(1, panel.ClientSize.Width - panel.Padding.Horizontal -
                    label.Margin.Horizontal - SystemInformation.VerticalScrollBarWidth), 0);
        };
        var close = new Button { Text = "关闭", AutoSize = true, DialogResult = DialogResult.Cancel };
        var actions = new FlowLayoutPanel { Dock = DockStyle.Bottom, Padding = new Padding(12, 6, 12, 10), AutoSize = true };
        actions.Controls.Add(close);
        ConfigureWrappingDialogActions(actions);
        dialog.Controls.Add(panel);
        dialog.Controls.Add(actions);
        dialog.CancelButton = close;
        ResponsiveWindowLayout.ConfigureDialog(dialog, new Size(610, height), new Size(360, 250));
        body = panel;
        return dialog;
    }

    private static Label SshNote(string text, bool emphasis = false) => new()
    {
        Text = text, AutoSize = true, Dock = DockStyle.Top, UseMnemonic = false,
        ForeColor = emphasis ? Color.FromArgb(24, 81, 170) : SystemColors.ControlText,
        Margin = new Padding(3, emphasis ? 10 : 4, 3, 5)
    };

    internal static Form CreateWindowsSshLoginDialog(Font font)
    {
        var dialog = CreateSshHelp("本机 Windows SSH 登录", font, 590, out var panel);
        panel.Controls.Add(SshNote("连接这台电脑的终端、VS Code 和 Codex 时填写以下用户名", true));
        var account = new TextBox { Name = "windowsSshAccount", ReadOnly = true, Dock = DockStyle.Top,
            AccessibleName = "本机 Windows 用户名", Text = WindowsSshLogin.Username };
        panel.Controls.Add(account);
        var status = SshNote("正在检查 Windows SSH 端口…");
        panel.Controls.Add(status);
        panel.Controls.Add(SshNote("没有 Windows 登录密码？使用控制端公钥登录", true));
        panel.Controls.Add(SshNote("在控制电脑的 SSH 或 Codex 登录框中复制公钥，在这里粘贴并核对指纹。请勿粘贴私钥、密码或 PIN。WSL 使用独立的 Linux 账号。"));
        var key = new TextBox { Dock = DockStyle.Top, PlaceholderText = "粘贴控制端的 .pub 公钥", MaxLength = 16384,
            AccessibleName = "控制端公钥", Name = "windowsSshPublicKey" };
        var add = new Button { Text = "核对并授权…", AutoSize = true, Enabled = false };
        var scope = SshNote("正在核对公钥授权范围…");
        var list = new ListBox { Name = "windowsSshManagedKeys", Dock = DockStyle.Top, Height = 78,
            HorizontalScrollbar = true, AccessibleName = "RemoteDesk 已授权的公钥指纹", DisplayMember = "Fingerprint" };
        var remove = new Button { Text = "撤销所选公钥…", AutoSize = true, Enabled = false };
        panel.Controls.Add(scope);
        panel.Controls.Add(key);
        panel.Controls.Add(add);
        panel.Controls.Add(SshNote("RemoteDesk 在本机添加的公钥", true));
        panel.Controls.Add(list);
        panel.Controls.Add(remove);
        var result = SshNote("");
        panel.Controls.Add(result);
        WindowsSshLogin? store = null;
        bool busy = false;
        void RefreshActions()
        {
            add.Enabled = !busy && store != null && !string.IsNullOrWhiteSpace(key.Text);
            remove.Enabled = !busy && store != null && list.SelectedIndex >= 0;
        }
        void ShowKeys()
        {
            list.Items.Clear();
            if (store is null) return;
            foreach (var entry in store.List()) list.Items.Add(entry);
            RefreshActions();
        }
        async Task ChangeAsync(bool revoke)
        {
            if (store is null || busy) return;
            busy = true;
            RefreshActions();
            try
            {
                var entry = revoke ? (WindowsSshPublicKey)list.SelectedItem! : WindowsSshPublicKey.Parse(key.Text);
                string action = revoke ? "撤销" : "授权";
                string detail = revoke ? "撤销后不会关闭正在使用的 SSH 会话。" :
                    "请与控制电脑显示的 SHA256 指纹逐字核对。授权后，私钥持有人可登录并执行命令。";
                if (MessageBox.Show(dialog, $"{detail}\n\n{entry.Fingerprint}\n\n{scope.Text}\n\n确认{action}这把公钥吗？",
                    "确认" + action, MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
                var current = await WindowsSshLogin.InspectAsync();
                if (dialog.IsDisposed) return;
                if (current != store) throw new IOException("SSH 授权范围已变化，请关闭后重新打开。");
                current.Change(entry, revoke);
                if (!revoke) key.Clear();
                ShowKeys();
                result.Text = revoke ? "已撤销。其他公钥保持不变。" : "已授权。请在控制端使用上方的 Windows 用户名连接。";
            }
            catch (Exception e) { if (!dialog.IsDisposed) MessageBox.Show(dialog, e.Message, "未完成 SSH 公钥操作", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
            finally { busy = false; if (!dialog.IsDisposed) RefreshActions(); }
        }
        list.SelectedIndexChanged += (_, _) => RefreshActions();
        key.TextChanged += (_, _) => RefreshActions();
        add.Click += async (_, _) => await ChangeAsync(false);
        remove.Click += async (_, _) => await ChangeAsync(true);
        dialog.Shown += async (_, _) =>
        {
            try
            {
                var endpoints = await Task.Run(WindowsSshListeners.TryRead);
                if (dialog.IsDisposed) return;
                status.Text = endpoints is { Length: > 0 }
                    ? "Windows SSH 端口 " + string.Join("、", endpoints.Select(e => e.Port).Distinct()) +
                        (endpoints.All(e => IPAddress.IsLoopback(e.Address)) ? "（仅本机监听，请走中继）" : "。中继连接会自动选择端口。")
                    : "未检测到监听端口。请到「公网中继 → 中继设置 → 本机 SSH」检查服务。";
                var detected = await WindowsSshLogin.InspectAsync();
                if (dialog.IsDisposed) return;
                store = detected;
                scope.Text = store.Shared ? "注意，Windows 管理员共用此授权文件。私钥持有人可能以其他管理员账号登录此电脑。"
                    : "授权范围为本机账号 " + WindowsSshLogin.Username + "。";
                if (store.Shared) scope.ForeColor = Color.Firebrick;
                ShowKeys();
                result.Text = list.Items.Count == 0 ? "暂无 RemoteDesk 授权记录。手动配置的公钥不会列在这里。" : "";
            }
            catch (Exception e)
            {
                if (dialog.IsDisposed) return;
                store = null;
                scope.ForeColor = Color.Firebrick;
                scope.Text = e.Message;
                RefreshActions();
            }
        };
        return dialog;
    }

    private static LinkLabel WindowsSshHelpLink(Form owner, Func<string>? privatePath = null)
    {
        var help = new LinkLabel { Name = "windowsSshHelp", Text = "没有 Windows 登录密码？复制本机公钥…",
            Dock = DockStyle.Top, AutoSize = true, Margin = new Padding(3, 5, 3, 8) };
        help.LinkClicked += (_, _) =>
        {
            using var dialog = CreateWindowsSshClientDialog(owner.Font, privatePath?.Invoke());
            dialog.ShowDialog(owner);
        };
        return help;
    }

    internal static Form CreateWindowsSshClientDialog(Font font, string? privatePath = null)
    {
        var dialog = CreateSshHelp("用公钥登录远端 Windows", font, 465, out var panel);
        panel.Controls.Add(SshNote("1   在这台控制电脑上复制 SSH 公钥", true));
        panel.Controls.Add(SshNote("只复制 .pub 文件里的公钥。私钥留在本机，连接时使用对应私钥。"));
        string folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh");
        var path = new TextBox { ReadOnly = true, Dock = DockStyle.Top, AccessibleName = "本机公钥路径" };
        var feedback = SshNote("");
        var copy = new Button { AutoSize = true, Text = "复制公钥" };
        var choose = new Button { AutoSize = true, Text = "选择 .pub…" };
        var generate = new Button { AutoSize = true, Text = "创建密钥对…" };
        var actions = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Top, WrapContents = true };
        actions.Controls.AddRange([copy, choose, generate]);
        panel.Controls.Add(path);
        panel.Controls.Add(actions);
        panel.Controls.Add(feedback);
        void FindKey()
        {
            string? identity = !string.IsNullOrWhiteSpace(privatePath) ? privatePath.Trim() :
                new[] { "id_ed25519", "id_ecdsa", "id_rsa" }.Select(n => Path.Combine(folder, n))
                    .FirstOrDefault(p => File.Exists(p) && File.Exists(p + ".pub"));
            path.Text = identity == null ? "" : identity.EndsWith(".pub", StringComparison.OrdinalIgnoreCase) ? identity : identity + ".pub";
            feedback.Text = path.Text.Length == 0 ? "未找到默认密钥对。已有密钥请选择公钥，否则可创建新密钥对。" : "";
        }
        FindKey();
        choose.Click += (_, _) =>
        {
            using var picker = new OpenFileDialog { Title = "选择 SSH 公钥", Filter = "OpenSSH 公钥 (*.pub)|*.pub", CheckFileExists = true };
            if (picker.ShowDialog(dialog) != DialogResult.OK) return;
            path.Text = picker.FileName;
            feedback.Text = "连接时请确保 SSH 使用这把公钥对应的私钥。";
        };
        generate.Click += (_, _) =>
        {
            if (MessageBox.Show(dialog, "将打开系统 ssh-keygen 创建 Ed25519 密钥对。已有密钥时请选择其他文件名，切勿覆盖原密钥。完成后回来复制公钥。",
                "创建 SSH 密钥对", MessageBoxButtons.OKCancel, MessageBoxIcon.Information, MessageBoxDefaultButton.Button2) != DialogResult.OK) return;
            try { DesktopUserLaunch.CreateSshKey(); feedback.Text = "完成后点击「复制公钥」。自定义文件名请使用「选择 .pub」。"; }
            catch (Exception e) { feedback.Text = e.Message; }
        };
        copy.Click += (_, _) =>
        {
            try
            {
                if (path.Text.Length == 0) FindKey();
                if (path.Text.Length == 0) return;
                var key = WindowsSshPublicKey.ReadPublicFile(path.Text);
                Clipboard.SetText(key.Text);
                feedback.Text = "已复制。请核对指纹\n" + key.Fingerprint;
            }
            catch (Exception e) { feedback.Text = "未复制，请确认选择了本机 .pub 文件。" + e.Message; }
        };
        panel.Controls.Add(SshNote("2   在被控电脑上确认授权", true));
        panel.Controls.Add(SshNote("打开 RemoteDesk → 被控端 → SSH 登录，粘贴公钥。核对指纹与授权范围后确认。"));
        panel.Controls.Add(SshNote("3   回到控制电脑连接", true));
        panel.Controls.Add(SshNote("填写被控端显示的 Windows 用户名。Windows Hello PIN 和设备密钥都不能代替系统密码。Codex 也通过这个账号运行。"));
        return dialog;
    }
}
