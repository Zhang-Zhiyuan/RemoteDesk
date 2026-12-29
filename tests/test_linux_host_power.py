import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest
from unittest import mock

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "scripts" / "linux"))
import remotedesk_linux_power as power
import remotedesk_linux_startup as startup


class LinuxHostPowerTests(unittest.TestCase):
    def setUp(self):
        self.temporary = tempfile.TemporaryDirectory()
        self.addCleanup(self.temporary.cleanup)
        self.root = Path(self.temporary.name)

    def source(self, name, kind, **values):
        source = self.root / name
        source.mkdir()
        for field, value in dict(values, type=kind).items():
            (source / field).write_text(value + "\n")
        return source

    def test_external_power_desktop_peripherals_and_ac_changes(self):
        self.assertTrue(power.on_external_power(self.root))
        self.source("mouse", "Battery", scope="Device")
        self.assertTrue(power.on_external_power(self.root))
        self.source("BAT0", "Battery", status="Full")
        self.assertIsNone(power.on_external_power(self.root))
        self.source("ac", "Mains", online="0")
        self.assertFalse(power.on_external_power(self.root))
        charger = self.source("usb", "USB_PD", online="1")
        self.assertTrue(power.on_external_power(self.root))
        (charger / "online").write_text("0")
        self.assertFalse(power.on_external_power(self.root))
        (charger / "online").write_text("unavailable")
        self.assertIsNone(power.on_external_power(self.root))
        self.assertIsNone(power.on_external_power(self.root / "missing"))

    def test_unknown_or_disappearing_supply_does_not_mask_ac_in_either_order(self):
        broken = self.source("usb", "USB", online="bad")
        plugged = self.source("ac", "Mains", online="1")
        for bad in (broken, self.root / "missing"):
            for order in ([bad, plugged], [plugged, bad]):
                with mock.patch.object(Path, "iterdir", return_value=iter(order)):
                    self.assertTrue(power.on_external_power(self.root))

    def test_only_charging_system_battery_can_substitute_for_missing_ac_indicator(self):
        self.source("mouse", "Battery", scope="Device", status="Charging")
        battery = self.source("bat", "Battery", status="Full")
        self.assertIsNone(power.on_external_power(self.root))
        (battery / "status").write_text("Charging")
        self.assertTrue(power.on_external_power(self.root))
        self.source("mains", "Mains", online="0")
        self.assertFalse(power.on_external_power(self.root))

    def test_idle_guard_never_interferes_with_lock_or_unknown_policy(self):
        guard = power.HostPower(mock.Mock())
        with mock.patch.object(power, "inhibitor_commands", return_value=[["systemd-inhibit", "--what=idle"]]), \
                mock.patch.object(subprocess, "Popen") as spawn:
            for value in ("lock", "ignore", "poweroff", None):
                with mock.patch.object(power, "_idle_action", return_value=value):
                    self.assertIsNone(guard._acquire())
                    self.assertTrue(guard._policy_note)
            spawn.assert_not_called()

    def test_active_system_policy_change_releases_idle_lock(self):
        guard = power.HostPower(mock.Mock())
        helper = mock.Mock(args=["systemd-inhibit", "--what=idle"])
        helper.poll.return_value = None
        with mock.patch.object(power, "on_external_power", return_value=True), \
                mock.patch.object(power, "inhibitor_commands", return_value=[helper.args]), \
                mock.patch.object(power, "_idle_action", side_effect=["suspend", "lock"]), \
                mock.patch.object(power.time, "monotonic", side_effect=[1, 65, 65]), \
                mock.patch.object(subprocess, "Popen", return_value=helper) as spawn, \
                mock.patch.object(guard._stop, "wait", side_effect=[False, False, True]):
            guard._run()
        spawn.assert_called_once()
        helper.stdin.close.assert_called_once()
        self.assertIn("锁屏", guard._policy_note)

    @unittest.skipUnless(sys.platform.startswith("linux"), "Unix settings")
    def test_old_install_defaults_to_on_and_per_host_opt_out_survives(self):
        store = startup.HostPreferences(self.root / "settings")
        startup.private_directory(store.directory)
        startup.atomic_private_write(store.directory / "settings.json", json.dumps({"version": 1}).encode())
        self.assertTrue(store.load()["keep_awake_on_ac"])
        store.save({"keep_awake_on_ac": False, "remember": False}, "")
        self.assertFalse(store.load()["keep_awake_on_ac"])

    def test_inhibitors_only_request_idle_or_suspend(self):
        with mock.patch.dict(os.environ, XDG_CURRENT_DESKTOP="ubuntu:GNOME"), \
                mock.patch.object(power.shutil, "which", side_effect=lambda name: "/usr/bin/" + name):
            gnome, logind = power.inhibitor_commands()
        self.assertEqual("suspend", gnome[gnome.index("--inhibit") + 1])
        self.assertIn("--what=idle", logind)
        self.assertNotIn("--what=sleep", logind)

    def test_stop_and_loss_of_ac_release_exactly_once(self):
        pending = mock.Mock(args=["--inhibit", "suspend"])
        pending.poll.return_value = None
        events = []
        guard = power.HostPower(lambda _, message: events.append(message))
        with mock.patch.object(guard, "_acquire", return_value=pending) as acquire, \
                mock.patch.object(power, "on_external_power", side_effect=[True, True, False, None]), \
                mock.patch.object(guard._stop, "wait", side_effect=[False, False, False, True]):
            guard._run()
        acquire.assert_called_once()
        pending.stdin.close.assert_called_once()
        self.assertEqual(3, len(events))
        self.assertIn("电池", events[1])
        self.assertIn("未知", events[2])

    def test_exit_while_plugged_in_closes_listener_pipe(self):
        helper = mock.Mock(args=["--inhibit", "suspend"])
        guard = power.HostPower(lambda instance, _: instance.close())
        with mock.patch.object(guard, "_acquire", return_value=helper), \
                mock.patch.object(power, "on_external_power", return_value=True):
            guard._run()
        helper.stdin.close.assert_called_once()
        helper.wait.assert_called_once()

    def test_failed_or_missing_inhibitors_are_reported_without_hanging(self):
        events = []
        failed = mock.Mock()
        failed.poll.return_value = 1
        guard = power.HostPower(lambda _, message: events.append(message))
        with mock.patch.object(power, "inhibitor_commands", return_value=[["gnome"], ["logind"]]), \
                mock.patch.object(power, "on_external_power", return_value=True), \
                mock.patch.object(subprocess, "Popen", side_effect=[FileNotFoundError(), failed]), \
                mock.patch.object(guard._stop, "wait", side_effect=[False, True]):
            guard._run()
        failed.stdin.close.assert_called_once()
        self.assertIn("重试", events[0])
