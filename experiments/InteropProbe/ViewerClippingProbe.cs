using System.Reflection;
using RemoteDesk;

internal static class ViewerClippingProbe
{
    internal static void Verify(string output)
    {
        var cases = new List<object>();
        var fonts = new List<Font>();
        int failures = 0;
        using var client = new RemoteViewerClient();
        using var viewer = new RemoteViewerWindow(client, "RemoteDesk 布局测试（独立桌面）", true, true, true, true, true, false);
        var footer = Get<Panel>(viewer, "_statusFooterPanel");
        var actions = Get<FlowLayoutPanel>(viewer, "_fileTransferActionsPanel");
        var status = Get<Control>(viewer, "_statusBar");
        var picture = viewer.Controls.OfType<PictureBox>().Single();
        var overflow = Get<ViewerActionOverflow>(viewer, "_statusActionOverflow");
        // The clipping stress case forces phone navigation and multi-monitor
        // controls on simultaneously. Check identities, not a platform's count.
        var display = Get<Button>(viewer, "_displayScaleButton");
        var fullScreen = Get<Button>(viewer, "_fullScreenButton");
        var switchScreen = Get<Button>(viewer, "_switchCaptureTargetButton");
        var back = Get<Button>(viewer, "_androidBackButton");
        var home = Get<Button>(viewer, "_androidHomeButton");
        var primary = new HashSet<Button> { back, home, display, fullScreen, switchScreen };
        var expectedActions = new[] {
            "_androidBackButton", "_androidHomeButton", "_androidRecentsButton",
            "_inputPauseButton", "_transferTasksButton",
            "_sendFilesButton", "_sendFolderButton",
            "_pullRemoteFilesButton", "_openReceivedFilesButton", "_remoteInputMethodButton",
            "_switchCaptureTargetButton", "_additionalScreenButton", "_displayScaleButton",
            "_fullScreenButton", "_privacyScreenButton", "_sendAccountPackageButton"
        }.Select(name => Get<Button>(viewer, name)).ToHashSet();
        viewer.Show();
        Invoke(viewer, "UninstallSystemKeyboardCapture");
        Invoke(status, "SetStatus", "剪贴板已同步；远端正在等待确认文件接收位置。", Color.LightGreen);
        Invoke(status, "SetDetails", "H.264 / D3D11 硬解 3840×2160 · 60 FPS · 中继 28 ms · 画质增强已开启", Color.LightGray);
        foreach (Button action in overflow.Buttons.Where(b => b != overflow.MoreButton)) action.Visible = true;
        Invoke(viewer, "UpdateStatusFooterLayout", new object?[] { null });
        foreach (float fontSize in new[] { 9f, 14f, 20f, 9f })
        {
            // Change at runtime after the form has been shown. This catches stale
            // preferred-height caches which a newly constructed form can hide.
            var font = new Font("Microsoft YaHei UI", fontSize);
            fonts.Add(font);
            viewer.Font = font;
            foreach (Size size in new[] { new Size(1400, 800), new Size(1000, 640), new Size(800, 480),
                new Size(640, 360), new Size(480, 320), new Size(360, 240), new Size(1000, 640) })
            {
                viewer.MinimumSize = Size.Empty;
                viewer.ClientSize = size;
                for (int i = 0; i < 5; i++) Application.DoEvents();
                var problems = new List<string>();
                if (picture.ClientSize.Height < 80)
                    problems.Add($"Remote viewport squeezed to {picture.ClientSize.Height}px");
                if (!viewer.ClientRectangle.Contains(footer.Bounds)) problems.Add($"Footer {footer.Bounds} outside client {viewer.ClientRectangle}");
                if (footer.Bounds.IntersectsWith(picture.Bounds)) problems.Add("Footer overlaps remote picture");
                if (status.Bounds.IntersectsWith(actions.Bounds)) problems.Add("Status overlaps action buttons");
                foreach (Control action in actions.Controls.Cast<Control>().Where(c => c.Visible))
                {
                    if (!actions.ClientRectangle.Contains(action.Bounds)) problems.Add($"Action '{action.Text}' {action.Bounds} clipped by {actions.ClientRectangle}");
                    if (!footer.RectangleToScreen(footer.ClientRectangle).Contains(action.RectangleToScreen(action.ClientRectangle)))
                        problems.Add($"Action '{action.Text}' outside footer");
                    Size text = TextRenderer.MeasureText(action.Text, action.Font, Size.Empty, TextFormatFlags.SingleLine);
                    if (text.Height + action.Padding.Vertical > action.ClientSize.Height)
                        problems.Add($"Action '{action.Text}' text height {text.Height} > {action.ClientSize.Height}");
                }
                bool hasDetails = (bool)status.GetType().GetProperty("HasVisibleDetails")!.GetValue(status)!;
                var bounds = RemoteViewerWindow.CalculateStatusBarLayout(status.ClientSize, status.Padding, hasDetails, status.DeviceDpi);
                int lineHeight = TextRenderer.MeasureText("同步状态 Ag中文", status.Font, Size.Empty,
                    TextFormatFlags.SingleLine | TextFormatFlags.NoPadding).Height;
                if (bounds.StatusBounds.Height < lineHeight || (hasDetails && bounds.DetailsBounds.Height < lineHeight))
                    problems.Add($"Status text height {lineHeight} (measured {RemoteViewerWindow.MeasureStatusTextHeight(status.Font)}) > rows {bounds.StatusBounds.Height}/{bounds.DetailsBounds.Height}");
                var inline = actions.Controls.OfType<Button>().Where(b => b.Visible && b != overflow.MoreButton).ToArray();
                if (inline.Length + overflow.OverflowButtons.Count != expectedActions.Count ||
                    !expectedActions.SetEquals(inline.Concat(overflow.OverflowButtons)))
                    problems.Add("Inline + overflow actions do not cover the exact expected commands, including Android navigation and independent screens");
                foreach (var button in inline.Where(b => !primary.Contains(b)))
                    problems.Add($"Secondary command '{button.Text}' reappeared in the primary toolbar");
                overflow.RebuildMenu();
                if (!overflow.MenuForTests.Items.OfType<ToolStripMenuItem>().Select(item => (item.Text ?? string.Empty, item.Enabled))
                        .SequenceEqual(overflow.OverflowButtons.Select(button => (button.Text, button.Enabled))))
                    problems.Add("Overflow menu does not match the available commands or their enabled state");
                using var bitmap = new Bitmap(viewer.Width, viewer.Height);
                viewer.DrawToBitmap(bitmap, new Rectangle(Point.Empty, viewer.Size));
                string image = $"viewer-{fontSize}-{size.Width}-{cases.Count}.png";
                bitmap.Save(Path.Combine(output, image));
                int idle = 0;
                LayoutEventHandler count = (_, _) => idle++;
                footer.Layout += count;
                for (int i = 0; i < 5; i++) { Thread.Sleep(10); Application.DoEvents(); }
                footer.Layout -= count;
                if (idle > 2) problems.Add($"Layout did not settle ({idle} idle layouts)");
                if (problems.Count > 0) failures++;
                cases.Add(new { fontSize, size, dpi = viewer.DeviceDpi, image, footer = footer.Bounds,
                    viewport = picture.Bounds, actions = actions.Bounds, status = status.Bounds, hasDetails,
                    inline = inline.Select(b => b.Text).ToArray(), overflow = overflow.OverflowButtons.Select(b => b.Text).ToArray(),
                    problems, passed = problems.Count == 0 });
                Console.WriteLine($"{(problems.Count == 0 ? "PASS" : "FAIL")} viewer {fontSize}pt {size}: {string.Join("; ", problems)}");
            }
        }
        var finalFont = new Font("Microsoft YaHei UI", 20f);
        fonts.Add(finalFont);
        viewer.Font = finalFont;
        viewer.MinimumSize = Size.Empty;
        viewer.ClientSize = new Size(360, 240);
        for (int i = 0; i < 5; i++) Application.DoEvents();
        picture.Focus();
        bool menuOpened = false, pictureFocusedAtMenuOpen = false;
        overflow.MenuForTests.Opened += (_, _) =>
        {
            menuOpened = true;
            pictureFocusedAtMenuOpen = picture.ContainsFocus;
        };
        overflow.MoreButton.PerformClick();
        Application.DoEvents();
        // On a private station Windows can immediately close a popup because
        // there is no interactive foreground window. Check ownership at Opened.
        bool menuFocus = menuOpened && !pictureFocusedAtMenuOpen;
        using (var bitmap = new Bitmap(overflow.MenuForTests.Width, overflow.MenuForTests.Height))
        {
            overflow.MenuForTests.DrawToBitmap(bitmap, new Rectangle(Point.Empty, bitmap.Size));
            bitmap.Save(Path.Combine(output, "viewer-more-menu.png"));
        }
        var scaleButton = Get<Button>(viewer, "_displayScaleButton");
        bool previousScale = viewer.AllowDisplayUpscalingForEntityTests;
        var displayMenu = viewer.DisplayMenuForEntityTests;
        bool displayOpened = false;
        displayMenu.Opened += (_, _) => displayOpened = true;
        var scaleItem = overflow.MenuForTests.Items.OfType<ToolStripMenuItem>().SingleOrDefault(item => item.Text == scaleButton.Text);
        if (scaleItem is not null) scaleItem.PerformClick();
        overflow.MenuForTests.Close();
        if (scaleItem is null) scaleButton.PerformClick();
        for (int i = 0; i < 5; i++) Application.DoEvents();
        using (var bitmap = new Bitmap(displayMenu.Width, displayMenu.Height))
        {
            displayMenu.DrawToBitmap(bitmap, new Rectangle(Point.Empty, bitmap.Size));
            bitmap.Save(Path.Combine(output, "viewer-display-menu.png"));
        }
        displayMenu.Items[1].PerformClick();
        displayMenu.Close();
        bool menuAction = displayOpened && viewer.AllowDisplayUpscalingForEntityTests != previousScale;
        cases.Add(new { scenario = "More menu keeps focus local and invokes the real scaling command", menuFocus, menuAction,
            menuOpened, pictureFocusedAtMenuOpen,
            pictureFocus = picture.ContainsFocus, moreFocused = overflow.MoreButton.Focused,
            active = viewer.ActiveControl?.GetType().Name, passed = menuFocus && menuAction });
        if (!menuFocus || !menuAction) failures++;
        int fullScreenLayouts = 0;
        LayoutEventHandler fullScreenCounter = (_, _) => fullScreenLayouts++;
        footer.Layout += fullScreenCounter;
        viewer.ToggleFullScreen();
        for (int i = 0; i < 5; i++) Application.DoEvents();
        fullScreenLayouts = 0;
        for (int i = 0; i < 10; i++) { Thread.Sleep(10); Application.DoEvents(); }
        bool fullScreenStable = !footer.Visible && fullScreenLayouts <= 2 && picture.Height == viewer.ClientSize.Height;
        viewer.ToggleFullScreen();
        Invoke(viewer, "UninstallSystemKeyboardCapture");
        for (int i = 0; i < 5; i++) Application.DoEvents();
        bool restoredFooter = footer.Visible && viewer.ClientRectangle.Contains(footer.Bounds) && picture.Height >= 80;
        footer.Layout -= fullScreenCounter;
        cases.Add(new { scenario = "Fullscreen hides toolbar without a reparent loop and restores it", passed = fullScreenStable && restoredFooter });
        if (!fullScreenStable || !restoredFooter) failures++;
        foreach (int height in new[] { 600, 240, 600 })
        {
            viewer.MinimumSize = Size.Empty;
            viewer.ClientSize = new Size(360, height);
            for (int i = 0; i < 5; i++) Application.DoEvents();
            bool passed = picture.Height >= 80 && viewer.ClientRectangle.Contains(footer.Bounds);
            cases.Add(new { scenario = "Height-only resize", height, passed });
            if (!passed) failures++;
        }
        // At a generous width the toolbar must also regain every applicable
        // primary action after capability changes, without an extra resize.
        viewer.Font = fonts[0];
        viewer.ClientSize = new Size(1400, 800);
        foreach (var (platform, multiScreen) in new[] {
            (RemoteDevicePlatforms.Android, false), (RemoteDevicePlatforms.Windows, true),
            (RemoteDevicePlatforms.Linux, false), (RemoteDevicePlatforms.Android, false) })
        {
            bool phone = platform == RemoteDevicePlatforms.Android;
            viewer.SetRemotePlatform(platform);
            viewer.SetCaptureTargets(multiScreen ? [new("first", "主屏"), new("second", "副屏")] : [new("first", "主屏")], "first");
            viewer.SetCaptureTargetSelectionEnabled(multiScreen);
            for (int i = 0; i < 5; i++) Application.DoEvents();
            var expected = new HashSet<Button> { display, fullScreen };
            if (phone) { expected.Add(back); expected.Add(home); }
            if (multiScreen) expected.Add(switchScreen);
            var inline = actions.Controls.OfType<Button>().Where(b => b.Visible && b != overflow.MoreButton).ToArray();
            bool passed = expected.SetEquals(inline) &&
                overflow.OverflowButtons.Contains(Get<Button>(viewer, "_androidRecentsButton")) == phone;
            cases.Add(new { scenario = "Platform-specific primary commands", platform, multiScreen,
                expected = expected.Select(b => b.Text).ToArray(), inline = inline.Select(b => b.Text).ToArray(), passed });
            if (!passed) failures++;
        }
        viewer.Close();
        viewer.Dispose();
        VerifyDynamicNativeOffer(output, cases, ref failures);
        foreach (Font font in fonts) font.Dispose();
        Application.DoEvents();
        Program.Save(Path.Combine(output, "viewer-layout.json"), new { complete = true, failures, cases,
            scope = "Actual WinForms on a private station, runtime fonts/resizes; no settings, real input or network sessions" });
        if (failures > 0) throw new InvalidOperationException($"Viewer layout: {failures} cases clipped; see viewer-layout.json");
    }

