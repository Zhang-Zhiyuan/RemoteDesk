using System.Reflection;
using System.Runtime.ExceptionServices;
using Xunit;

namespace RemoteDesk.Tests;

[Collection("Relay key preview controls")]
public sealed class MainViewerDpiLayoutTests
{
    [Fact]
    public void FleetCenterShowsUpdateReasonAndKeepsSelectionAcrossRefresh() => OnSta(() =>
    {
        string? identity = RemoteDeviceIdentity.LocalId;
        try
        {
            using var main = new MainForm(new RemoteDeskSettings(), Path.Combine(Path.GetTempPath(), "RemoteDeskDpiPreview"));
            var entry = Get<Button>(main, "_fleetCheck");
            Assert.Equal("更新中心", entry.Text);
            Assert.Same(Get<Button>(main, "_relayConnectButton").Parent, entry.Parent);
            using var center = main.CreateFleetCenter();
            var layout = Assert.IsType<TableLayoutPanel>(center.Controls[0]);
            var table = Assert.Single(layout.Controls.OfType<DataGridView>());
            var fixture = new RelayOnlineDevice("1", "设备 A", "Windows", null, false, 0)
            { AppVersion = "1.0.101", UpdateStatus = new("viewing", "1.0.102") };
            var next = fixture with { DeviceId = "2", UpdateStatus = new("download", "1.0.102", 38) };
            foreach (int width in new[] { 920, 430, 740 })
            {
                center.ClientSize = new Size(width, 480);
                center.PerformLayout();
                MainForm.PopulateFleetRows(table, [fixture, next], "1");
                Assert.Equal("设备 A（本机）", table.Rows[0].Cells[0].Value);
                Assert.Equal("已暂缓 · 正在控制其他设备", table.Rows[0].Cells[4].Value);
                table.CurrentCell = table.Rows[1].Cells[0];
                MainForm.PopulateFleetRows(table, [next, fixture], "1");
                Assert.Equal("2", table.CurrentRow!.Tag);
                Assert.Equal("下载中 38%", table.CurrentRow.Cells[4].Value);
                Assert.True(table.Width <= center.ClientSize.Width);
            }
        }
        finally { RemoteDeviceIdentity.LocalId = identity; }
    });

    [Fact]
    public void ParkedViewerCommandsRemainInOwningFormsDpiNotificationTree() => OnSta(() =>
    {
        using var client = new RemoteViewerClient();
        using var viewer = new RemoteViewerWindow(client, "Synthetic DPI controls", true, true, true, true, true, false);
        var overflow = Get<ViewerActionOverflow>(viewer, "_statusActionOverflow");
        var parked = Get<Panel>(overflow, "_overflowOwner");
        Assert.Same(viewer, parked.FindForm());
        Assert.Equal(Size.Empty, parked.Size);
        Assert.False(parked.TabStop);
        Assert.NotEqual(DockStyle.Fill, parked.Dock);
    });

    [Fact]
    public void NarrowAndroidViewerPrioritizesBackAndHomeAcrossPlatformChanges() => OnSta(() =>
    {
        using var client = new RemoteViewerClient();
        using var viewer = new RemoteViewerWindow(client, "Synthetic phone", true, false, false, false, false, true);
        var overflow = Get<ViewerActionOverflow>(viewer, "_statusActionOverflow");
        var parked = Get<Panel>(overflow, "_overflowOwner");
        var actions = Get<FlowLayoutPanel>(viewer, "_fileTransferActionsPanel");
        var back = Get<Button>(viewer, "_androidBackButton");
        var home = Get<Button>(viewer, "_androidHomeButton");
        // Use the actual toolbar configuration without showing the viewer or installing input hooks.
        var footer = actions.Parent!;
        footer.Controls.Remove(actions);
        viewer.Controls.Remove(parked);
        try
        {
            static int Width(Button b) => b.GetPreferredSize(Size.Empty).Width + b.Margin.Horizontal;
            int available = Width(back) + Width(home) + Width(overflow.MoreButton) + actions.Padding.Horizontal;
            foreach (string platform in new[] { RemoteDevicePlatforms.Android, RemoteDevicePlatforms.Windows, RemoteDevicePlatforms.Android })
            {
                viewer.SetRemotePlatform(platform);
                overflow.Apply(available, viewer.Font);
                if (platform == RemoteDevicePlatforms.Android)
                {
                    Assert.Same(actions, back.Parent);
                    Assert.Same(actions, home.Parent);
                    Assert.Contains(viewer.DisplayScaleButtonForEntityTests, overflow.OverflowButtons);
                }
                else
                {
                    Assert.False(back.Visible);
                    Assert.False(home.Visible);
                    Assert.Same(actions, viewer.DisplayScaleButtonForEntityTests.Parent);
                }
            }
        }
        finally
        {
            viewer.Controls.Add(parked);
            footer.Controls.Add(actions);
        }
    });

    [Fact]
    public void SavedDeviceActionsWrapInsteadOfClippingAtLargeDpi() => OnSta(() =>
    {
        string? identity = RemoteDeviceIdentity.LocalId;
        try
        {
            using var main = new MainForm(new RemoteDeskSettings(), Path.Combine(Path.GetTempPath(), "RemoteDeskDpiPreview"));
            var edit = Get<Button>(main, "_editSavedDeviceRemarkButton");
            var actions = Assert.IsType<FlowLayoutPanel>(edit.Parent);
            Assert.True(actions.WrapContents);
            Assert.False(actions.AutoSize);
            // Detach only these owned preview controls so layout can run without
            // showing a window or changing any real settings/input/session.
            actions.Parent!.Controls.Remove(actions);
            using (actions)
            {
                foreach (Button button in actions.Controls) button.MinimumSize = new Size(200, 50);
                actions.Width = 300;
                MainForm.ConstrainWrappedActionRow(actions, actions.Width);
                actions.PerformLayout();
                Assert.All(actions.Controls.Cast<Control>(), control => Assert.True(actions.ClientRectangle.Contains(control.Bounds)));
                Assert.True(actions.Height >= 100);
            }
        }
        finally { RemoteDeviceIdentity.LocalId = identity; }
    });

    private static T Get<T>(object instance, string name) => (T)instance.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(instance)!;
    private static void OnSta(Action action)
    {
        Exception? failure = null;
        var thread = new Thread(() => { try { action(); } catch (Exception error) { failure = error; } });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(20)));
        if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
    }
}
