"""Tk modal dialogs and event dispatch on an explicitly owned display."""
import gc
import os
from dataclasses import replace
from pathlib import Path
import queue
import sys
import threading
import unittest
from unittest import mock

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "scripts/linux"))
import remotedesk_linux_app as app


class RelayViewerCloseTests(unittest.TestCase):
    def setUp(self):
        ui = self.ui = app.RemoteDeskLinuxApp.__new__(app.RemoteDeskLinuxApp)
        ui.closing = False
        ui.events = queue.Queue()
        ui.root = mock.Mock()
        self.timers = []
        ui.root.after.side_effect = lambda delay, callback: (
            self.timers.append(callback) if callback != ui._poll_events else None)
        ui.viewer = mock.Mock()
        ui.viewer_generation = 7
        ui.viewer_reconnect_policy = app.ViewerReconnectPolicy()
        ui.viewer_reconnect_policy.begin()
        ui.viewer_reconnect_target = ("relay.test", 56567, "fixture")
        ui.viewer_reconnect_after_id = ui.viewer_reconnect_stable_after_id = None
        ui.viewer_pressed_keys = mock.Mock()
        ui.frame_label = None
        ui._release_pressed_viewer_keys = mock.Mock(return_value=0)
        ui._set_viewer_status = mock.Mock()
        ui._close_viewer_window = mock.Mock()
        ui._set_viewer_file_action_state = mock.Mock()
        ui.connect_button, ui.disconnect_button = mock.Mock(), mock.Mock()
        ui.relay_options = app.relay.RelayOptions("relay.test", 56567, "fixture", "ab" * 32, "local")
        ui.viewer_relay_options = replace(ui.relay_options, device_id="peer")
        ui.relay_device_id = "local"
        ui.relay_refresh_generation = 3
        ui.relay_setup_busy = ui.relay_refreshing = False
        ui.relay_list, ui.relay_status = mock.Mock(), mock.Mock()
        ui.relay_devices = {"peer": dict(deviceId="peer", busy=True, services=["desktop", "ssh"],
                                         sshTunneling=True)}

    def run_refresh(self, busy=False, error=None):
        with mock.patch.object(app.relay, "list_devices", side_effect=error,
                               return_value=[dict(deviceId="peer", busy=busy)]) as directory, \
                mock.patch.object(app.threading, "Thread") as thread:
            self.timers.pop(0)()
            thread.return_value.start.assert_called_once_with()
            thread.call_args.kwargs["target"]()
            directory.assert_called_once_with(self.ui.relay_options)

    def test_manual_close_waits_for_transport_and_older_directory_then_updates_only_status(self):
        ui = self.ui
        ui.relay_refreshing = True
        with mock.patch.object(app.threading, "Thread"):
            ui.disconnect_viewer()
        self.assertFalse(self.timers)
        ui.events.put(("viewer_closed", 7))
        ui._poll_events()
        with mock.patch.object(app.threading, "Thread") as thread:
            self.timers.pop(0)()
            thread.assert_not_called()
        ui.relay_refreshing = False
        self.run_refresh()
        ui._poll_events()
        self.assertFalse(ui.relay_devices["peer"]["busy"])
        self.assertEqual([mock.call.set("peer", "status", "在线 · SSH")], ui.relay_list.mock_calls)
        ui.relay_status.config.assert_not_called()
        ui._close_viewer_window.assert_called_once_with()

    def test_terminal_close_preserves_another_viewers_busy_state(self):
        self.ui.events.put(("viewer_closed", 7))
        self.ui._poll_events()
        self.run_refresh(busy=True)
        self.ui._poll_events()
        self.assertTrue(self.ui.relay_devices["peer"]["busy"])
        self.ui.relay_list.set.assert_not_called()

    def test_direct_session_idle_row_and_changed_server_need_no_read(self):
        ui = self.ui
        ui.viewer_relay_options = None
        ui._refresh_closed_relay_viewer()
        ui.viewer_relay_options = replace(ui.relay_options, device_id="peer", port=443)
        ui._refresh_closed_relay_viewer()
        ui.viewer_relay_options = replace(ui.relay_options, device_id="peer")
        ui.relay_devices["peer"]["busy"] = False
        ui._refresh_closed_relay_viewer()
        self.assertFalse(self.timers)

    def test_late_manual_close_cannot_consume_new_viewer_route(self):
        ui = self.ui
        with mock.patch.object(app.threading, "Thread"):
            ui.disconnect_viewer()
        ui.viewer_generation += 1
        ui.viewer = mock.Mock()
        new_route = ui.viewer_relay_options = replace(ui.relay_options, device_id="next")
        ui.events.put(("viewer_closed", 7))
        ui._poll_events()
        self.assertIs(ui.viewer_relay_options, new_route)
        self.assertFalse(self.timers)
        ui._close_viewer_window.assert_called_once_with()

    def test_reconnect_waits_until_cancel_and_failed_refresh_preserves_directory(self):
        ui = self.ui
        ui.viewer_reconnect_policy.mark_device_info()
        ui.root.after.side_effect = None
        ui.root.after.return_value = "retry"
        ui.events.put(("viewer_closed", 7))
        ui._poll_events()
        self.assertEqual("retry", ui.viewer_reconnect_after_id)
        self.assertIsNotNone(ui.viewer_relay_options)
        ui.root.after.side_effect = lambda _, callback: self.timers.append(callback)
        ui.disconnect_viewer()
        self.run_refresh(error=TimeoutError())
        self.assertTrue(ui.relay_devices["peer"]["busy"])
        ui.relay_list.delete.assert_not_called()

    def test_new_viewer_or_directory_supersedes_pending_status(self):
        for attribute in ("viewer_generation", "relay_refresh_generation"):
            with self.subTest(attribute=attribute):
                ui = self.ui
                ui.viewer_relay_options = replace(ui.relay_options, device_id="peer")
                ui._refresh_closed_relay_viewer()
                self.run_refresh()
                setattr(ui, attribute, getattr(ui, attribute) + 1)
                ui._poll_events()
                self.assertTrue(ui.relay_devices["peer"]["busy"])
                ui.relay_list.set.assert_not_called()