    private static void VerifyDynamicNativeOffer(string output, List<object> cases, ref int failures)
    {
        foreach (float points in new[] { 9f, 20f })
        {
            using var client = new RemoteViewerClient();
            using var viewer = new RemoteViewerWindow(client, "Dynamic native-detail capability", false, false, false, false, false, false);
            using var font = new Font("Microsoft YaHei UI", points);
            viewer.Font = font;
            viewer.Show();
            Invoke(viewer, "UninstallSystemKeyboardCapture");
            viewer.ClientSize = new Size(1400, 800);
            Pump();
            var button = Get<ToolStripMenuItem>(viewer, "_nativeDetailMenuItem");
            bool Reachable() => button.Available && viewer.DisplayMenuForEntityTests.Items.Contains(button);
            void Offer(bool available)
            {
                var offer = new NativeDetailOffer(1, new Size(1920, 1080), available);
                typeof(RemoteViewerClient).GetField("_nativeOffer", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(client, offer);
                Invoke(viewer, "OnNativeOfferChanged", offer);
                Pump();
            }
            Offer(true);
            bool appeared = Reachable();
            using (var bitmap = new Bitmap(viewer.Width, viewer.Height))
            {
                viewer.DrawToBitmap(bitmap, new Rectangle(Point.Empty, viewer.Size));
                bitmap.Save(Path.Combine(output, $"viewer-native-appeared-{points}.png"));
            }
            viewer.ToggleNativeDetailsAsync().GetAwaiter().GetResult();
            Offer(false);
            bool paused = Reachable() && button.Checked && button.Text!.Contains("已暂停");
            viewer.ToggleNativeDetailsAsync().GetAwaiter().GetResult();
            Pump();
            bool hiddenAfterOff = !button.Available;
            Offer(true);
            bool returned = Reachable();
            bool passed = appeared && paused && hiddenAfterOff && returned;
            cases.Add(new { scenario = "Native-detail capability changes without resizing", points,
                dpi = viewer.DeviceDpi, appeared, paused, hiddenAfterOff, returned, passed });
            if (!passed) failures++;
            viewer.Close();
        }

        static void Pump() { for (int i = 0; i < 5; i++) Application.DoEvents(); }
    }

    private static T Get<T>(object instance, string field) => (T)instance.GetType().GetField(field,
        BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(instance)!;
    private static object? Invoke(object instance, string method, params object?[] args) => instance.GetType().GetMethod(method,
        BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!.Invoke(instance, args);
}
