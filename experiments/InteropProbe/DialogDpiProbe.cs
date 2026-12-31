using RemoteDesk;

// Production dialog controls, synthetic data and synthetic DPI messages on an
// isolated station. Never changes monitor settings or confirms any operation.
internal static class DialogDpiProbe
{
    internal static void Verify(string output)
    {
        var cases = new List<object>();
        var failures = new List<string>();
        FileTransferConfirmationItem[] items = [new("文件", @"C:\Synthetic\测试资料\项目说明.txt", "项目说明.txt", 1024,
            @"D:\RemoteDeskReceived\测试资料\项目说明 (2).txt")];
        var task = new RemoteFileTransferTaskSnapshot(Guid.NewGuid(), 1, RemoteFileTransferDirection.Upload,
            RemoteFileTransferTaskState.AwaitingReceipt, "发送项目文档", items[0].TransferName, 1024, 1024, 0, 1,
            true, "文件数据已发送，等待远端保存回执。", Destination: items[0].DestinationPath);
        (string Name, Func<Form> Create)[] factories = [
            ("file-confirm", () => new FileTransferConfirmationDialog("确认文件传输", "发送文件到远端", items,
                "文件夹会打包为 ZIP。若重名会自动改名；完成后显示实际保存位置。")),
            ("file-batch", () => new FileTransferConfirmationDialog("确认发送文件", "以下文件将发送到远端接收目录。",
                [items[0], new("文件夹", @"C:\测试\Images & Files", "Images & Files.zip", 0, "/tmp/Images & Files.zip")],
                "将打包文件夹，接收端如有重名会自动改名。")),
            ("file-result", () => new FileTransferResultDialog("已发送 1 项，未完成 1 项。",
                "已保存：" + items[0].DestinationPath + "\r\n未完成：另一个文档.txt\r\n远端磁盘空间不足")),
            ("file-tasks", () => new FileTransferTasksWindow(() => [task], (_, _) => Task.FromResult(false))),
            ("file-received", () => new FileTransferTasksWindow(() => [task with {
                Direction = RemoteFileTransferDirection.Download, State = RemoteFileTransferTaskState.Completed,
                DisplayName = "取回项目文档", CompletedItems = 1, Status = "文件已保存。",
                CanCancel = false, LocalFiles = [new(items[0].DestinationPath!, 1, 1, 1024, 1)] }], (_, _) => Task.FromResult(false))),
            ("relay-login", () => new RelaySetupDialog(new RelaySettings { ServerAddress = "relay.example.invalid" }, true)),
            ("relay-deploy", () => new RelaySetupDialog(new RelaySettings { ServerAddress = "relay.example.invalid" }))
        ];
        foreach (var factory in factories)
        {
            using Form form = factory.Create();
            form.Show();
            SyntheticDpi.Pump();
            Rectangle workArea = Screen.FromControl(form).WorkingArea;
            form.Bounds = Rectangle.Inflate(workArea, -12, -12);
            var boundsTransition = SyntheticDpi.Apply(form, 288);
            bool bounded = Screen.FromControl(form).WorkingArea.Contains(form.Bounds);
            cases.Add(new { dialog = factory.Name, boundaryTransition = boundsTransition, bounded, workArea });
            if (!bounded) failures.Add(factory.Name + ": DPI transition leaves dialog outside working area: " + form.Bounds);
            int index = 0;
            foreach (int dpi in new[] { 96, 120, 144, 168, 192, 240, 288, 144, 96 })
            {
                object transition = SyntheticDpi.Apply(form, dpi);
                foreach (Size logicalSize in new[] { new Size(860, 600), new Size(460, 320) })
                {
                    form.MinimumSize = Size.Empty;
                    // A small physical monitor at high DPI deliberately offers
                    // fewer logical pixels, exercising scrolling and wrapping.
                    // The native frame still uses the physical monitor's DPI.
                    // Setting ClientSize asks WinForms to *predict* its border
                    // from the simulated DPI, leaving a stale client rectangle.
                    Size target = new(Math.Min(1280, ResponsiveWindowLayout.ScaleLogical(logicalSize.Width, dpi)),
                        Math.Min(800, ResponsiveWindowLayout.ScaleLogical(logicalSize.Height, dpi)));
                    form.Size = target + (form.Size - form.ClientSize);
                    var scroll = (ScrollableControl)form.Controls[0];
                    scroll.AutoScrollPosition = Point.Empty;
                    SyntheticDpi.Pump();
                    var issues = new List<string>();
                    if (form.ClientSize != target) issues.Add($"Requested {target} client, got {form.ClientSize}");
                    string stem = $"{factory.Name}-{index++}-{dpi}-{logicalSize.Width}";
                    void Capture(string suffix)
                    {
                        using var bitmap = new Bitmap(form.Width, form.Height);
                        form.DrawToBitmap(bitmap, new Rectangle(Point.Empty, form.Size));
                        bitmap.Save(Path.Combine(output, stem + suffix + ".png"));
                    }
                    Capture("");
                    if (factory.Name.StartsWith("file-", StringComparison.Ordinal))
                    {
                        var footer = form.Controls.OfType<FlowLayoutPanel>().Single();
                        var displayed = footer.Controls.OfType<Button>().Where(button => button.Visible).ToArray();
                        if (displayed.Length == 0 || !form.ClientRectangle.Contains(footer.Bounds) ||
                            footer.Bounds.IntersectsWith(scroll.Bounds) || footer.Dock != DockStyle.Bottom)
                            issues.Add($"Pinned file actions unavailable: client {form.ClientRectangle} " +
                                $"footer {footer.Bounds} viewport {scroll.Bounds} buttons {displayed.Length}");
                        foreach (var button in displayed)
                        {
                            Size preferred = button.GetPreferredSize(Size.Empty);
                            if (!footer.ClientRectangle.Contains(button.Bounds) || button.Width + 2 < preferred.Width ||
                                button.Height + 2 < preferred.Height || displayed.Any(other =>
                                    other != button && button.Bounds.IntersectsWith(other.Bounds)))
                                issues.Add($"File action clipped: {button.Text} {button.Bounds}, preferred {preferred}");
                        }
                    }
                    foreach (Control control in SyntheticDpi.Descendants(scroll).Where(c => c.Visible &&
                        c is Button or CheckBox or TextBox or NumericUpDown or ListView or DataGridView))
                    {
                        scroll.ScrollControlIntoView(control);
                        control.Select();
                        SyntheticDpi.Pump();
                        Rectangle bounds = control.RectangleToScreen(control.ClientRectangle);
                        Rectangle viewport = scroll.RectangleToScreen(scroll.ClientRectangle);
                        if (!viewport.Contains(bounds) || bounds.Width < 12 || bounds.Height < 10)
                            issues.Add($"{control.GetType().Name} {control.AccessibleName ?? control.Text}: not reachable {bounds} inside {viewport}");
                        for (Control? parent = control.Parent; parent is not null && parent != scroll; parent = parent.Parent)
                            if (!parent.RectangleToScreen(parent.ClientRectangle).Contains(bounds))
                                issues.Add($"{control.GetType().Name} clipped by {parent.GetType().Name}");
                        if (control is Button or CheckBox)
                        {
                            Size preferred = control.GetPreferredSize(Size.Empty);
                            if (control.Width + 2 < preferred.Width || control.Height + 2 < preferred.Height)
                                issues.Add($"{control.GetType().Name} {control.Text}: caption {control.Size} preferred {preferred}");
                        }
                    }
                    foreach (Label label in SyntheticDpi.Descendants(scroll).OfType<Label>().Where(c => c.Visible))
                    {
                        Size preferred = label.GetPreferredSize(new Size(Math.Max(1, label.Width), 0));
                        if (label.Height + 2 < preferred.Height)
                            issues.Add($"Label {label.Text}: height {label.Height} preferred {preferred.Height}");
                    }
                    foreach (ListView list in SyntheticDpi.Descendants(scroll).OfType<ListView>())
                    {
                        foreach (int columnIndex in new[] { 0, 2, 3 })
                        {
                            var column = list.Columns[columnIndex];
                            int needed = TextRenderer.MeasureText(column.Text, list.Font).Width;
                            foreach (ListViewItem row in list.Items)
                                needed = Math.Max(needed, TextRenderer.MeasureText(row.SubItems[columnIndex].Text, list.Font).Width);
                            needed += ResponsiveWindowLayout.ScaleLogical(6, dpi);
                            if (column.Width < needed) issues.Add($"List column '{column.Text}' clipped: {column.Width} needs {needed}");
                        }
                    }
                    foreach (DataGridView grid in SyntheticDpi.Descendants(scroll).OfType<DataGridView>())
                    {
                        if (factory.Name == "file-batch")
                        {
                            var details = SyntheticDpi.Descendants(scroll).OfType<TextBox>().Single();
                            foreach (int row in new[] { 1, 0 })
                            {
                                grid.CurrentCell = grid.Rows[row].Cells[2];
                                SyntheticDpi.Pump();
                                string destination = row == 1 ? "/tmp/Images & Files.zip" : items[0].DestinationPath!;
                                if (!details.Text.Contains(destination, StringComparison.Ordinal))
                                    issues.Add($"Selection for row {row} did not update the destination");
                            }
                        }
                        if (grid.Controls.OfType<HScrollBar>().Any(c => c.Visible))
                            issues.Add($"Grid needs horizontal scrolling at {grid.ClientSize}");
                        int textHeight = TextRenderer.MeasureText("类型", grid.ColumnHeadersDefaultCellStyle.Font ?? grid.Font).Height;
                        if (grid.ColumnHeadersHeight < textHeight + 4)
                            issues.Add($"Grid header clipped: {grid.ColumnHeadersHeight} needs {textHeight + 4}");
                    }
                    if (SyntheticDpi.Descendants(form).Where(c => c.Visible).Any(c => c.DeviceDpi != dpi))
                        issues.Add("Visible descendants do not share the requested managed DPI");
                    int idleLayouts = 0;
                    LayoutEventHandler counted = (_, _) => idleLayouts++;
                    scroll.Layout += counted;
                    SyntheticDpi.Pump();
                    scroll.Layout -= counted;
                    if (idleLayouts > 3) issues.Add($"Layout did not settle: {idleLayouts}");
                    Capture("-scrolled");
                    cases.Add(new { dialog = factory.Name, dpi, nativeDpi = SyntheticDpi.NativeDpi(form),
                        transition, form.ClientSize, form.Font.SizeInPoints, idleLayouts, issues,
                        listColumns = SyntheticDpi.Descendants(form).OfType<ListView>().Select(list =>
                            list.Columns.Cast<ColumnHeader>().Select(column => new { column.Text, column.Width }).ToArray()).ToArray(),
                        gridColumns = SyntheticDpi.Descendants(form).OfType<DataGridView>().Select(grid =>
                            grid.Columns.Cast<DataGridViewColumn>().Select(column => new { column.HeaderText, column.Width, column.MinimumWidth }).ToArray()).ToArray() });
                    failures.AddRange(issues.Select(issue => stem + ": " + issue));
                    Console.WriteLine($"{factory.Name} {dpi} DPI {logicalSize.Width}: {issues.Count} findings");
                }
            }
            if (factory.Name == "file-tasks")
            {
                var list = SyntheticDpi.Descendants(form).OfType<ListView>().Single();
                // Resize a full-width column, then cross the compact breakpoint.
                // At 460px the file name intentionally fills the remaining space.
                form.ClientSize = new Size(1080, 560);
                SyntheticDpi.Pump();
                list.Columns[1].Width = 900;
                SyntheticDpi.Apply(form, 240);
                form.ClientSize = new Size(2350, 720);
                SyntheticDpi.Pump();
                int enlarged = list.Columns[1].Width;
                form.ClientSize = new Size(1100, 720);
                SyntheticDpi.Pump();
                bool compact = list.Columns[1].Width < enlarged && list.Columns[0].Width > 0;
                SyntheticDpi.Apply(form, 96);
                form.ClientSize = new Size(1080, 560);
                SyntheticDpi.Pump();
                bool preserved = enlarged == 2250 && compact && list.Columns[1].Width == 900;
                cases.Add(new { dialog = factory.Name, userResizedColumnRoundTrip = true, enlarged, compact,
                    restored = list.Columns[1].Width, passed = preserved });
                if (!preserved) failures.Add("Task column manual width was lost or accumulated rounding across DPI changes");
            }
            form.Close();
            SyntheticDpi.Pump();
        }
        Program.Save(Path.Combine(output, "dialog-dpi.json"), new {
            passed = failures.Count == 0,
            scope = "Actual product dialogs on a private station. Synthetic managed DPI transitions; native monitor DPI unchanged. Not physical monitor certification.",
            failures, cases
        });
        if (failures.Count > 0) throw new InvalidOperationException($"DPI dialog audit: {failures.Count} findings; see dialog-dpi.json");
    }
}
