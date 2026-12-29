from __future__ import annotations

import queue
import gc
import tempfile
import os
import re
import shutil
import subprocess
import sys
import unittest
from pathlib import Path
from types import SimpleNamespace
from unittest import mock


LINUX_SCRIPTS = Path(__file__).resolve().parents[1] / "scripts" / "linux"
sys.path.insert(0, str(LINUX_SCRIPTS))

import remotedesk_linux_app as app  # noqa: E402


class LinuxAdaptiveLayoutTests(unittest.TestCase):
    def test_preferred_window_is_centered_when_it_fits(self) -> None:
        geometry = app.calculate_adaptive_window_geometry(
            (0, 0, 1920, 1080),
            (1180, 760),
            (640, 480),
        )

        self.assertEqual((1180, 760), (geometry.width, geometry.height))
        self.assertEqual((370, 160), (geometry.x, geometry.y))
        self.assertEqual((640, 480), (geometry.minimum_width, geometry.minimum_height))

    def test_small_screen_clamps_size_minimum_and_margin(self) -> None:
        geometry = app.calculate_adaptive_window_geometry(
            (0, 0, 800, 600),
            (1180, 760),
            (920, 640),
        )

        self.assertEqual((752, 552), (geometry.width, geometry.height))
        self.assertEqual((752, 552), (geometry.minimum_width, geometry.minimum_height))
        self.assertEqual((24, 24), (geometry.x, geometry.y))

    def test_owner_centering_is_clamped_on_negative_origin_display(self) -> None:
        geometry = app.calculate_adaptive_window_geometry(
            (-1280, 0, 1280, 1024),
            (960, 560),
            (480, 300),
            anchor_bounds=(-1400, 800, 400, 300),
        )

        self.assertEqual(-1256, geometry.x)
        self.assertEqual(440, geometry.y)
        self.assertEqual("960x560+-1256+440", geometry.to_tk_geometry())

    def test_tiny_virtual_screen_still_produces_positive_bounds(self) -> None:
        geometry = app.calculate_adaptive_window_geometry(
            (10, 20, 1, 1),
            (1180, 760),
            (640, 480),
        )

        self.assertEqual((1, 1, 10, 20), (geometry.width, geometry.height, geometry.x, geometry.y))
        self.assertEqual((1, 1), (geometry.minimum_width, geometry.minimum_height))

    def test_panel_and_window_decorations_fit_together_at_high_dpi(self) -> None:
        monitor = (0, 0, 480, 360)
        area = app.monitor_workarea(monitor, (0, 30, 480, 304))
        frame = (2, 2, 42, 4)
        window = app.calculate_adaptive_window_geometry(area, (2360, 1520), (1280, 960),
                                                        margin=48, frame_extents=frame)
        self.assertEqual((20, 42, 436, 234), (window.x, window.y, window.width, window.height))
        self.assertEqual((window.width, window.height), (window.minimum_width, window.minimum_height))
        self.assertEqual(12, area[1] + area[3] - (window.y + window.height + frame[2] + frame[3]))

    def test_desktop_work_area_intersects_the_selected_monitor(self) -> None:
        left = (-1280, 0, 1280, 1024)
        right = (0, 192, 1920, 1080)
        area = (-1280, 40, 3200, 1192)
        self.assertEqual((-1280, 40, 1280, 984), app.monitor_workarea(left, area))
        self.assertEqual((0, 192, 1920, 1040), app.monitor_workarea(right, area))
        self.assertEqual(left, app.monitor_workarea(left, right))

    def test_wslg_translated_workareas_match_the_current_monitor_and_latest_update(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory) / "weston.log"
            path.write_bytes(b"Translated workarea:(0,0)-(2160,3840) at rdp-16:(0,0)-(2160,3840)\n"
                             b"Translated workarea:(0,0)-(2160,3768) at rdp-16:(0,0)-(2160,3840)\n"
                             b"Translated workarea:(2160,1164)-(6000,3252) at rdp-0:(2160,1164)-(6000,3324)\n"
                             b"Translated workarea:(-1,0)-(2160,3840) at rdp-16:(0,0)-(2160,3840)\n")
            stat = path.stat()
            self.assertEqual({
                (0, 0, 2160, 3840): (0, 0, 2160, 3768),
                (2160, 1164, 3840, 2160): (2160, 1164, 3840, 2088),
            }, app._read_wslg_workareas(path, stat.st_mtime_ns, stat.st_size))

    def test_viewer_conversion_target_tracks_window_and_caps_extremes(self) -> None:
        self.assertIsNone(app.normalize_viewer_display_size(1, 1))
        self.assertEqual((640, 360), app.normalize_viewer_display_size(640, 360))
        self.assertEqual((3840, 2160), app.normalize_viewer_display_size(8000, 5000))

        connection = app.ViewerConnection("127.0.0.1", 56565, "test", queue.Queue(), 1)
        connection.set_display_size(640, 360)
        connection.set_display_size(1, 1)
        self.assertEqual((640, 360), connection.display_size)
        self.assertFalse(connection.display_active)

    def test_tk_scale_is_normalized_against_96_dpi(self) -> None:
        self.assertAlmostEqual(1.0, app.normalize_tk_ui_scale(96.0 / 72.0))
        self.assertAlmostEqual(2.0, app.normalize_tk_ui_scale(192.0 / 72.0))
        self.assertEqual(1.0, app.normalize_tk_ui_scale(float("nan")))
        self.assertEqual(3.0, app.normalize_tk_ui_scale(10.0))

    def test_viewer_image_fits_and_can_expand_with_window(self) -> None:
        self.assertEqual((800, 450), app.calculate_fitted_image_size(1920, 1080, 800, 600))
        self.assertEqual((1920, 1080), app.calculate_fitted_image_size(960, 540, 1920, 1080))
        self.assertEqual((338, 600), app.calculate_fitted_image_size(1080, 1920, 800, 600))

    def test_xrandr_monitors_are_parsed_and_selected_by_anchor(self) -> None:
        monitors = app.parse_xrandr_monitor_bounds(
            "Monitors: 2\n"
            " 0: +*eDP-1 1920/309x1080/174+0+0 eDP-1\n"
            " 1: +HDMI-1 1280/300x1024/220+-1280+0 HDMI-1\n"
        )

        self.assertEqual([(0, 0, 1920, 1080), (-1280, 0, 1280, 1024)], monitors)
        self.assertEqual((-1280, 0, 1280, 1024), app.choose_monitor_bounds(monitors, -400, 500))
        self.assertEqual((0, 0, 1920, 1080), app.choose_monitor_bounds(monitors, 2500, 500))

    def test_remote_edges_remain_clickable_when_image_is_downscaled(self) -> None:
        ui = app.RemoteDeskLinuxApp.__new__(app.RemoteDeskLinuxApp)
        ui.last_photo = object()
        ui.native_presenter_active = False
        ui.frame_label = mock.Mock()
        for remote in ((1920, 1080), (3840, 2160), (1080, 2400)):
            for displayed in ((640, 360), (320, 240), (1, 1)):
                ui.remote_width, ui.remote_height = remote
                ui.display_width, ui.display_height = displayed
                ui.frame_label.winfo_width.return_value = displayed[0] + 40
                ui.frame_label.winfo_height.return_value = displayed[1] + 60
                self.assertEqual((0, 0), ui._pointer_event_to_remote(SimpleNamespace(x=20, y=30)))
                expected = (remote[0] - 1, remote[1] - 1) if displayed != (1, 1) else (0, 0)
                self.assertEqual(expected, ui._pointer_event_to_remote(
                    SimpleNamespace(x=20 + displayed[0] - 1, y=30 + displayed[1] - 1)))
                self.assertIsNone(ui._pointer_event_to_remote(SimpleNamespace(x=19, y=30)))