@unittest.skipUnless(os.environ.get("REMOTEDESK_RUN_TK_TESTS") == "1", "requires owned Xvfb")
class LinuxUiLifecycleTests(unittest.TestCase):
    def setUp(self):
        self.root = app.tk.Tk()
        self.root.withdraw()
        self.errors = []
        self.root.report_callback_exception = lambda *error: self.errors.append(error)
        self.ui = app.RemoteDeskLinuxApp.__new__(app.RemoteDeskLinuxApp)
        self.ui.root = self.root
        self.ui.closing = False
        self.ui.events = queue.Queue()
        self.ui.event_poll_after_id = None
        self.ui.viewer = mock.Mock(generation=1, remote_capabilities=app.CAPABILITY_FILE_RECEIVE)
        self.ui.viewer_generation = 1
        self.ui.viewer_window = None
        self.ui.viewer_file_preview_token = 1
        self.ui.viewer_file_preview_active = True
        self.ui.viewer_file_preview_cancel_event = threading.Event()
        self.ui._set_viewer_status = mock.Mock()
        self.ui._set_viewer_file_action_state = mock.Mock()
        self.ui._show_frame = mock.Mock()
        self.ui._cancel_relay_setup = mock.Mock()
        self.ui.disconnect_viewer = mock.Mock()
        self.ui.stop_host = mock.Mock()
        self.addCleanup(self.close_fixture)

    def close_fixture(self):
        for after_id in self.root.tk.call("after", "info"):
            self.root.after_cancel(after_id)
        try:
            self.root.destroy()
        except app.tk.TclError:
            pass
        self.ui = self.root = None
        gc.collect()

    def queue_preview(self):
        item = app.FileTransferPreviewItem("file", "/owned", "owned", 1, "remote/owned")
        preview = app.ViewerFilePreviewResult(
            1, self.ui.viewer, ("/owned",), (item,), "", "Confirm", "Send", "Queued")
        self.ui.events.put(("viewer_file_preview_ready", (1, preview)))
        self.ui.event_poll_after_id = self.root.after(0, self.ui._poll_events)

    def test_confirmation_keeps_frames_and_status_processing(self):
        observed = []

        def confirm(*_args):
            dialog = app.tk.Toplevel(self.root)
            def enqueue():
                self.ui.events.put(("viewer_status", (1, "still connected")))
                self.ui.events.put(("viewer_frame", (1, (1, 1, b"fixture", 0, 1, 1, ""))))
            def inspect():
                observed.append((self.ui._show_frame.call_count,
                                 mock.call("still connected") in self.ui._set_viewer_status.call_args_list))
                dialog.destroy()
            self.root.after(20, enqueue)
            self.root.after(180, inspect)
            dialog.wait_window()
            return False

        self.ui._show_file_transfer_confirmation_dialog = confirm
        self.queue_preview()
        self.root.update()
        self.assertEqual([(1, True)], observed)
        self.assertEqual([], self.errors)

    def test_close_during_confirmation_does_not_restart_polling(self):
        def confirm(*_args):
            dialog = app.tk.Toplevel(self.root)
            self.root.after(20, self.ui.close)
            dialog.wait_window()
            return False

        self.ui._show_file_transfer_confirmation_dialog = confirm
        self.queue_preview()
        self.root.update()
        self.assertTrue(self.ui.closing)
        self.assertIsNone(self.ui.event_poll_after_id)
        self.assertEqual([], self.errors)

    def test_disconnect_is_processed_during_confirmation_and_cannot_send_to_old_viewer(self):
        original_viewer = self.ui.viewer
        self.ui.viewer_reconnect_policy = mock.Mock()
        self.ui.viewer_reconnect_policy.next_delay.return_value = 1
        self.ui._cancel_viewer_stability_timer = mock.Mock()
        self.ui._apply_viewer_capture_target_transition = mock.Mock()
        self.ui._schedule_viewer_reconnect = mock.Mock()
        self.ui.viewer_pressed_keys = mock.Mock()
        self.ui.connect_button = mock.Mock()
        self.ui.disconnect_button = mock.Mock()
        self.ui.frame_label = None
        observed = []

        def confirm(*_args):
            dialog = app.tk.Toplevel(self.root)
            self.root.after(20, lambda: self.ui.events.put(("viewer_closed", 1)))
            def inspect():
                observed.append(self.ui.viewer is None)
                dialog.destroy()
            self.root.after(180, inspect)
            dialog.wait_window()
            return True

        self.ui._show_file_transfer_confirmation_dialog = confirm
        self.queue_preview()
        self.root.update()
        self.assertEqual([True], observed)
        self.ui._schedule_viewer_reconnect.assert_called_once_with(1)
        original_viewer.send_files.assert_not_called()
        self.assertNotIn(mock.call("已取消文件传输。"), self.ui._set_viewer_status.call_args_list)
        self.assertEqual([], self.errors)

    def test_warning_dialogs_are_serialized_while_event_polling_continues(self):
        active, opened, observations = [], [], []

        def warning(_title, message, **_kwargs):
            active.append(message)
            opened.append(message)
            dialog = app.tk.Toplevel(self.root)
            if message == "first":
                def enqueue():
                    self.ui.events.put(("viewer_file_failure", (1, "second")))
                    self.ui.events.put(("viewer_status", (1, "live status")))
                self.root.after(20, enqueue)
                def inspect():
                    observations.append((tuple(active),
                                         mock.call("live status") in self.ui._set_viewer_status.call_args_list))
                    dialog.destroy()
                self.root.after(180, inspect)
            else:
                self.root.after(10, dialog.destroy)
            dialog.wait_window()
            active.pop()

        self.ui.events.put(("viewer_file_failure", (1, "first")))
        self.ui.event_poll_after_id = self.root.after(0, self.ui._poll_events)
        with mock.patch.object(app.messagebox, "showwarning", side_effect=warning):
            self.root.update()
        self.assertEqual(["first", "second"], opened)
        self.assertEqual([(("first",), True)], observations)
        self.assertEqual([], self.errors)

    def test_pending_dialogs_are_cancelled_on_close(self):
        callback = mock.Mock()
        self.ui._defer_ui_dialog(callback)
        pending_id = self.ui.ui_dialog_after_id
        self.ui.close()
        self.root.update()
        callback.assert_not_called()
        self.assertIsNone(self.ui.ui_dialog_after_id)
        self.assertFalse(self.ui.ui_dialog_queue)
        self.assertNotIn(pending_id, self.root.tk.call("after", "info"))
        self.assertEqual([], self.errors)

    def test_pending_dialog_kind_keeps_only_the_newest_result(self):
        callback = mock.Mock()
        for index in range(1000):
            self.ui._defer_ui_dialog(callback, index)
        self.assertEqual(1, len(self.ui.ui_dialog_queue))
        self.root.update()
        callback.assert_called_once_with(999)

    def test_deferred_failure_from_old_viewer_is_not_shown(self):
        self.ui.events.put(("viewer_file_failure", (1, "old session")))
        self.ui._poll_events()
        self.ui.viewer_generation = 2
        with mock.patch.object(app.messagebox, "showwarning") as warning:
            self.root.update()
        warning.assert_not_called()

    def test_deferred_relay_identity_rechecks_setup_generation(self):
        self.ui.relay_setup_generation = 1
        self.ui.relay_setup_busy = True
        self.ui._confirm_relay_identity = mock.Mock()
        self.ui.events.put(("relay_setup", (1, "identity", "server", "fingerprint", "")))
        self.ui._poll_events()
        self.ui.relay_setup_generation = 2
        self.root.update()
        self.ui._confirm_relay_identity.assert_not_called()

    def test_late_old_relay_result_cannot_replace_current_pending_prompt(self):
        self.ui.relay_setup_generation = 2
        self.ui.relay_setup_busy = True
        self.ui._confirm_relay_identity = mock.Mock()
        self.ui.events.put(("relay_setup", (2, "identity", "current", "current-pin", "")))
        self.ui.events.put(("relay_setup", (1, "identity", "old", "old-pin", "")))
        self.ui._poll_events()
        self.root.update()
        self.ui._confirm_relay_identity.assert_called_once_with("current", "current-pin")


if __name__ == "__main__":
    unittest.main()
