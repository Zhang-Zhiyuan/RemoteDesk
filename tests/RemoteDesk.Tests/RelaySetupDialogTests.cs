using Xunit;

namespace RemoteDesk.Tests;

public sealed class RelaySetupDialogTests
{
    private static RelaySettings SavedServer() => new()
    {
        ServerAddress = "relay.example.test",
        SshPort = 2222,
        RelayPort = 56568,
        ProtectedAccessToken = "synthetic-protected-token",
        TlsCertificateSha256 = new string('A', 64)
    };

    private static TableLayoutPanel Content(RelaySetupDialog dialog) =>
        Assert.IsType<TableLayoutPanel>(Assert.Single(Assert.IsType<Panel>(dialog.Controls[0]).Controls.Cast<Control>()));

    [Fact]
    public void DeploymentExplainsLiveCompatibilitySeparatelyFromTheRestartWaitLimit()
    {
        using var dialog = new RelaySetupDialog(SavedServer());
        var content = Content(dialog);
        var wait = Assert.IsType<CheckBox>(content.Controls["waitForIdle"]);
        Assert.Contains("需重启时", wait.Text);
        Assert.Contains("2 小时", wait.Text);
        Assert.Contains("30 秒", wait.Text);
        Assert.Contains(content.Controls.OfType<Label>(), label => label.Text.Contains("兼容版本优先在线更新"));
        using var login = new RelaySetupDialog(SavedServer(), loginOnly: true);
        Assert.DoesNotContain(Content(login).Controls.OfType<Label>(), label => label.Text.Contains("在线更新"));
    }

    [Fact]
    public void ReturningToTheSavedServerPreservesTheWaitChoice()
    {
        using var dialog = new RelaySetupDialog(SavedServer());
        var content = Content(dialog);
        var server = Assert.IsType<TextBox>(content.GetControlFromPosition(1, 0));
        var wait = Assert.IsType<CheckBox>(content.Controls["waitForIdle"]);
        Assert.True(dialog.WaitForIdle);
        server.Text = "other.example.test";
        Assert.False(wait.Enabled);
        Assert.False(dialog.WaitForIdle);
        server.Text = "  RELAY.example.test ";
        Assert.True(dialog.WaitForIdle);

        var ports = content.Controls.OfType<NumericUpDown>().ToArray();
        Assert.Equal(2, ports.Length);
        foreach (var port in ports)
        {
            port.Value++;
            Assert.False(wait.Enabled);
            Assert.False(dialog.WaitForIdle);
            port.Value--;
            Assert.True(dialog.WaitForIdle);

            // Typing into a NumericUpDown does not commit its Value until focus changes.
            var edit = Assert.Single(port.Controls.OfType<TextBox>());
            string saved = edit.Text;
            edit.Text = "42";
            Assert.False(dialog.WaitForIdle);
            edit.Text = saved;
            Assert.True(dialog.WaitForIdle);
        }

        wait.Checked = false;
        server.Clear();
        server.Text = "relay.example.test";
        Assert.True(wait.Enabled);
        Assert.False(wait.Checked);
        Assert.False(dialog.WaitForIdle);
    }

    [Fact]
    public void LoginAndUnconfiguredServersNeverOfferWaiting()
    {
        using var login = new RelaySetupDialog(SavedServer(), loginOnly: true);
        Assert.False(login.WaitForIdle);
        Assert.Empty(login.Controls.Find("waitForIdle", true));
        Assert.Single(Content(login).Controls.OfType<NumericUpDown>());

        foreach (Action<RelaySettings> remove in new Action<RelaySettings>[]
        {
            s => s.ServerAddress = " ",
            s => s.ProtectedAccessToken = " ",
            s => s.TlsCertificateSha256 = null,
            s => s.TlsCertificateSha256 = "invalid"
        })
        {
            var settings = SavedServer();
            remove(settings);
            using var dialog = new RelaySetupDialog(settings);
            Assert.False(dialog.WaitForIdle);
            Assert.Empty(dialog.Controls.Find("waitForIdle", true));
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ClearingPasswordLeavesOnlyTheSubmittedRequestWithThePassword(bool loginOnly)
    {
        using var dialog = new RelaySetupDialog(SavedServer(), loginOnly);
        var password = Assert.Single(Content(dialog).Controls.OfType<TextBox>(), box => box.UseSystemPasswordChar);
        password.Text = "synthetic-password";
        var request = dialog.CreateRequest(null);
        dialog.ClearPassword();
        Assert.Equal("synthetic-password", request.AdminPassword);
        Assert.Empty(password.Text);
        Assert.False(password.CanUndo);
        Assert.Empty(dialog.CreateRequest(null).AdminPassword);
    }

    [Fact]
    public void NarrowDialogKeepsWrappedWaitOptionAndSubmitButtonReachable()
    {
        using var dialog = new RelaySetupDialog(SavedServer());
        var content = Content(dialog);
        var wait = Assert.IsType<CheckBox>(content.Controls["waitForIdle"]);
        var submit = Assert.IsType<Button>(dialog.AcceptButton);
        using var larger = new Font(dialog.Font.FontFamily, dialog.Font.Size * 1.5f);
        wait.Font = larger;
        foreach (var size in new[] { new Size(320, 230), new Size(640, 510) })
        {
            dialog.ClientSize = size;
            dialog.PerformLayout();
            content.Parent!.PerformLayout();
            content.PerformLayout();
            Assert.True(wait.Height >= ResponsiveWindowLayout.WrappedCheckBoxHeight(wait, wait.Width));
            Assert.True(content.ClientRectangle.Contains(wait.Bounds));
            Assert.True(content.ClientRectangle.Contains(submit.Parent!.Bounds));
            Assert.True(submit.Parent.ClientRectangle.Contains(submit.Bounds));
            Assert.True(submit.Parent.Top >= wait.Bottom);
        }
    }
}
