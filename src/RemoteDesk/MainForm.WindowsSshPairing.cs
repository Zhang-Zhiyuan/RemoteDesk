using System.Net;

namespace RemoteDesk;

public sealed partial class MainForm
{
    private long _sshAccessEpoch;
    private int _reviewingSsh;
    private long _lastSshReview;
    private bool CanApproveSsh(long epoch) => !_isClosing && !IsDisposed && _hostServer.IsRunning &&
        !_hostServer.HasActiveRemoteControl && epoch == Interlocked.Read(ref _sshAccessEpoch) &&
        Volatile.Read(ref _sshHostOptions).IsAvailable && WindowsPrivacyScreen.IsDefaultInputDesktop();

    private async Task<WindowsSshPairing.Commit?> ReviewWindowsPairingAsync(WindowsSshPairing.Request request,
        CancellationToken token)
    {
        static WindowsSshPairing.Commit Reject(string reason) => _ => Task.FromResult(new WindowsSshPairing.Reply(reason));
        long epoch = Interlocked.Read(ref _sshAccessEpoch);
        var options = Volatile.Read(ref _sshHostOptions);
        if (!options.IsAvailable) return Reject("disabled");
        if (!CanApproveSsh(epoch) || Interlocked.CompareExchange(ref _reviewingSsh, 1, 0) != 0) return Reject("busy");
        try
        {
            if (_lastSshReview > 0 && Environment.TickCount64 - _lastSshReview < 5000) return Reject("busy");
            var listeners = WindowsSshListeners.TryRead();
            if (listeners == null) return Reject("disabled");
            var login = await WindowsSshLogin.InspectAsync().ConfigureAwait(false);
            var decision = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _lastSshReview = Environment.TickCount64;
            OnUi(() =>
            {
                try
                {
                    if (token.IsCancellationRequested || !CanApproveSsh(epoch)) return;
                    using var prompt = CreateWindowsSshApprovalDialog(Font, request, login.Shared);
                    using var timer = new System.Windows.Forms.Timer { Interval = 200 };
                    timer.Tick += (_, _) =>
                    {
                        if (token.IsCancellationRequested || !CanApproveSsh(epoch)) prompt.Close();
                    };
                    timer.Start();
                    bool approved = prompt.ShowDialog() == DialogResult.Yes;
                    decision.TrySetResult(approved && CanApproveSsh(epoch) && !token.IsCancellationRequested);
                }
                finally { decision.TrySetResult(false); }
            });
            if (!await decision.Task.WaitAsync(token).ConfigureAwait(false)) return null;

            // A cancelled or expired request cannot complete the second round trip.
            // Check the account, host preferences and local desktop again on commit.
            return async confirmation =>
            {
                try
                {
                    if (await WindowsSshLogin.InspectAsync().ConfigureAwait(false) != login ||
                        !ReferenceEquals(Volatile.Read(ref _sshHostOptions), options) || !CanApproveSsh(epoch))
                        return new("declined");
                    confirmation.ThrowIfCancellationRequested();
                    if (!login.List().Any(k => k.Text == request.Key.Text)) login.Change(request.Key, remove: false);
                    AppendHostLog($"已在本机确认 {request.Computer} 的 Windows SSH 配对。可在「被控端 → SSH 登录」撤销。");
                    int? port = listeners.Where(e => !IPAddress.IsLoopback(e.Address)).Select(e => (int?)e.Port)
                        .OrderByDescending(p => p == options.Port).FirstOrDefault();
                    return new("paired", WindowsSshLogin.Username, port);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    AppendHostLog("Windows SSH 配对未完成。" + ex.Message);
                    return new("failed");
                }
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            AppendHostLog("无法检查 Windows SSH。" + ex.Message);
            return Reject("disabled");
        }
        finally { Volatile.Write(ref _reviewingSsh, 0); }
    }

    internal static Form CreateWindowsSshApprovalDialog(Font font, WindowsSshPairing.Request request, bool shared)
    {
        var dialog = CreateSshHelp("确认新的 Windows SSH 登录", font, 450, out var panel);
        dialog.ShowInTaskbar = true;
        dialog.StartPosition = FormStartPosition.CenterScreen;
        panel.Controls.Add(SshNote("有电脑请求登录这台设备的 Windows 账号 " + WindowsSshLogin.Username, true));
        panel.Controls.Add(SshNote("对方报告的名称为 " + request.Computer + "。名称不能证明对方身份。若非你主动发起，请关闭窗口。"));
        var code = SshNote("配对码    " + request.Code, true);
        code.Name = "sshApprovalCode";
        panel.Controls.Add(code);
        var scope = SshNote(shared
            ? "管理员共用 SSH 授权。允许后，这台控制电脑可能以本机其他管理员身份登录并执行命令。"
            : "允许后，这台控制电脑可以用此 Windows 账号登录 SSH、运行命令并访问该账号的文件。");
        scope.ForeColor = Color.Firebrick;
        panel.Controls.Add(scope);
        panel.Controls.Add(SshNote("授权会保留，修改设备密钥不会撤销 SSH 登录。可在「被控端 → SSH 登录」撤销。"));
        panel.Controls.Add(SshNote("公钥指纹  " + request.Key.Fingerprint));
        var check = new CheckBox { Text = "我正在配对，并已确认两台电脑显示的配对码一致", AutoSize = true, Dock = DockStyle.Top };
        ResponsiveWindowLayout.ConfigureWrappedCheckBox(check);
        var allow = new Button { Text = "允许此电脑使用 SSH", Enabled = false, AutoSize = true, DialogResult = DialogResult.Yes };
        check.CheckedChanged += (_, _) => allow.Enabled = check.Checked;
        panel.Controls.Add(check);
        panel.Controls.Add(allow);
        var decline = (Button)dialog.CancelButton!;
        decline.Text = "拒绝";
        dialog.Shown += (_, _) => decline.Focus();
        return dialog;
    }

    private sealed record PairResult(string DeviceKey, string Username, int? Port, string? IdentityFile)
    {
        public override string ToString() => "Windows SSH pairing (credentials omitted)";
    }

    private static PairResult? PairWindowsLogin(Form owner, WindowsSshPairing.Target target, string deviceKey, string? identity,
        Guid? directPairingId = null)
    {
        using var dialog = CreateSshHelp("用设备密钥配对 Windows", owner.Font, 410, out var panel);
        string name = target.Relay == null ? NetworkUtils.FormatEndpoint(target.Host, target.DeskPort) : target.Host + "（中继）";
        panel.Controls.Add(SshNote("目标电脑    " + name, true));
        panel.Controls.Add(SshNote("只需目标电脑的 RemoteDesk 设备密钥。首次配对请在被控电脑确认，随后自动填入账号。"));
        var key = new TextBox { AccessibleName = "RemoteDesk 设备密钥", UseSystemPasswordChar = true,
            PlaceholderText = "RemoteDesk 设备密钥", Text = deviceKey, Dock = DockStyle.Top };
        panel.Controls.Add(key);
        bool managed = (target.Relay != null || directPairingId.HasValue) && string.IsNullOrWhiteSpace(identity);
        panel.Controls.Add(SshNote(managed
            ? "RemoteDesk 会为这台设备创建或复用专用登录密钥，保存在本机当前账号下。被控电脑允许后，终端、VS Code 和 Codex 都能使用。"
            : "使用本机的 SSH 密钥。若无默认密钥，点击后会在本机创建无口令的 Ed25519 密钥对。配对成功后 SSH 授权会保留。"));
        var send = new Button { Text = "发起配对", AutoSize = true };
        panel.Controls.Add(send);
        var status = SshNote("", true);
        panel.Controls.Add(status);
        using var cancelled = new CancellationTokenSource();
        dialog.FormClosing += (_, _) => cancelled.Cancel();
        PairResult? result = null;
        send.Click += async (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(key.Text)) { status.Text = "请填写目标电脑的设备密钥。"; key.Focus(); return; }
            key.Enabled = send.Enabled = false;
            var token = cancelled.Token;
            try
            {
                status.ForeColor = Color.FromArgb(24, 81, 170);
                status.Text = "正在检查本机登录信息…";
                WindowsSshPublicKey localKey;
                string? selectedIdentity = identity;
                if (managed)
                {
                    var folder = target.Relay is { } route
                        ? WindowsSshClientIdentity.PairingDirectory(route.TlsCertificateSha256, route.DeviceId)
                        : WindowsSshClientIdentity.DirectDirectory(directPairingId!.Value);
                    (localKey, selectedIdentity) = await WindowsSshClientIdentity.PreparePairingAsync(folder, token);
                }
                else localKey = await WindowsSshClientIdentity.PrepareAsync(identity, token);
                token.ThrowIfCancellationRequested();
                status.Text = "正在验证设备密钥…";
                var reply = await WindowsSshPairing.RequestAsync(target, key.Text, localKey, code =>
                {
                    if (!token.IsCancellationRequested) status.Text = "配对码    " + code + "\n请在目标电脑核对并允许。请求约一分钟后失效。";
                }, token);
                token.ThrowIfCancellationRequested();
                result = new(key.Text, reply.Username!, reply.Port, selectedIdentity);
                dialog.DialogResult = DialogResult.OK;
            }
            catch (Exception ex)
            {
                if (token.IsCancellationRequested || dialog.IsDisposed) return;
                status.ForeColor = Color.Firebrick;
                status.Text = ex switch
                {
                    OperationCanceledException => "配对超时。请确认目标电脑已解锁并在本机同意配对。",
                    EndOfStreamException => "目标未响应配对请求。请确认被控端也已更新，或使用手动登录。",
                    _ => ex.Message
                };
                key.Enabled = send.Enabled = true;
            }
        };
        dialog.AcceptButton = send;
        return dialog.ShowDialog(owner) == DialogResult.OK ? result : null;
    }
}
