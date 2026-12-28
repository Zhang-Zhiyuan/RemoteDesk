"""SSH UI integration on an explicitly owned X server; no real host is started."""
import gc
import os
from pathlib import Path
import sys
import tempfile
import unittest
from unittest import mock

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "scripts/linux"))
import remotedesk_linux_app as app
import remotedesk_linux_relay as relay

ID = "01234567-89ab-cdef-0123-456789abcdef"
TOKEN = "isolated-relay-token-" * 3


class CodexSshLoginErrorTests(unittest.TestCase):
    def test_ssh_failure_explains_windows_key_login_only_for_native_windows(self):
        import remotedesk_codex as codex
        for system in ("windows", "linux", "auto"):
            with self.subTest(system=system):
                panel = codex.Panel([sys.executable, "-c", "raise SystemExit(255)"], "owned", system=system)
                try:
                    panel.events()
                    self.assertIn("SSH 连接或登录失败", panel.reason)
                    self.assertEqual(system == "windows", "Windows 用户名" in panel.reason)
                    self.assertEqual(system == "windows", "SSH 公钥" in panel.reason)
                finally:
                    panel.end("test complete")
                    panel.process.wait(timeout=3)
                    panel.process.stdin.close()
                    panel.process.stdout.close()


@unittest.skipUnless(os.environ.get("REMOTEDESK_RUN_TK_TESTS") == "1" and
    os.environ.get("REMOTEDESK_ISOLATED_XVFB") == "1", "requires explicitly owned Xvfb")
