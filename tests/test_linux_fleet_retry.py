from pathlib import Path
import sys
import unittest
from unittest import mock

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "scripts/linux"))
import remotedesk_linux_app as app


class FleetRetryTests(unittest.TestCase):
    def setUp(self):
        self.ui = app.RemoteDeskLinuxApp.__new__(app.RemoteDeskLinuxApp)
        self.ui.root = mock.Mock()
        self.ui.relay_status = mock.Mock()
        self.ui.fleet_enabled = True
        self.ui.closing = False
        self.ui.viewer = self.ui.viewer_reconnect_after_id = None
        self.ui.ssh_sessions = {}
        self.host = self.ui.relay_host = mock.Mock(ssh_tasks=set(), desktop_tasks=set())
        self.host.online.is_set.return_value = True
        self.clock = self.patch(app, "time").monotonic
        self.clock.return_value = 100
        self.apply = self.patch(app.fleet_update, "apply")
        self.apply.side_effect = app.fleet_update.DownloadInterrupted()
        self.lock = self.patch(app.fleet_update, "activity_lock")
        worker = self.patch(app, "threading").Thread
        worker.return_value.start.side_effect = lambda: worker.call_args.kwargs["target"]()

    def patch(self, module, name):
        patch = mock.patch.object(module, name)
        self.addCleanup(patch.stop)
        return patch.start()

    def offer(self, digest="a", expected=True):
        self.ui.root.after.reset_mock()
        self.ui._handle_fleet_offer(self.host, {"sha256": digest * 64})
        if not expected:
            self.ui.root.after.assert_not_called()
            return
        self.ui.root.after.assert_called_once()
        self.ui.root.after.call_args.args[1]()  # Complete the UI poll.

    def test_heartbeat_backoff_is_bounded_and_rechecks_idle_state(self):
        for delay in (5, 15, 30, 60, 120, 300, 300):
            self.offer()
            self.assertEqual(self.clock.return_value + delay, self.ui.fleet_retry_at)
            self.clock.return_value = self.ui.fleet_retry_at - 0.1
            self.offer(expected=False)
            self.clock.return_value = self.ui.fleet_retry_at
        self.host.ssh_tasks.add("session")
        self.offer(expected=False)
        self.host.ssh_tasks.clear()
        self.host.desktop_tasks.add("session")
        self.offer(expected=False)
        self.host.desktop_tasks.clear()
        self.ui.fleet_enabled = False
        self.offer(expected=False)
        self.ui.fleet_enabled = True
        self.offer("b")
        self.assertEqual(self.clock.return_value + 5, self.ui.fleet_retry_at)
        self.assertEqual(8, self.apply.call_count)

    def test_capacity_retries_on_a_future_idle_offer_without_network_backoff(self):
        self.apply.side_effect = app.relay.UpdateDownloadBusy()
        self.offer()
        self.assertGreaterEqual(self.ui.fleet_retry_at, 115)
        self.assertLessEqual(self.ui.fleet_retry_at, 130)
        self.assertEqual("capacity", self.host.report_update.call_args.args[1])
        self.offer(expected=False)
        self.clock.return_value = self.ui.fleet_retry_at
        self.host.ssh_tasks.add("session")
        self.offer(expected=False)
        self.host.ssh_tasks.clear()
        self.ui.fleet_enabled = False
        self.offer(expected=False)
        self.assertEqual(1, self.apply.call_count)
        self.ui.fleet_enabled = True
        self.apply.side_effect = app.fleet_update.DownloadInterrupted()
        self.offer()
        self.assertEqual(self.clock.return_value + 5, self.ui.fleet_retry_at)

    def test_busy_lock_and_validation_failures_keep_separate_cooldowns(self):
        self.lock.side_effect = BlockingIOError()
        self.offer()
        self.assertEqual(115, self.ui.fleet_retry_at)
        self.apply.assert_not_called()
        self.lock.side_effect = None
        self.clock.return_value = 115
        self.apply.side_effect = ValueError("校验错误")
        self.offer()
        self.assertEqual(415, self.ui.fleet_retry_at)
