using System.Runtime.ExceptionServices;
using System.Reflection;
using Xunit;

namespace RemoteDesk.Tests;

[Collection("Relay key preview controls")]
public sealed class SshAliasUiTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CancellingSshDoesNotCancelRelayOrChangeViewerPauseClipboardAndTransferIntent(bool closeAll) => OnSta(() =>
    {
        using var main = new MainForm(new RemoteDeskSettings(), Path.Combine(AppContext.BaseDirectory, "ssh-ui-preview", Guid.NewGuid().ToString("N")));
        var client = Field<RemoteViewerClient>(main, "_viewerClient"); client.SetLocalInputPaused(true);
        var relayLifetime = Field<CancellationTokenSource>(main, "_relayOperationCancellation");
        using var pending = CancellationTokenSource.CreateLinkedTokenSource(relayLifetime.Token);
        Set(main, "_sshOpening", pending);
        try
        {
        Set(main, "_pastingClipboardFilesFromMain", true); Set(main, "_pullingRemoteFilesFromMain", true);
        var key = Field<TextBox>(main, "_relayViewerPasswordBox"); key.Text = "desktop-key-draft";
        Field<Button>(main, "_sendClipboardButton").Enabled = false;
        Field<Button>(main, "_readClipboardButton").Enabled = true;
        Call(main, "UpdateRelayActionState");
        Assert.True(Field<Button>(main, "_sshTerminalButton").Enabled);
        Assert.False(Field<ToolStripMenuItem>(main, "_manageSshAliasesButton").Enabled);
        Assert.Contains("取消", Field<ToolTip>(main, "_toolTip").GetToolTip(Field<Button>(main, "_sshTerminalButton")));

        if (closeAll) Call(main, "CloseSshTerminals");
        else ((Task)Call(main, "OpenSshTerminalAsync")!).GetAwaiter().GetResult();

        Assert.True(pending.IsCancellationRequested); Assert.False(relayLifetime.IsCancellationRequested);
        Assert.True(client.IsLocalInputPaused); Assert.True(Field<bool>(main, "_pastingClipboardFilesFromMain"));
        Assert.True(Field<bool>(main, "_pullingRemoteFilesFromMain")); Assert.Equal("desktop-key-draft", key.Text);
        Assert.False(Field<Button>(main, "_sendClipboardButton").Enabled); Assert.True(Field<Button>(main, "_readClipboardButton").Enabled);
        Set(main, "_sshOpening", null); Call(main, "UpdateRelayActionState");
        Assert.True(Field<ToolStripMenuItem>(main, "_manageSshAliasesButton").Enabled); // Works offline, no selected device or configured relay.
        Assert.False(Field<ToolStripMenuItem>(main, "_configureSshAliasButton").Enabled);
        Assert.DoesNotContain("请先关闭", Field<ToolTip>(main, "_toolTip").GetToolTip(Field<Button>(main, "_relayLogoutButton")));
        }
        finally { Set(main, "_sshOpening", null); }
    });
    [Fact]
    public void LongAliasesCanBeDistinguishedAndDetailsFollowSelection() => OnSta(() =>
    {
        string prefix = new string('a', 63), user = new string('u', 128);
        SshCommandProfile first = new(Guid.NewGuid(), prefix + "b", "aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa", new string('B', 64), new string('A', 64), user, null);
        SshCommandProfile second = first with { Id = Guid.NewGuid(), Alias = prefix + "c", DeviceId = "bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb" };
        using var dialog = MainForm.CreateSshAliasManagerDialog([second, first], SystemFonts.MessageBoxFont!, out var aliases);
        var detail = Assert.Single(Assert.IsType<TableLayoutPanel>(aliases.Parent).Controls.OfType<TextBox>());
        Assert.True(detail.ReadOnly); Assert.True(detail.Multiline); Assert.True(detail.WordWrap);
        Assert.Contains(first.Alias, detail.Text); Assert.Contains(first.DeviceId, detail.Text); Assert.Contains(user, detail.Text);
        aliases.SelectedIndex = 1;
        Assert.Contains(second.Alias, detail.Text); Assert.Contains(second.DeviceId, detail.Text);
        Assert.DoesNotContain(first.DeviceId, detail.Text);
    });
    [Fact]
    public void OfflineManagerUsesSavedMetadataAndEmptyManagerCannotRemove() => OnSta(() =>
    {
        SshCommandProfile profile = new(Guid.NewGuid(), "5090", "aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa", new string('B', 64), new string('A', 64), "fixture", null);
        using var dialog = MainForm.CreateSshAliasManagerDialog([profile], SystemFonts.MessageBoxFont!, out var aliases);
        Assert.Equal(ComboBoxStyle.DropDownList, aliases.DropDownStyle);
        Assert.Contains("5090", aliases.SelectedItem!.ToString());
        Assert.True(Assert.IsType<Button>(dialog.AcceptButton).Enabled);
        using var empty = MainForm.CreateSshAliasManagerDialog([], SystemFonts.MessageBoxFont!, out _);
        Assert.False(Assert.IsType<Button>(empty.AcceptButton).Enabled);
    });
    [Theory]
    [InlineData(true, "$env:ProgramData")]
    [InlineData(false, "/etc/ssh/")]
    public void KeyRotationRequestsAnIndependentFingerprintForTheSelectedSystem(bool windows, string keyDirectory) => OnSta(() =>
    {
        using var dialog = MainForm.CreateSshFingerprintDialog("Target", true, windows, SystemFonts.MessageBoxFont!, out var input);
        Assert.Empty(input.Text);
        var panel = Assert.IsType<TableLayoutPanel>(input.Parent);
        Assert.Contains(panel.Controls.OfType<TextBox>(), box => box.ReadOnly && box.Text.Contains(keyDirectory));
        Assert.False(Assert.IsType<Button>(dialog.AcceptButton).Enabled);
        input.Text = "SHA256:" + new string('A', 43);
        Assert.True(Assert.IsType<Button>(dialog.AcceptButton).Enabled);
    });

    [Fact]
    public void ConfigurationDialogExplainsFileChangesWithoutCollectingSshPassword() => OnSta(() =>
    {
        using var dialog = MainForm.CreateSshAliasDialog("Owned device", SystemFonts.MessageBoxFont!, "gate-only", null, "5090",
            out var user, out var gate, out var identity, out var alias);
        Assert.Equal("5090", alias.Text); Assert.Equal(64, alias.MaxLength);
        Assert.Equal("gate-only", gate.Text); Assert.True(gate.UseSystemPasswordChar);
        Assert.False(user.UseSystemPasswordChar); Assert.False(identity.UseSystemPasswordChar); Assert.False(alias.UseSystemPasswordChar);
        var panel = Assert.IsType<TableLayoutPanel>(alias.Parent);
        Assert.Contains(panel.Controls.OfType<Label>(), label => label.Text.Contains(".ssh/config", StringComparison.Ordinal));
        Assert.Contains(panel.Controls.OfType<Label>(), label => label.Text.Contains("SSH 密码不保存", StringComparison.Ordinal));
        Assert.Equal("验证并配置别名", Assert.IsType<Button>(dialog.AcceptButton).Text);
    });

    [Fact]
    public void WindowsFirstLaunchShowsOnlyDeviceKeyAndKeepsManualLoginOptional() => OnSta(() =>
    {
        string device = Guid.NewGuid().ToString();
        var target = new WindowsSshPairing.Target("Test", 0, device,
            new RelayConnectionOptions("relay.example", 56567, "test", new string('a', 64), device));
        using var dialog = MainForm.CreateSshAliasDialog("Windows", SystemFonts.MessageBoxFont!, "", null, "rd-test",
            out var user, out var key, out var identity, out var alias, nativeWindows: true, launchAction: "打开 Codex 会话",
            pairingTarget: target);
        Assert.Equal("sshLoginBody", key.Parent!.Name);
        Assert.Equal("sshAdvancedSettings", user.Parent!.Name);
        Assert.Same(user.Parent, alias.Parent);
        Assert.Empty(identity.Text);
        Assert.False(Assert.IsType<CheckBox>(dialog.Controls.Find("sshMoreSettings", true).Single()).Checked);
        Assert.Contains("设备密钥", Assert.IsType<Button>(dialog.AcceptButton).Text);
        user.Text = "manual";
        Assert.Equal("打开 Codex 会话", Assert.IsType<Button>(dialog.AcceptButton).Text);
    });

    [Fact]
    public void LostLoginFileOffersNewPairingWithoutSendingOldFile() => OnSta(() =>
    {
        string device = Guid.NewGuid().ToString();
        var profile = new SshTerminalProfile("test", "old", Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString()));
        using var dialog = MainForm.CreateSshAliasDialog("Windows", SystemFonts.MessageBoxFont!, "fixture", profile, "rd-test",
            out var user, out _, out var identity, out _, nativeWindows: true, launchAction: "打开 Codex 会话",
            pairingTarget: new WindowsSshPairing.Target("Test", 0, device));
        Assert.Empty(user.Text);
        Assert.Empty(identity.Text);
        Assert.Contains("设备密钥", Assert.IsType<Button>(dialog.AcceptButton).Text);
    });

    [Fact]
    public void LostLinuxLoginFileCanBeResetWithOneClick() => OnSta(() =>
    {
        var profile = new SshTerminalProfile("test", "user", Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString()));
        using var dialog = MainForm.CreateSshAliasDialog("WSL", SystemFonts.MessageBoxFont!, "fixture", profile, "rd-test",
            out var user, out _, out var identity, out _, launchAction: "打开 Codex 会话");
        Assert.Equal(profile.IdentityFile, identity.Text);
        var reset = Assert.IsType<Button>(dialog.Controls.Find("sshUseDefault", true).Single());
        var click = typeof(Button).GetMethod("OnClick", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        click.Invoke(reset, [EventArgs.Empty]);
        Assert.Empty(identity.Text);
        Assert.Equal(profile.Username, user.Text);
        Assert.False(Assert.IsType<CheckBox>(dialog.Controls.Find("sshMoreSettings", true).Single()).Checked);
    });

    [Fact]
    public void WindowsCodexLaunchShowsUsernameAndPublicKeyHelpBeforeAliasAndRejectsPubAsIdentity() => OnSta(() =>
    {
        using var dialog = MainForm.CreateSshAliasDialog("Windows", SystemFonts.MessageBoxFont!, "fixture", null, "rd-test",
            out var user, out var gate, out var identity, out var alias, nativeWindows: true, launchAction: "打开 Codex 会话");
        var advanced = Assert.IsType<TableLayoutPanel>(alias.Parent);
        Assert.Equal("sshAdvancedSettings", advanced.Name);
        Assert.Same(advanced, gate.Parent);
        Assert.NotSame(advanced, user.Parent);
        Assert.Contains("Windows 用户名", user.AccessibleName);
        Assert.Single(dialog.Controls.Find("windowsSshHelp", true));
        var toggle = Assert.IsType<CheckBox>(dialog.Controls.Find("sshMoreSettings", true).Single());
        Assert.False(toggle.Checked);
        Assert.Equal("打开 Codex 会话", Assert.IsType<Button>(dialog.AcceptButton).Text);
        user.Text = "fixture";
        identity.Text = @"C:\fixture\key.PUB";
        var click = typeof(Button).GetMethod("OnClick", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        click.Invoke(dialog.AcceptButton, [EventArgs.Empty]);
        Assert.Equal(DialogResult.None, dialog.DialogResult);
        Assert.True(toggle.Checked);
        Assert.Contains("公钥", dialog.Controls.Find("sshValidation", true).Single().Text);
        identity.Clear();
        click.Invoke(dialog.AcceptButton, [EventArgs.Empty]);
        Assert.Equal(DialogResult.OK, dialog.DialogResult);
    });

    [Fact]
    public void OnlyWindowsLoginOffersWindowsAuthorization() => OnSta(() =>
    {
        using var linux = MainForm.CreateSshConnectionDialog("WSL", SystemFonts.MessageBoxFont!, "", out _, out _);
        Assert.Empty(linux.Controls.Find("windowsSshHelp", true));
        using var win = MainForm.CreateSshConnectionDialog("Windows", SystemFonts.MessageBoxFont!, "", null,
            out var user, out var deviceKey, out _, nativeWindows: true);
        Assert.Same(user.Parent, deviceKey.Parent);
        Assert.Single(win.Controls.Find("windowsSshHelp", true));
        Assert.Empty(user.Text);
        using var host = MainForm.CreateWindowsSshLoginDialog(SystemFonts.MessageBoxFont!);
        var account = Assert.IsType<TextBox>(host.Controls.Find("windowsSshAccount", true).Single());
        Assert.True(account.ReadOnly);
        Assert.Equal(WindowsSshLogin.Username, account.Text);
        Assert.Empty(host.Controls.Find("windowsSshPublicKey", true).Single().Text);
    });

    [Fact]
    public void InvalidAliasDoesNotAcceptDialogAndValidAliasUsesExistingInputs() => OnSta(() =>
    {
        using var dialog = MainForm.CreateSshAliasDialog("Owned device", SystemFonts.MessageBoxFont!, "gate-only", null, "50*",
            out var user, out _, out _, out var alias);
        user.Text = "fixture";
        // Controls do not need to be shown or touch a live desktop to dispatch the
        // button handler; reflection avoids PerformClick's visibility filter.
        var click = typeof(Button).GetMethod("OnClick", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        click.Invoke(dialog.AcceptButton, [EventArgs.Empty]);
        Assert.Equal(DialogResult.None, dialog.DialogResult);
        alias.Text = "5090";
        click.Invoke(dialog.AcceptButton, [EventArgs.Empty]);
        Assert.Equal(DialogResult.OK, dialog.DialogResult);
    });

    private static void OnSta(Action action)
    {
        Exception? error = null;
        var thread = new Thread(() =>
        {
            string previous = RemoteDeviceIdentity.LocalId;
            try { action(); } catch (Exception failure) { error = failure; }
            finally { RemoteDeviceIdentity.LocalId = previous; }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA); thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(20)));
        if (error is not null) ExceptionDispatchInfo.Capture(error).Throw();
    }
    private static T Field<T>(MainForm form, string field) => (T)typeof(MainForm).GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(form)!;
    private static void Set(MainForm form, string field, object? value) => typeof(MainForm).GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(form, value);
    private static object? Call(MainForm form, string method) => typeof(MainForm).GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(form, null);
}
