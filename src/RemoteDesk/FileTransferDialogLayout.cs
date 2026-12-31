namespace RemoteDesk;

// Keep a useful, expanding file list on large displays while allowing every
// action to be reached on small/high-DPI desktops. A Fill-docked, scrolling
// TableLayoutPanel cannot reliably reveal its own overflow after shrinking.
internal static class FileTransferDialogLayout
{
    internal static void Attach(Form form, TableLayoutPanel content, Control flexibleContent,
        FlowLayoutPanel actions, Button? primary = null)
    {
        // Keep the decision and cancellation controls visible even when the
        // file list and long paths need their own scrollable viewport.
        var scroll = new Panel { Dock = DockStyle.Fill, AutoScroll = true, TabIndex = 0 };
        actions.Dock = DockStyle.Bottom;
        actions.Padding = new Padding(10, 6, 10, 8);
        actions.TabIndex = 1;
        if (!SystemInformation.HighContrast)
        {
            content.BackColor = Color.White;
            content.ForeColor = Color.FromArgb(15, 23, 42);
            actions.BackColor = Color.FromArgb(243, 246, 251);
        }
        foreach (var button in actions.Controls.OfType<Button>())
        {
            button.AutoSize = true;
            button.MinimumSize = new Size(80, 34);
            button.Padding = new Padding(10, 4, 10, 4);
            button.Cursor = Cursors.Hand;
            if (SystemInformation.HighContrast) continue;
            bool accent = button == primary;
            button.FlatStyle = FlatStyle.Flat;
            button.UseVisualStyleBackColor = false;
            button.BackColor = accent ? Color.FromArgb(37, 99, 235) : Color.White;
            button.ForeColor = accent ? Color.White : content.ForeColor;
            button.FlatAppearance.BorderColor = accent ? button.BackColor : Color.FromArgb(193, 207, 225);
            button.FlatAppearance.MouseOverBackColor = accent ? Color.FromArgb(29, 78, 216) : Color.FromArgb(239, 246, 255);
        }
        MainForm.ConfigureWrappingDialogActions(actions);
        content.Dock = DockStyle.Top;
        content.AutoScroll = false;
        content.AutoSize = false;
        scroll.Controls.Add(content);
        form.Controls.Add(scroll);
        form.Controls.Add(actions);
        int logicalMinimum = flexibleContent.MinimumSize.Height;
        bool queued = false;
        bool applying = false;
        bool viewportChanged = false;

        void Reflow()
        {
            queued = false;
            if (scroll.IsDisposed || !scroll.Visible || scroll.ClientSize.Width <= 0) return;
            applying = true;
            try
            {
                // A list with its own scrollbars should fit inside the outer
                // viewport; otherwise Tab can never reveal the whole control.
                int available = Math.Max(1, scroll.ClientSize.Height - flexibleContent.Margin.Vertical);
                var flexibleMinimum = new Size(0, Math.Min(available,
                    ResponsiveWindowLayout.ScaleLogical(logicalMinimum, scroll.DeviceDpi)));
                if (flexibleContent.MinimumSize != flexibleMinimum) flexibleContent.MinimumSize = flexibleMinimum;
                var flexibleMaximum = new Size(0, Math.Max(flexibleMinimum.Height, available - content.Padding.Vertical));
                if (flexibleContent.MaximumSize != flexibleMaximum) flexibleContent.MaximumSize = flexibleMaximum;
                int minimumHeight = content.Padding.Vertical;
                foreach (Control child in content.Controls)
                {
                    if (!child.Visible) continue;
                    int width = Math.Max(1, scroll.ClientSize.Width - content.Padding.Horizontal - child.Margin.Horizontal);
                    int height = child == flexibleContent ? child.MinimumSize.Height
                        : child is FlowLayoutPanel flow ? ResponsiveWindowLayout.MeasureFlowLayout(flow, width).Height
                        : child is TextBox { Multiline: true } || !child.AutoSize ? child.Height
                        : child.GetPreferredSize(new Size(width, 0)).Height;
                    minimumHeight += Math.Max(child.MinimumSize.Height, height) + child.Margin.Vertical;
                }
                int heightToUse = Math.Max(scroll.ClientSize.Height, minimumHeight);
                if (content.Height != heightToUse) content.Height = heightToUse;
                var extent = new Size(0, heightToUse);
                if (scroll.AutoScrollMinSize != extent) scroll.AutoScrollMinSize = extent;
                if (viewportChanged && form.ActiveControl is { } focused && scroll.Contains(focused))
                    scroll.ScrollControlIntoView(focused);
                viewportChanged = false;
            }
            finally { applying = false; }
        }

        void QueueReflow()
        {
            if (queued || applying || !scroll.IsHandleCreated || scroll.IsDisposed) return;
            queued = true;
            scroll.BeginInvoke((Action)Reflow);
        }

        void TrackFocus(Control parent)
        {
            foreach (Control child in parent.Controls)
            {
                child.Enter += (_, _) => scroll.ScrollControlIntoView(child);
                TrackFocus(child);
            }
        }

        scroll.ClientSizeChanged += (_, _) => { viewportChanged = true; QueueReflow(); };
        scroll.HandleCreated += (_, _) => QueueReflow();
        scroll.VisibleChanged += (_, _) => QueueReflow();
        content.Layout += (_, _) => QueueReflow();
        TrackFocus(content);
    }
}