@unittest.skipUnless(os.environ.get("REMOTEDESK_RUN_TK_TESTS") == "1",
                     "Set REMOTEDESK_RUN_TK_TESTS=1 on an owned display")
class RealTkAdaptiveLayoutTests(unittest.TestCase):
    def setUp(self):
        self.root = app.tk.Tk()
        self.root.geometry("640x400")
        self.addCleanup(self.cleanup_tk)
        self.ui = app.RemoteDeskLinuxApp.__new__(app.RemoteDeskLinuxApp)
        self.ui.root = self.root
        self.ui._configure_style()

    def cleanup_tk(self):
        try:
            self.root.destroy()
        except app.tk.TclError:
            pass  # The full application closes its own root.
        self.ui = self.root = None
        # The next test starts worker threads. Collect this test's destroyed
        # interpreter/callback cycles on its owning thread before they start.
        gc.collect()

    @unittest.skipUnless(os.environ.get("REMOTEDESK_ISOLATED_XVFB") == "1"
                         and shutil.which("xprop") and shutil.which("xwininfo"), "requires an owned X11 display")
    def test_frame_extents_are_read_from_the_actual_tk_wrapper(self):
        self.root.update()
        tree = subprocess.check_output(["xwininfo", "-id", str(self.root.winfo_id()), "-tree"], text=True,
                                       env=dict(os.environ, LC_ALL="C"))
        wrapper = re.search(r"Parent window id: (0x[0-9a-fA-F]+)", tree).group(1)
        subprocess.run(["xprop", "-id", wrapper, "-f", "_NET_FRAME_EXTENTS", "32c",
                        "-set", "_NET_FRAME_EXTENTS", "3, 6, 13, 4"], check=True)
        self.assertEqual((3, 6, 13, 4), app.x11_window_constraints(self.root)[1])

    def test_tab_scrolls_to_overflowing_inputs_and_tracks_new_rows(self):
        notebook = app.ttk.Notebook(self.root)
        notebook.pack(fill=app.tk.BOTH, expand=True)
        content = self.ui._create_scrollable_tab(notebook, "Layout test")
        app.ttk.Label(content, text="Test").pack()
        self.root.update()
        canvas = content.master
        initial_height = content.winfo_height()
        # Add controls after first layout; the viewport itself is unchanged.
        for index in range(15):
            app.ttk.Entry(content, width=140).pack(pady=4)
        last = content.winfo_children()[-1]
        self.root.update()
        self.assertGreater(content.winfo_height(), initial_height)
        self.assertGreater(content.winfo_width(), canvas.winfo_width())
        last.event_generate("<FocusIn>")
        self.root.update()
        self.assertGreater(canvas.yview()[0], 0)
        self.assertGreaterEqual(last.winfo_rooty(), canvas.winfo_rooty())
        self.assertLessEqual(last.winfo_rooty() + last.winfo_height(),
                             canvas.winfo_rooty() + canvas.winfo_height())
        content.destroy()
        self.root.update()  # Also verifies pending callbacks are detached.

    def test_main_pages_fit_narrow_viewports_at_large_font_scale(self):
        with tempfile.TemporaryDirectory() as directory, \
                mock.patch.dict(os.environ, {"XDG_CONFIG_HOME": directory}), \
                mock.patch.object(app.DevicePanel, "scan"):
            self.root.tk.call("tk", "scaling", 192 / 72)
            ui = app.RemoteDeskLinuxApp(self.root)
            try:
                self.root.minsize(1, 1)
                for width in (1180, 800, 640, 800, 1180):
                    self.root.geometry(f"{width}x600")
                    for page in range(3):
                        ui.main_notebook.select(page)
                        self.root.update()
                        tab = ui.main_notebook.nametowidget(ui.main_notebook.select())
                        canvas = next(c for c in tab.winfo_children() if isinstance(c, app.tk.Canvas))
                        with self.subTest(width=width, page=page):
                            self.assertEqual((0.0, 1.0), canvas.xview())
                self.assertGreater(app.ttk.Style(self.root).lookup("Treeview", "rowheight"), 20)
            finally:
                ui.close()

    def test_mouse_wheel_scrolls_device_rows_before_outer_page(self):
        notebook = app.ttk.Notebook(self.root)
        notebook.pack(fill=app.tk.BOTH, expand=True)
        content = self.ui._create_scrollable_tab(notebook, "Device scrolling")
        tree = self.ui._device_table(content, height=4)
        for index in range(40):
            tree.insert("", app.tk.END, text=f"Device {index}")
        for index in range(20):
            app.ttk.Label(content, text=f"Additional field {index}").pack(pady=4)
        self.root.update()
        canvas = content.master
        original_page = canvas.yview()

        for sequence, options in (("<Button-5>", {}), ("<MouseWheel>", {"delta": -120})):
            tree.yview_moveto(0)
            tree.event_generate(sequence, **options)
            self.root.update()
            self.assertGreater(tree.yview()[0], 0)
            self.assertEqual(original_page, canvas.yview())

        tree.yview_moveto(1)
        tree.event_generate("<Button-5>")
        self.root.update()
        self.assertGreater(canvas.yview()[0], original_page[0])

    def test_mouse_wheel_scrolls_host_log_before_outer_page(self):
        notebook = app.ttk.Notebook(self.root)
        notebook.pack(fill=app.tk.BOTH, expand=True)
        content = self.ui._create_scrollable_tab(notebook, "Log scrolling")
        log = app.tk.Text(content, height=4, width=20)
        log.pack(fill=app.tk.X)
        log.insert("1.0", "\n".join(f"Log line {index}" for index in range(40)))
        for index in range(20):
            app.ttk.Label(content, text=f"Additional field {index}").pack(pady=4)
        self.root.update()
        canvas = content.master
        original_page = canvas.yview()

        for sequence, options in (("<Button-5>", {}), ("<MouseWheel>", {"delta": -120})):
            log.yview_moveto(0)
            log.event_generate(sequence, **options)
            self.root.update()
            self.assertGreater(log.yview()[0], 0)
            self.assertEqual(original_page, canvas.yview())

        log.yview_moveto(0)
        canvas.yview_moveto(1)
        original_page = canvas.yview()
        log.event_generate("<Button-4>")
        self.root.update()
        self.assertLess(canvas.yview()[0], original_page[0])

    def test_wrapped_actions_keep_callbacks_and_fit_after_repeated_resize(self):
        panel = app.ttk.Frame(self.root)
        panel.pack(fill=app.tk.X)
        hits = []
        buttons = [app.ttk.Button(panel, text="按钮" * n, command=lambda n=n: hits.append(n)) for n in (2, 5, 3, 4)]
        for button in buttons:
            button.pack(side=app.tk.LEFT)
        app.RemoteDeskLinuxApp._wrap_action_buttons(panel, buttons)
        for width in (700, 320, 460, 700, 320):
            self.root.geometry(f"{width}x400")
            self.root.update()
            for button in buttons:
                self.assertGreaterEqual(button.winfo_x(), 0)
                self.assertLessEqual(button.winfo_x() + button.winfo_width(), panel.winfo_width())
                button.invoke()
        self.assertEqual([2, 5, 3, 4] * 5, hits)

    def test_narrow_main_tabs_show_whole_labels_and_restore_them_after_resize(self):
        notebook = app.ttk.Notebook(self.root)
        notebook.pack(fill="both", expand=True)
        labels = ("本机被控", "IP 直连", "公网中继")
        for label in labels:
            notebook.add(app.ttk.Frame(notebook), text=label)
        self.ui._fit_main_tabs(notebook)
        font = app.tkfont.Font(root=self.root, font=app.ttk.Style(self.root).lookup("TNotebook.Tab", "font"))
        for width in (900, sum(font.measure(label) for label in labels) + 24, 900):
            self.root.geometry(f"{width}x300")
            self.root.update()
            expected = labels if width == 900 else ("被控", "直连", "中继")
            self.assertEqual(expected, tuple(notebook.tab(tab, "text") for tab in notebook.tabs()))
            tab_pixels = [0, 0, 0]
            for x in range(notebook.winfo_width()):
                try:
                    tab_pixels[notebook.index(f"@{x},10")] += 1
                except app.tk.TclError:
                    pass
            for pixels, label in zip(tab_pixels, expected):
                self.assertGreaterEqual(pixels, font.measure(label))

    def test_viewer_reserves_clickable_controls_before_large_image(self):
        self.ui.viewer_window = None
        self.ui.window_icon = None
        self.ui.viewer = None
        self.ui.native_presenter_active = False
        self.ui.last_photo = None
        self.ui.text_input = app.tk.StringVar(self.root)
        self.ui._viewer_frame_focus_out = mock.Mock()
        with mock.patch.object(app, "apply_adaptive_window_geometry"):
            self.ui._open_viewer_window("layout-test.invalid", 56565)
        viewer = self.ui.viewer_window
        for scaling in (96 / 72, 144 / 72, 192 / 72):
            self.root.tk.call("tk", "scaling", scaling)
            for width, height in ((1280, 800), (640, 480), (480, 360), (800, 600)):
                viewer.geometry(f"{width}x{height}")
                image = app.tk.PhotoImage(master=viewer, width=1920, height=1080)
                # Keep the image's large requested size for the layout check.
                self.ui.frame_label.configure(image=image, text="")
                self.root.update()
                footer = self.ui.viewer_window_status.master
                self.assertGreaterEqual(self.ui.frame_label.winfo_height(), height * .35)
                more = next(control for parent in footer.winfo_children() for control in parent.winfo_children()
                            if isinstance(control, app.ttk.Menubutton) and control.cget("text") == "更多操作")
                menu = more.nametowidget(more.cget("menu"))
                self.root.tk.call(menu.cget("postcommand"))
                menu_labels = {menu.entrycget(index, "label") for index in range(menu.index(app.tk.END) + 1)
                               if menu.type(index) == "command"}
                self.assertLessEqual(self.ui.viewer_window_status.winfo_rooty() + self.ui.viewer_window_status.winfo_height(),
                                     viewer.winfo_rooty() + viewer.winfo_height())
                for parent in (footer, *footer.winfo_children()):
                    if parent is self.ui.viewer_target_bar:
                        continue  # Deliberately hidden until multiple targets are advertised.
                    if parent is self.ui.viewer_android_bar:
                        # A desktop peer must not expose phone-only commands.
                        self.assertFalse(parent.winfo_ismapped())
                        self.assertTrue(all(not b.winfo_ismapped() for b in self.ui.viewer_android_buttons))
                        continue
                    for control in parent.winfo_children():
                        if isinstance(control, (app.ttk.Button, app.ttk.Entry)):
                            if not control.winfo_ismapped():
                                self.assertTrue(more.winfo_ismapped())
                                self.assertIsInstance(control, app.ttk.Button)
                                self.assertIn(control.cget("text"), menu_labels)
                                continue
                            self.assertGreaterEqual(control.winfo_rootx(), viewer.winfo_rootx())
                            self.assertLessEqual(control.winfo_rootx() + control.winfo_width(), viewer.winfo_rootx() + viewer.winfo_width())
                            self.assertLessEqual(control.winfo_rooty() + control.winfo_height(), viewer.winfo_rooty() + viewer.winfo_height())
                            self.assertIs(control, viewer.winfo_containing(control.winfo_rootx() + control.winfo_width() // 2,
                                                                         control.winfo_rooty() + control.winfo_height() // 2))

    def test_phone_navigation_is_clickable_and_tracks_read_only_state(self):
        self.ui.viewer_window = None
        self.ui.window_icon = None
        self.ui.viewer = SimpleNamespace(remote_device_info={"platform": "Android"},
                                        remote_capabilities=app.CAPABILITY_INPUT_CONTROL,
                                        set_display_size=mock.Mock())
        self.ui.native_presenter_active = False
        self.ui.last_photo = None
        self.ui.text_input = app.tk.StringVar(self.root)
        self.ui._viewer_frame_focus_out = mock.Mock()
        self.ui._send_android_navigation = mock.Mock()
        with mock.patch.object(app, "apply_adaptive_window_geometry"):
            self.ui._open_viewer_window("phone.test", 56565)
        viewer = self.ui.viewer_window
        for width, height in ((1280, 800), (640, 480), (480, 360), (800, 600)):
            viewer.geometry(f"{width}x{height}")
            self.root.update()
            for button in self.ui.viewer_android_buttons:
                with self.subTest(width=width, button=button.cget("text")):
                    self.assertTrue(button.winfo_ismapped())
                    self.assertLessEqual(button.winfo_rootx() + button.winfo_width(), viewer.winfo_rootx() + viewer.winfo_width())
                    self.assertIs(button, viewer.winfo_containing(button.winfo_rootx() + button.winfo_width() // 2,
                                                                  button.winfo_rooty() + button.winfo_height() // 2))
                    button.invoke()
        self.assertEqual([mock.call(key) for _ in range(4) for key in (0x1B, 0x24, 0x7B)],
                         self.ui._send_android_navigation.call_args_list)
        self.ui.viewer.remote_capabilities = 0
        self.ui._update_viewer_android_navigation()
        for button in self.ui.viewer_android_buttons:
            self.assertTrue(button.instate(["disabled"]))
            button.invoke()
        self.assertEqual(12, self.ui._send_android_navigation.call_count)
        self.ui.viewer.remote_device_info = {"platform": "Windows"}
        self.ui._update_viewer_android_navigation()
        self.root.update()
        self.assertFalse(self.ui.viewer_android_bar.winfo_ismapped())

    def test_paused_composers_keep_draft_and_resume_without_sending(self):
        with tempfile.TemporaryDirectory() as profile, mock.patch.dict(os.environ, {"XDG_CONFIG_HOME": profile}), \
                mock.patch.object(app.DevicePanel, "scan"):
            ui = app.RemoteDeskLinuxApp(self.root)
            try:
                self.assertTrue(ui.main_text_controls[1].instate(["disabled"]))
                owner = app.ViewerConnection("127.0.0.1", 1, "fixture", ui.events, 1)
                ui.viewer = owner
                owner.remote_device_info = {"platform": "Linux"}
                owner.remote_capabilities = app.CAPABILITY_INPUT_CONTROL | app.CAPABILITY_CLIPBOARD_TEXT
                owner.send_text = mock.Mock(return_value=2)
                ui._open_viewer_window("owned.invalid", 1)
                ui.text_input.set("草稿")
                ui._toggle_viewer_read_only()
                ui._set_viewer_status("H.264 · 30 FPS")
                for entry, action, _ in (ui.main_text_controls, ui.window_text_controls):
                    self.assertTrue(entry.instate(["disabled"]))
                    self.assertIn("仅观看", entry.get())
                    self.assertEqual("恢复输入", action.cget("text"))
                self.assertEqual("草稿", ui.text_input.get())
                more = next(child for child in ui.viewer_target_controls_anchor.winfo_children()
                            if isinstance(child, app.ttk.Menubutton) and child.cget("text") == "更多操作")
                menu = more.nametowidget(more.cget("menu"))
                self.root.tk.call(menu.cget("postcommand"))
                states = {menu.entrycget(i, "label"): menu.entrycget(i, "state")
                          for i in range(menu.index("end") + 1) if menu.type(i) == "command"}
                self.assertEqual("disabled", states["发送本机剪贴板"])
                self.assertEqual("disabled", states["粘贴到远端"])
                self.assertEqual("normal", states["取回远端剪贴板"])
                ui.send_viewer_text()
                ui.window_text_controls[1].invoke()
                owner.send_text.assert_not_called()
                self.assertFalse(owner.read_only)
                for entry, action, _ in (ui.main_text_controls, ui.window_text_controls):
                    self.assertFalse(entry.instate(["disabled"]))
                    self.assertEqual("草稿", entry.get())
                    self.assertEqual("发送文本", action.cget("text"))
                ui.main_text_controls[1].invoke()
                owner.send_text.assert_called_once_with("草稿")
                owner.remote_capabilities = 0
                ui._set_viewer_file_action_state(False)
                ui.send_viewer_text()
                owner.send_text.assert_called_once()
                self.assertTrue(ui.window_text_controls[1].instate(["disabled"]))
                self.assertEqual("远端未开放输入", ui.window_text_controls[0].get())
            finally:
                ui.viewer = None
                ui.close()

    def test_display_menu_scales_surface_and_keeps_pointer_aligned(self):
        ui = self.ui
        ui.viewer_window = ui.viewer = ui.window_icon = ui.last_photo = None
        ui.native_presenter_active = False
        ui.text_input = app.tk.StringVar(self.root)
        ui._viewer_frame_focus_out = mock.Mock()
        with mock.patch.object(app, "apply_adaptive_window_geometry"):
            ui._open_viewer_window("owned-layout.invalid", 56565)
        ui.viewer_window.geometry("1100x700")
        self.root.update()
        ui.last_frame_status_update = float("inf")
        ui._show_native_frame(320, 180, 0, "fixture")
        self.assertGreater(ui.display_width, 320)
        controls = ui.viewer_target_controls_anchor
        display = next(button for button in controls.winfo_children()
                       if isinstance(button, app.ttk.Menubutton) and button.cget("text") == "画面")
        menu = display.nametowidget(display.cget("menu"))
        for mode, expected_width in ((1, 320), (0, None), (1, 320)):
            menu.invoke(mode)
            self.root.update()
            if expected_width:
                self.assertEqual((320, 180), (ui.frame_label.winfo_width(), ui.frame_label.winfo_height()))
            else:
                self.assertGreater(ui.display_width, 320)
            self.assertEqual((160, 90), ui._pointer_event_to_remote(SimpleNamespace(
                x=ui.frame_label.winfo_width() // 2, y=ui.frame_label.winfo_height() // 2)))
        ui._show_native_frame(640, 360, 0, "fixture")
        self.root.update()
        self.assertEqual(640, ui.frame_label.winfo_width())

    def test_drag_release_outside_image_balances_only_the_pressed_button(self):
        ui = self.ui
        ui.viewer_window = ui.viewer = ui.window_icon = ui.last_photo = None
        ui.native_presenter_active = False
        ui.text_input = app.tk.StringVar(self.root)
        ui.viewer_pressed_keys = app.ViewerPressedKeyState()
        ui.last_motion_sent = 0
        ui.last_frame_status_update = float("inf")
        with mock.patch.object(app, "apply_adaptive_window_geometry"):
            ui._open_viewer_window("owned-layout.invalid", 56565)
        ui.viewer_window.geometry("800x600")
        self.root.update()
        ui._show_native_frame(360, 720, 0, "fixture")
        ui.viewer = mock.Mock(remote_capabilities=app.CAPABILITY_INPUT_CONTROL)
        label = ui.frame_label
        x, y = label.winfo_width() // 2, label.winfo_height() // 2
        self.assertIsNone(ui._pointer_event_to_remote(SimpleNamespace(x=0, y=y)))
        label.event_generate("<ButtonPress-1>", x=x, y=y)
        label.event_generate("<Motion>", x=x + 20, y=y)
        label.event_generate("<ButtonRelease-3>", x=0, y=y)
        self.assertEqual(1, ui.viewer_pressed_keys.mouse_button_count)
        label.event_generate("<ButtonRelease-1>", x=0, y=y)
        self.assertEqual(0, ui.viewer_pressed_keys.mouse_button_count)
        label.event_generate("<ButtonPress-1>", x=0, y=y)
        label.event_generate("<ButtonRelease-1>", x=x, y=y)
        sent = ui.viewer.send_input.call_args_list
        self.assertEqual([app.INPUT_MOUSE_DOWN, app.INPUT_MOUSE_MOVE, app.INPUT_MOUSE_UP],
                         [call.args[0] for call in sent])
        self.assertEqual(app.MOUSE_LEFT, sent[-1].kwargs["button"])
        for axis in ("x", "y"):
            self.assertEqual(sent[1].kwargs[axis], sent[-1].kwargs[axis])

    def test_viewer_overflow_menu_preserves_actions_and_disabled_state(self):
        self.root.tk.call("tk", "scaling", 192 / 72)
        self.ui._configure_style()
        self.ui.viewer_window = None
        self.ui.window_icon = None
        self.ui.viewer = None
        self.ui.native_presenter_active = False
        self.ui.last_photo = None
        self.ui.text_input = app.tk.StringVar(self.root)
        self.ui._viewer_frame_focus_out = mock.Mock()
        with mock.patch.object(app, "apply_adaptive_window_geometry"):
            self.ui._open_viewer_window("owned-layout.invalid", 56565)
        window = self.ui.viewer_window
        window.geometry("640x480")
        self.root.update()
        footer = self.ui.viewer_window_status.master
        more = next(control for parent in footer.winfo_children() for control in parent.winfo_children()
                    if isinstance(control, app.ttk.Menubutton) and control.cget("text") == "更多操作")
        self.assertTrue(more.winfo_ismapped())
        menu = more.nametowidget(more.cget("menu"))
        sent = []
        self.ui.viewer_window_send_file_button.configure(command=lambda: sent.append("file"))
        for enabled in (False, True, False):
            self.ui.viewer_window_send_file_button.configure(state=app.tk.NORMAL if enabled else app.tk.DISABLED)
            menu.post(more.winfo_rootx(), more.winfo_rooty() + more.winfo_height())
            self.root.update()
            index = next(index for index in range(menu.index(app.tk.END) + 1)
                         if menu.type(index) == "command" and menu.entrycget(index, "label") == "发送文件")
            self.assertEqual("normal" if enabled else "disabled", menu.entrycget(index, "state"))
            menu.invoke(index)
            menu.unpost()
        self.assertEqual(["file"], sent)
        self.assertGreaterEqual(self.ui.frame_label.winfo_height(), 240)
        self.ui.viewer_status = mock.Mock()
        full_status = "Decoder fallback\n" + "Owned diagnostic line\n" * 6
        self.ui._set_viewer_status(full_status)
        self.root.update()
        self.assertNotIn("\n", self.ui.viewer_window_status.cget("text"))
        self.assertGreaterEqual(self.ui.frame_label.winfo_height(), 240)
        self.ui._show_viewer_status_details()
        details = next(child for child in window.winfo_children()
                       if isinstance(child, app.tk.Toplevel) and child.title() == "完整连接状态")
        details_text = next(child for child in details.winfo_children() if isinstance(child, app.tk.Text))
        self.assertEqual(full_status, details_text.get("1.0", "end-1c"))
        self.assertEqual("disabled", details_text.cget("state"))
        details.destroy()
        self.ui.viewer_target_selector.configure(values=("Screen 1", "Screen 2"), state="readonly")
        self.ui.viewer_target_bar.pack(fill=app.tk.X, before=self.ui.viewer_target_controls_anchor)
        self.root.update()
        self.assertTrue(self.ui.viewer_target_selector.winfo_ismapped())
        self.assertGreaterEqual(self.ui.frame_label.winfo_height(), 180)
        status = self.ui.viewer_window_status
        self.assertLessEqual(status.winfo_rooty() + status.winfo_height(), window.winfo_rooty() + window.winfo_height())
        self.ui.viewer_target_bar.pack_forget()
        for _ in range(3):
            window.geometry("1900x1000")
            self.root.update()
            self.assertTrue(more.winfo_ismapped())
            self.assertFalse(self.ui.viewer_window_send_file_button.winfo_ismapped())
            window.geometry("640x480")
            self.root.update()
            self.assertTrue(more.winfo_ismapped())
        background_errors = []
        self.root.createcommand("owned_bgerror", background_errors.append)
        self.root.tk.eval("proc bgerror {msg} {owned_bgerror $msg}")
        self.ui.viewer_target_controls_anchor.event_generate("<Configure>", width=620, height=100)
        window.destroy()
        self.root.update()
        self.assertEqual([], background_errors)


if __name__ == "__main__":
    unittest.main()