class SshUiTests(unittest.TestCase):
    def setUp(self):
        self.temporary = tempfile.TemporaryDirectory()
        self.environment = mock.patch.dict(os.environ, {"XDG_CONFIG_HOME": self.temporary.name})
        self.environment.start()
        self.scan = mock.patch.object(app.DevicePanel, "scan")
        self.scan.start()
        self.root = app.tk.Tk()
        self.errors = []
        self.root.report_callback_exception = lambda *args: self.errors.append(str(args))
        self.ui = app.RemoteDeskLinuxApp(self.root)
        self.ui.relay_options = relay.RelayOptions("127.0.0.1", 12345, TOKEN, "ab" * 32, ID).validate()
        self.ui._save_host_preferences = mock.Mock()
        self.root.update()
        self.addCleanup(self.cleanup)

    def cleanup(self):
        self.ui.host_process = None
        self.ui.close()
        try:
            for after in self.root.tk.call("after", "info"):
                self.root.after_cancel(after)
            self.root.destroy()
        except app.tk.TclError:
            pass
        self.environment.stop()
        self.scan.stop()
        self.temporary.cleanup()
        self.ui = self.root = None
        gc.collect()

    def target(self, services, ssh=True):
        target = dict(deviceId=ID, machineName="Owned target", platform="Linux", busy=False,
                      services=services, sshTunneling=ssh, directAddresses=[], directPort=0)
        self.ui._show_relay_directory([target])
        self.ui.relay_list.selection_set(ID)
        self.ui._select_relay_key()
        self.ui.relay_password.set("owned-device-key")
        return target

    def test_power_setting_follows_host_and_stays_off_when_disabled(self):
        ui = self.ui
        self.assertTrue(ui.host_keep_awake_on_ac.get())
        with mock.patch.object(app.host_power, "is_wsl", return_value=False), \
                mock.patch.object(app.host_power, "HostPower") as guard:
            ui._sync_host_power()
            guard.assert_not_called()
            ui.host_process = mock.Mock()
            ui.host_process.poll.return_value = None
            ui._sync_host_power()
            ui._sync_host_power()
            guard.return_value.start.assert_called_once()
            ui.host_keep_awake_on_ac.set(False)
            ui._toggle_host_power()
            guard.return_value.close.assert_called_once()
            ui._save_host_preferences.assert_called_once()
            ui._sync_host_power()
            guard.return_value.start.assert_called_once()
            ui.host_process = None

    def test_pure_ssh_controls_disable_desktop_and_old_server_disables_ssh(self):
        self.target(["ssh"])
        self.assertEqual("disabled", str(self.ui.relay_connect_button.cget("state")))
        self.assertEqual("normal", str(self.ui.relay_ssh_button.cget("state")))
        self.assertEqual("normal", str(self.ui.relay_ssh_alias_button.cget("state")))
        self.assertEqual("仅 SSH", self.ui.relay_list.item(ID, "values")[1])
        with mock.patch.object(self.ui, "_start_viewer_attempt") as desktop:
            self.ui._connect_relay()
            desktop.assert_not_called()
        self.target(["desktop"], ssh=False)
        self.assertEqual("normal", str(self.ui.relay_connect_button.cget("state")))
        self.assertEqual("disabled", str(self.ui.relay_ssh_button.cget("state")))
        self.assertEqual("disabled", str(self.ui.relay_ssh_alias_button.cget("state")))

    def test_selected_distribution_stopping_keeps_desktop_and_prevents_wrong_ssh_target(self):
        base = self.target(["desktop", "ssh"])
        guest = "b060ccda-3207-4000-802d-ec333445448d"
        device = dict(base, platform="Windows", sshTargets=[dict(id=guest, name="Ubuntu")])
        self.ui._show_relay_directory([device])
        self.ui.ssh_system_picker.current(1)
        self.assertEqual(guest, self.ui._selected_ssh_system(device)["deviceId"])
        self.ui._show_relay_directory([dict(device, sshTargets=[])])
        self.assertIn("已停止", self.ui.ssh_system_picker.get())
        self.assertEqual("disabled", str(self.ui.relay_ssh_button.cget("state")))
        self.assertEqual("disabled", str(self.ui.relay_editor_button.cget("state")))
        self.assertEqual("normal", str(self.ui.relay_connect_button.cget("state")))
        self.ui._show_relay_directory([device])
        self.assertEqual(guest, self.ui._selected_ssh_system(device)["deviceId"])

    def test_windows_key_guidance_follows_the_selected_terminal_and_codex_target(self):
        guest = "b060ccda-3207-4000-802d-ec333445448d"
        device = dict(self.target(["ssh"]), platform="Windows", sshTargets=[dict(id=guest, name="Ubuntu")])
        self.ui._show_relay_directory([device])
        with mock.patch.object(app.ssh_terminal, "editor_alias", return_value=None), \
                mock.patch.object(app.ssh_terminal, "load_login", return_value={"username": "", "identityFile": None}), \
                mock.patch.object(self.ui, "_ask_ssh_login", return_value=None) as login:
            for index in (0, 1, 0):
                self.ui.ssh_system_picker.current(index)
                self.ui._update_relay_device_actions()
                hint = self.ui.ssh_login_hint.cget("text")
                self.assertIn("SSH 公钥", hint)
                self.assertEqual(index == 0, "$env:USERNAME" in hint)
                self.assertEqual(index == 1, "WSL" in hint)
                for codex in (False, True):
                    if codex:
                        self.ui._configure_terminal_ssh_alias(open_codex=True)
                    else:
                        self.ui._open_relay_ssh()
                    login.assert_called_once()
                    self.assertEqual(index == 0, login.call_args.kwargs["windows"])
                    login.reset_mock()

    def test_direct_windows_hint_and_linux_pair_button_follow_the_picker(self):
        def descendants(widget):
            for child in widget.winfo_children():
                yield child
                yield from descendants(child)

        with mock.patch.object(app.ssh_terminal, "direct_history", return_value=[]), \
                mock.patch.object(app.ssh_terminal, "open_key_pairing") as pair:
            for codex in (False, True):
                self.ui._open_direct_ssh(codex_only=codex)
                dialog = self.root.grab_current()
                self.root.update()
                children = list(descendants(dialog))
                picker = next(c for c in children if isinstance(c, app.ttk.Combobox))
                button = next(c for c in children if isinstance(c, app.ttk.Button) and "免密" in c.cget("text"))
                for system in ("Windows", "WSL", "Linux", "Windows"):
                    picker.set(system)
                    picker.event_generate("<<ComboboxSelected>>")
                    self.root.update()
                    labels = " ".join(c.cget("text") for c in children if isinstance(c, app.ttk.Label))
                    self.assertEqual(system == "Windows", "$env:USERNAME" in labels)
                    self.assertEqual(system == "Windows", "SSH 公钥" in labels)
                    self.assertEqual(system == "Windows", button.instate(["disabled"]))
                    if system == "Windows":
                        button.invoke()
                    if system == "WSL":
                        self.assertIn("WSL 映射端口", labels)
                dialog.destroy()
            pair.assert_not_called()
        self.assertEqual([], self.errors)

    def test_header_opens_selected_codex_route_and_rechecks_list(self):
        guest = "b060ccda-3207-4000-802d-ec333445448d"
        target = dict(self.target(["ssh"]), platform="Windows", sshTargets=[dict(id=guest, name="Ubuntu")])
        self.ui._show_relay_directory([target])
        header = next(w for w in self.root.winfo_children() if "remote_codex_sessions" in w.children)
        button = header.children["remote_codex_sessions"]
        for index in range(3):
            self.ui.main_notebook.select(index)
            self.root.update()
            self.assertTrue(button.winfo_ismapped())
        routes = self.root.nametowidget(button.cget("menu"))
        with mock.patch.object(self.ui, "_open_direct_ssh") as open_direct:
            routes.invoke(0)
            open_direct.assert_called_once_with(codex_only=True)
        peers = self.root.nametowidget(routes.entrycget(1, "menu"))
        self.ui._populate_codex_relay_menu(peers)
        self.assertEqual(["Owned target · Windows 原生", "Owned target · WSL · Ubuntu"],
                         [peers.entrycget(i, "label") for i in (0, 1)])
        with mock.patch.object(self.ui, "_configure_terminal_ssh_alias") as open_codex:
            peers.invoke(1)
            open_codex.assert_called_once_with(open_codex=True)
            self.assertEqual(guest, self.ui._selected_ssh_system(target)["deviceId"])
            self.ui._show_relay_directory([])
            peers.invoke(1)
            open_codex.assert_called_once()
            self.assertIn("中继设备已变化", self.ui.relay_status.cget("text"))

    def test_terminal_advanced_actions_are_collapsed_by_default(self):
        self.target(["ssh"])
        self.assertEqual("打开终端", self.ui.relay_ssh_button.cget("text"))
        self.assertFalse(self.ui.relay_ssh_advanced.winfo_manager())
        self.ui.relay_ssh_more_button.invoke()
        self.root.update()
        self.assertEqual("pack", self.ui.relay_ssh_advanced.winfo_manager())

    def test_short_direct_dialog_keeps_actions_accessible_and_enter_uses_focus(self):
        def descendants(widget):
            for child in widget.winfo_children():
                yield child
                yield from descendants(child)

        previous_scale = self.root.tk.call("tk", "scaling")
        self.addCleanup(self.root.tk.call, "tk", "scaling", previous_scale)
        self.root.tk.call("tk", "scaling", 192 / 72)
        self.ui._configure_style()
        self.ui.viewer_host.set("192.0.2.20")
        with mock.patch.object(app.ssh_terminal, "direct_history", return_value=[]), \
                mock.patch.object(app.ssh_terminal, "remember_direct"), \
                mock.patch.object(app.ssh_terminal, "open_direct") as direct, \
                mock.patch.object(app.ssh_terminal, "open_codex") as codex:
            for codex_only, action in ((False, "取消"), (True, "取消"), (False, "用 VS Code 打开"),
                                       (False, "Codex 会话"), (True, "打开 Codex 会话"), (False, "打开终端")):
                with self.subTest(codex_only=codex_only, action=action):
                    self.ui._open_direct_ssh(codex_only=codex_only)
                    dialog = self.root.grab_current()
                    dialog.minsize(1, 1)
                    dialog.geometry("520x390+0+0")
                    self.root.update()
                    buttons = {w.cget("text"): w for w in descendants(dialog) if isinstance(w, app.ttk.Button)}
                    primary = buttons["打开 Codex 会话" if codex_only else "打开终端"]
                    for widget in (primary, buttons["取消"]):
                        self.assertGreaterEqual(widget.winfo_width(), widget.winfo_reqwidth())
                        self.assertLessEqual(widget.winfo_rooty() + widget.winfo_height(),
                                             dialog.winfo_rooty() + dialog.winfo_height())
                    viewport = next(w for w in descendants(dialog) if isinstance(w, app.tk.Canvas))
                    for widget in buttons.values():
                        if widget.master is primary.master:
                            continue
                        widget.focus_force()
                        self.root.update()
                        self.assertGreaterEqual(widget.winfo_rooty(), viewport.winfo_rooty())
                        self.assertLessEqual(widget.winfo_rooty() + widget.winfo_height(),
                                             viewport.winfo_rooty() + viewport.winfo_height())
                    buttons[action].focus_force()
                    self.root.update()
                    buttons[action].event_generate("<Return>")
                    self.root.update()
                    self.assertFalse(dialog.winfo_exists())
                    self.assertEqual(int(action in ("用 VS Code 打开", "打开终端")), direct.call_count)
                    self.assertEqual(int("Codex" in action), codex.call_count)
                    if direct.called:
                        self.assertEqual(action == "用 VS Code 打开", direct.call_args.args[1])
                    direct.reset_mock()
                    codex.reset_mock()
        self.assertEqual([], self.errors)

    def test_relay_alias_and_login_respect_enter_on_cancel(self):
        def press_cancel():
            dialog = self.root.grab_current()
            if not dialog:
                self.root.after(10, press_cancel)
                return
            try:
                cancel = next(b for frame in dialog.winfo_children() for b in frame.winfo_children()
                              if isinstance(b, app.ttk.Button) and b.cget("text") == "取消")
                cancel.focus_force()
                self.root.update()
                cancel.event_generate("<Return>")
            finally:
                if dialog.winfo_exists():
                    self.errors.append("Cancel did not dismiss the dialog")
                    dialog.cancel()
        self.root.after(80, press_cancel)
        self.assertIsNone(self.ui._ask_terminal_alias(initial="owned"))
        self.root.after(80, press_cancel)
        self.assertIsNone(self.ui._ask_ssh_login("owned"))
        self.assertEqual([], self.errors)

    def test_ssh_only_registration_and_desktop_toggle_reuse_connector(self):
        with mock.patch.object(relay, "RelayHostConnector") as factory:
            connector = factory.return_value
            connector.options = self.ui.relay_options
            self.assertTrue(self.ui.host_ssh_enabled.get())
            self.ui.host_password.set("owned-device-key")
            self.ui._toggle_ssh_host()
            self.assertFalse(factory.call_args.kwargs["desktop_enabled"])
            self.assertTrue(factory.call_args.kwargs["ssh_enabled"])
            self.assertIsNone(self.ui.host_process)
            self.ui.host_process = mock.Mock(poll=mock.Mock(return_value=None))
            self.ui.host_running_port = 56789
            self.ui._sync_relay_registration()
            self.assertTrue(connector.configure_services.call_args.kwargs["desktop_enabled"])
            self.ui.host_stopping_generation = 1
            self.ui._sync_relay_registration()
            self.assertFalse(connector.configure_services.call_args.kwargs["desktop_enabled"])
            self.assertTrue(connector.configure_services.call_args.kwargs["ssh_enabled"])
            factory.assert_called_once()
            connector.close.assert_not_called()

    def test_invalid_port_or_empty_device_key_revokes_ssh_immediately(self):
        connector = mock.Mock(options=self.ui.relay_options)
        self.ui.relay_host = connector
        self.ui.host_ssh_enabled.set(True)
        self.ui.host_password.set("owned-device-key")
        self.ui.host_ssh_port.set("not-a-port")
        connector.close.assert_called_once_with(wait=False)
        self.assertIsNone(self.ui.relay_host)

    def test_oversized_utf8_key_revokes_ssh_without_stopping_desktop_and_reports_error(self):
        connector = mock.Mock(options=self.ui.relay_options)
        self.ui.relay_host = connector
        self.ui.host_process = process = mock.Mock(poll=mock.Mock(return_value=None))
        self.ui.host_running_port = 56789
        self.ui.host_ssh_enabled.set(True)
        self.ui.host_password.set("owned-device-key")
        connector.configure_services.reset_mock()
        self.ui.host_password.set("密" * 5500)  # 5500 chars, but 16500 UTF-8 bytes.
        connector.configure_services.assert_called_once_with(desktop_enabled=True, ssh_enabled=False, ssh_port=22, device_key="")
        self.assertIn("过长", self.ui.host_status.cget("text"))
        process.terminate.assert_not_called()
        with mock.patch.object(app.messagebox, "showerror") as error:
            self.ui._toggle_ssh_host()
        self.assertFalse(self.ui.host_ssh_enabled.get())
        self.assertIn("16384", error.call_args.args[1])
        self.assertEqual([], self.errors)

    def test_modal_username_does_not_open_stale_relay_connection(self):
        self.target(["ssh"])
        def cancel_configuration(*args, **kwargs):
            self.ui.relay_options = None
            return "owned", ""
        with mock.patch.object(self.ui, "_ask_ssh_login", side_effect=cancel_configuration), \
                mock.patch.object(app.ssh_terminal, "TerminalSession") as session:
            self.ui._open_relay_ssh()
            session.assert_not_called()

    def test_native_terminal_is_independent_of_view_only_and_window_close(self):
        self.target(["ssh"])
        self.ui.viewer_read_only = True
        desktop = self.ui.viewer = mock.Mock()
        with mock.patch.object(self.ui, "_ask_ssh_login", return_value=("owned", "")), \
                mock.patch.object(app.ssh_terminal, "TerminalSession") as factory:
            self.ui._open_relay_ssh()
            factory.return_value.start.assert_called_once()
            self.assertEqual(1, len(self.ui.ssh_sessions))
            _session, window, label = next(iter(self.ui.ssh_sessions.values()))
            self.root.update()
            window.tk.call(window.protocol("WM_DELETE_WINDOW"))
            factory.return_value.close.assert_not_called()
            self.assertEqual("withdrawn", window.state())
            self.assertIs(self.ui.viewer, desktop)
            desktop.close.assert_not_called()
            self.assertTrue(self.ui.viewer_read_only)
            self.assertEqual(1, len(self.ui.ssh_sessions))
            for widget in window.winfo_children()[0].winfo_children():
                if isinstance(widget, app.ttk.Button) and "断开 SSH" in widget.cget("text"):
                    widget.invoke()
                    break
            factory.return_value.close.assert_called_once()
            self.assertEqual({}, self.ui.ssh_sessions)
            self.assertEqual([], self.errors)
        self.ui.viewer = None

    def test_real_username_dialog_and_host_port_remain_reachable_at_server_dpi(self):
        self.target(["ssh"])
        self.root.geometry("640x480+0+0")
        self.root.minsize(1, 1)
        self.root.update()
        output = os.environ.get("REMOTEDESK_SSH_UI_OUTPUT")
        def descendants(widget):
            for child in widget.winfo_children():
                yield child
                yield from descendants(child)
        port = next(widget for widget in descendants(self.root)
                    if isinstance(widget, app.ttk.Entry) and str(widget.cget("textvariable")) == str(self.ui.host_ssh_port))
        port.event_generate("<FocusIn>")
        self.root.update()
        self.assertGreaterEqual(port.winfo_rootx(), 0)
        self.assertLessEqual(port.winfo_rootx() + port.winfo_width(), self.root.winfo_screenwidth())
        self.assertGreaterEqual(port.winfo_rooty(), 0)
        self.assertLessEqual(port.winfo_rooty() + port.winfo_height(), self.root.winfo_height())
        if output:
            from PIL import ImageGrab
            Path(output).mkdir(parents=True, exist_ok=True)
            ImageGrab.grab(xdisplay=os.environ["DISPLAY"]).save(Path(output) / "host-ssh.png")
        measured = []
        def inspect_and_cancel():
            dialog = next(widget for widget in self.root.winfo_children() if isinstance(widget, app.tk.Toplevel))
            entry = next(widget for widget in descendants(dialog) if isinstance(widget, app.ttk.Entry))
            measured.append((dialog.winfo_width(), dialog.winfo_height(), dialog.winfo_rootx(), dialog.winfo_rooty(),
                             entry.winfo_width(), entry.winfo_reqwidth()))
            if output:
                from PIL import ImageGrab
                ImageGrab.grab(xdisplay=os.environ["DISPLAY"]).save(Path(output) / "ssh-username.png")
            next(widget for widget in descendants(dialog) if isinstance(widget, app.ttk.Button)
                 and widget.cget("text") == "取消").invoke()
        self.root.after(100, inspect_and_cancel)
        self.ui._open_relay_ssh()
        self.assertEqual(1, len(measured))
        width, height, left, top, entry_width, entry_requested = measured[0]
        self.assertGreaterEqual(left, 0)
        self.assertGreaterEqual(top, 0)
        self.assertLessEqual(left + width, self.root.winfo_screenwidth())
        self.assertLessEqual(top + height, self.root.winfo_screenheight())
        self.assertGreaterEqual(entry_width, entry_requested)
        self.assertEqual([], self.errors)

    def test_explicit_settings_can_change_username_and_remember_only_identity_path(self):
        self.target(["ssh"])
        app.ssh_terminal.save_username(self.ui.relay_options, "remembered")
        with mock.patch.object(self.ui, "_ask_ssh_login", return_value=("changed", "/tmp/owned key")) as dialog, \
                mock.patch.object(app.ssh_terminal, "TerminalSession") as factory:
            self.ui._open_relay_ssh(configure=True)
            dialog.assert_called_once_with("remembered", identity_file="", device_key=None, windows=False)
            self.assertEqual("/tmp/owned key", factory.call_args.kwargs["identity_file"])
            self.assertEqual("changed", app.ssh_terminal.load_username(self.ui.relay_options))
            records = Path(self.temporary.name) / "remotedesk/ssh/logins.json"
            self.assertIn("/tmp/owned key", records.read_text())
            self.assertNotIn("owned-device-key", records.read_text())

    def test_one_click_uses_saved_login_and_recalls_existing_session_without_new_connection(self):
        self.target(["ssh"])
        app.ssh_terminal.save_username(self.ui.relay_options, "remembered")
        with mock.patch.object(self.ui, "_ask_ssh_login") as dialog, \
                mock.patch.object(app.ssh_terminal, "TerminalSession") as factory:
            factory.return_value.done.is_set.return_value = False
            factory.return_value.options = self.ui.relay_options
            self.ui._open_relay_ssh()
            dialog.assert_not_called()
            factory.assert_called_once()
            self.assertEqual("remembered", factory.call_args.args[2])
            self.ui._open_relay_ssh()
            factory.assert_called_once()
            factory.return_value.activate.assert_called_once()
            factory.return_value.close.assert_not_called()

    def test_repeated_reconnect_does_not_accumulate_finished_hidden_status_windows(self):
        self.target(["ssh"])
        app.ssh_terminal.save_username(self.ui.relay_options, "remembered")
        with mock.patch.object(app.ssh_terminal, "TerminalSession") as factory:
            for _ in range(20):
                session = mock.Mock()
                session.done.is_set.return_value = False
                session.options = self.ui.relay_options
                factory.return_value = session
                old_windows = [row[1] for row in self.ui.ssh_sessions.values()]
                self.ui._open_relay_ssh()
                self.assertEqual(1, len(self.ui.ssh_sessions))
                self.assertTrue(all(not window.winfo_exists() for window in old_windows))
                current = next(iter(self.ui.ssh_sessions.values()))[1]
                current.withdraw()
                session.done.is_set.return_value = True
            self.assertEqual([], self.errors)

    def test_long_ssh_status_keeps_actions_visible_in_small_large_font_window(self):
        self.target(["ssh"])
        style = app.ttk.Style(self.root)
        original_font = style.lookup(".", "font")
        self.addCleanup(lambda: style.configure(".", font=original_font))
        style.configure(".", font=("DejaVu Sans", 20))
        with mock.patch.object(self.ui, "_ask_ssh_login", return_value=("owned", "")), \
                mock.patch.object(app.ssh_terminal, "TerminalSession"):
            self.ui._open_relay_ssh()
            _, window, label = next(iter(self.ui.ssh_sessions.values()))
            window.minsize(1, 1)
            window.geometry("360x220+0+0")
            label.configure(text="SSH 无法连接，请检查目标服务端和网络。" * 100)
            self.root.update()
            def descendants(widget):
                for child in widget.winfo_children():
                    yield child
                    yield from descendants(child)
            buttons = [w for w in descendants(window) if isinstance(w, app.ttk.Button)]
            self.assertEqual(2, len(buttons))
            for button in buttons:
                self.assertTrue(button.winfo_ismapped(), button.cget("text"))
                self.assertGreaterEqual(button.winfo_width(), button.winfo_reqwidth())
                self.assertGreaterEqual(button.winfo_rooty(), window.winfo_rooty())
                self.assertLessEqual(button.winfo_rooty() + button.winfo_height(),
                                     window.winfo_rooty() + window.winfo_height())
            canvas = next(w for w in descendants(window) if isinstance(w, app.tk.Canvas))
            canvas.yview_moveto(1)
            self.root.update()
            self.assertGreater(canvas.yview()[0], 0)
            self.assertAlmostEqual(1, canvas.yview()[1])
            if os.environ.get("REMOTEDESK_SSH_UI_OUTPUT"):
                from PIL import ImageGrab
                output = Path(os.environ["REMOTEDESK_SSH_UI_OUTPUT"])
                output.mkdir(parents=True, exist_ok=True)
                ImageGrab.grab(xdisplay=os.environ["DISPLAY"]).save(output / "ssh-long-status.png")
            self.assertEqual([], self.errors)

    def test_missing_saved_identity_requires_settings_instead_of_silent_different_login(self):
        self.target(["ssh"])
        app.ssh_terminal.save_username(self.ui.relay_options, "remembered", identity_file="/missing/owned/key")
        with mock.patch.object(self.ui, "_ask_ssh_login", return_value=None) as dialog, \
                mock.patch.object(app.ssh_terminal, "TerminalSession") as factory:
            self.ui._open_relay_ssh()
            dialog.assert_called_once_with("remembered", identity_file="/missing/owned/key", device_key=None, windows=False)
            factory.assert_not_called()

    def test_username_save_failure_is_explicit_but_does_not_close_launched_terminal(self):
        self.target(["ssh"])
        with mock.patch.object(self.ui, "_ask_ssh_login", return_value=("owned", "")), \
                mock.patch.object(app.ssh_terminal, "TerminalSession") as factory, \
                mock.patch.object(app.ssh_terminal, "save_username", side_effect=OSError("synthetic disk error")), \
                mock.patch.object(app.messagebox, "showwarning") as warning:
            self.ui._open_relay_ssh()
            factory.return_value.start.assert_called_once()
            factory.return_value.close.assert_not_called()
            self.assertEqual("SSH 用户名未保存", warning.call_args.args[0])

    def test_alias_creation_requires_confirmation_and_canonicalizes_displayed_command(self):
        self.target(["ssh"])
        with mock.patch.object(self.ui, "_ask_terminal_alias", return_value="My5090"), \
                mock.patch.object(self.ui, "_ask_ssh_login", return_value=("owned", "/owned/key")), \
                mock.patch.object(app.messagebox, "askokcancel", return_value=True) as confirm, \
                mock.patch.object(app.ssh_terminal, "GateVerification") as verification, \
                mock.patch.object(app.ssh_terminal, "configure_terminal_alias", return_value=dict(backup="/owned/backup")) as configure:
            self.ui._configure_terminal_ssh_alias()
            configure.assert_not_called()
            verification.return_value.start.assert_called_once()
            self.ui._finish_ssh_alias_verification((self.ui.ssh_alias_pending["token"], True))
        configure.assert_called_once_with("my5090", "owned", self.ui.relay_options, "owned-device-key", identity_file="/owned/key")
        self.assertIn("ssh my5090", confirm.call_args.args[1])
        self.assertIn("ssh my5090", self.ui.relay_status.cget("text"))

    def test_alias_modal_logout_or_rejected_confirmation_performs_no_writes(self):
        self.target(["ssh"])
        original = self.ui.relay_options
        def logout(*args, **kwargs):
            self.ui.relay_options = None
            return True
        with mock.patch.object(self.ui, "_ask_terminal_alias", return_value="5090"), \
                mock.patch.object(self.ui, "_ask_ssh_login", return_value=("owned", "")), \
                mock.patch.object(app.messagebox, "askokcancel", side_effect=logout), \
                mock.patch.object(app.ssh_terminal, "configure_terminal_alias") as configure:
            self.ui._configure_terminal_ssh_alias()
            configure.assert_not_called()
        self.ui.relay_options = original
        with mock.patch.object(self.ui, "_ask_terminal_alias", return_value="5090"), \
                mock.patch.object(self.ui, "_ask_ssh_login", return_value=("owned", "")), \
                mock.patch.object(app.messagebox, "askokcancel", return_value=False), \
                mock.patch.object(app.ssh_terminal, "configure_terminal_alias") as configure:
            self.ui._configure_terminal_ssh_alias()
            configure.assert_not_called()

    def test_editor_and_codex_use_verified_current_device_key_without_rewriting_alias(self):
        self.target(["ssh"])
        with mock.patch.object(app.ssh_terminal, "editor_alias", return_value="rd-owned"), \
                mock.patch.object(relay, "load_device_key", return_value="old-key"), \
                mock.patch.object(relay, "save_device_key") as save, \
                mock.patch.object(app.messagebox, "askokcancel", return_value=True), \
                mock.patch.object(app.ssh_terminal, "GateVerification") as gate, \
                mock.patch.object(app.ssh_terminal, "configure_terminal_alias") as configure, \
                mock.patch.object(app.ssh_terminal, "open_codex") as codex, \
                mock.patch.object(self.ui, "_launch_ssh_editor") as editor:
            for use_codex in (True, False):
                self.ui._configure_terminal_ssh_alias(open_codex=use_codex, open_editor=not use_codex)
                pending = self.ui.ssh_alias_pending
                self.assertEqual("owned-device-key", gate.call_args.args[1])
                save.assert_not_called()
                self.ui._finish_ssh_alias_verification((pending["token"], True))
                self.assertEqual("", pending["key"])
                self.assertNotIn("previous_key", pending)
                save.assert_called_once_with(pending["options"], "owned-device-key")
                save.reset_mock()
            codex.assert_called_once_with("rd-owned", "linux")
            editor.assert_called_once_with("rd-owned")
            configure.assert_not_called()

    def test_existing_ssh_alias_rejects_stale_or_failed_device_key_change(self):
        self.target(["ssh"])
        with mock.patch.object(app.ssh_terminal, "editor_alias", return_value="rd-owned"), \
                mock.patch.object(relay, "load_device_key", return_value="old-key") as current, \
                mock.patch.object(relay, "save_device_key") as save, \
                mock.patch.object(app.messagebox, "askokcancel", return_value=True), \
                mock.patch.object(app.messagebox, "showerror") as error, \
                mock.patch.object(app.ssh_terminal, "GateVerification"), \
                mock.patch.object(app.ssh_terminal, "open_codex") as codex:
            for verified in (False, True):
                self.ui._configure_terminal_ssh_alias(open_codex=True)
                pending = self.ui.ssh_alias_pending
                if verified:
                    current.return_value = "changed-while-waiting"
                self.ui._finish_ssh_alias_verification((pending["token"], verified))
                self.assertEqual("", pending["key"])
                self.assertNotIn("previous_key", pending)
            self.assertEqual(2, error.call_count)
            codex.assert_not_called()
            save.assert_not_called()

    def test_existing_ssh_alias_with_matching_key_skips_login_prompt(self):
        self.target(["ssh"])
        with mock.patch.object(app.ssh_terminal, "editor_alias", return_value="rd-owned"), \
                mock.patch.object(relay, "load_device_key", return_value="owned-device-key"), \
                mock.patch.object(app.messagebox, "askokcancel") as confirm, \
                mock.patch.object(app.ssh_terminal, "open_codex") as codex:
            self.ui._configure_terminal_ssh_alias(open_codex=True)
            codex.assert_called_once_with("rd-owned", "linux")
            confirm.assert_not_called()

    def test_alias_conflict_has_clear_error_and_no_success_status(self):
        self.target(["ssh"])
        with mock.patch.object(self.ui, "_ask_terminal_alias", return_value="5090"), \
                mock.patch.object(self.ui, "_ask_ssh_login", return_value=("owned", "")), \
                mock.patch.object(app.messagebox, "askokcancel", return_value=True), \
                mock.patch.object(app.messagebox, "showerror") as error, \
                mock.patch.object(app.ssh_terminal, "GateVerification"), \
                mock.patch.object(app.ssh_terminal, "configure_terminal_alias", side_effect=ValueError("现有 Host 规则冲突")):
            self.ui._configure_terminal_ssh_alias()
            self.ui._finish_ssh_alias_verification((self.ui.ssh_alias_pending["token"], True))
        self.assertIn("Host 规则冲突", error.call_args.args[1])
        self.assertNotIn("已配置", self.ui.relay_status.cget("text"))

    def test_alias_removal_is_explicit_and_does_not_require_relay_login(self):
        self.ui.relay_options = None
        with mock.patch.object(self.ui, "_ask_terminal_alias", return_value="5090"), \
                mock.patch.object(app.messagebox, "askokcancel", return_value=True), \
                mock.patch.object(app.ssh_terminal, "configure_terminal_alias") as configure:
            self.ui._remove_terminal_ssh_alias()
        configure.assert_called_once_with("5090", "", remove=True)
        self.assertIn("已移除", self.ui.relay_status.cget("text"))

    def test_alias_remove_dialog_close_race_does_not_write(self):
        def closing(*args, **kwargs):
            self.ui.closing = True
            return True
        with mock.patch.object(self.ui, "_ask_terminal_alias", return_value="5090"), \
                mock.patch.object(app.messagebox, "askokcancel", side_effect=closing), \
                mock.patch.object(app.ssh_terminal, "configure_terminal_alias") as configure:
            self.ui._remove_terminal_ssh_alias()
            configure.assert_not_called()
        self.ui.closing = False

    def test_alias_failed_gate_never_overwrites_existing_device_key_or_config(self):
        self.target(["ssh"])
        with mock.patch.object(self.ui, "_ask_terminal_alias", return_value="5090"), \
                mock.patch.object(self.ui, "_ask_ssh_login", return_value=("owned", "")), \
                mock.patch.object(app.messagebox, "askokcancel", return_value=True), \
                mock.patch.object(app.messagebox, "showerror") as error, \
                mock.patch.object(app.ssh_terminal, "GateVerification"), \
                mock.patch.object(app.ssh_terminal, "configure_terminal_alias") as configure:
            self.ui._configure_terminal_ssh_alias()
            pending = self.ui.ssh_alias_pending
            self.ui._finish_ssh_alias_verification((pending["token"], False))
            configure.assert_not_called()
        self.assertIn("原设备密钥", error.call_args.args[1])
        self.assertEqual("", pending["key"])

    def test_alias_cancel_and_late_gate_success_or_relogin_generation_never_saves(self):
        self.target(["ssh"])
        with mock.patch.object(self.ui, "_ask_terminal_alias", return_value="5090"), \
                mock.patch.object(self.ui, "_ask_ssh_login", return_value=("owned", "")), \
                mock.patch.object(app.messagebox, "askokcancel", return_value=True), \
                mock.patch.object(app.ssh_terminal, "GateVerification") as verification, \
                mock.patch.object(app.ssh_terminal, "configure_terminal_alias") as configure:
            self.ui._configure_terminal_ssh_alias()
            previous = self.ui.ssh_alias_pending
            self.ui._configure_terminal_ssh_alias()  # Same button is now cancel.
            verification.return_value.close.assert_called_once()
            self.assertEqual("", previous["key"])
            self.ui._finish_ssh_alias_verification((previous["token"], True))
            self.ui._configure_terminal_ssh_alias()
            self.ui.relay_setup_generation += 1  # Same options after a new login.
            self.ui._finish_ssh_alias_verification((self.ui.ssh_alias_pending["token"], True))
            configure.assert_not_called()

    def test_real_alias_dialog_fits_small_window_at_server_dpi_and_controls_are_reachable(self):
        self.root.geometry("640x480+0+0"); self.root.minsize(1, 1); self.root.update()
        measured = []
        def inspect():
            dialog = next(widget for widget in self.root.winfo_children() if isinstance(widget, app.tk.Toplevel))
            measured.append((dialog.winfo_rootx(), dialog.winfo_rooty(), dialog.winfo_width(), dialog.winfo_height()))
            buttons = [widget for frame in dialog.winfo_children() for widget in frame.winfo_children()
                       if isinstance(widget, app.ttk.Button)]
            for button in buttons:
                self.assertGreaterEqual(button.winfo_width(), button.winfo_reqwidth())
                self.assertLessEqual(button.winfo_rooty() + button.winfo_height(), dialog.winfo_rooty() + dialog.winfo_height())
            output = os.environ.get("REMOTEDESK_SSH_UI_OUTPUT")
            if output:
                from PIL import ImageGrab
                Path(output).mkdir(parents=True, exist_ok=True)
                ImageGrab.grab(xdisplay=os.environ["DISPLAY"]).save(Path(output) / "ssh-alias.png")
            next(button for button in buttons if button.cget("text") == "取消").invoke()
        self.root.after(150, inspect)
        self.assertIsNone(self.ui._ask_terminal_alias(initial="5090"))
        x, y, width, height = measured[0]
        self.assertGreaterEqual(x, 0); self.assertGreaterEqual(y, 0)
        self.assertLessEqual(x + width, self.root.winfo_screenwidth())
        self.assertLessEqual(y + height, self.root.winfo_screenheight())
        self.assertEqual([], self.errors)


if __name__ == "__main__":
    unittest.main()
