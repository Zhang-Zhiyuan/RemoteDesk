"""Run the actual SSH stdin payload in a disposable tree, with no network or system services."""
import hashlib
import importlib.util
import io
import json
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest
from unittest import mock

SPEC = importlib.util.spec_from_file_location(
    "relay_transport_update", Path(__file__).resolve().parents[1] / "experiments/relay_transport_update.py")
transport = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(transport)

STUBS = r'''
from types import SimpleNamespace
def forbid(*args, **kwargs):
    raise AssertionError("Unexpected real service access")
socket.create_connection = subprocess.run = forbid

def require_locks():
    for path in (CONFIG_DIR / ".install.lock", CONFIG_DIR):
        fd = os.open(path, os.O_RDONLY)
        try:
            try:
                fcntl.flock(fd, fcntl.LOCK_SH | fcntl.LOCK_NB)
            except BlockingIOError:
                continue
            raise AssertionError("Missing deployment lock")
        finally:
            os.close(fd)

write = atomic_write
def atomic_write(*args):
    require_locks()
    write(*args)

def command(*args, **kwargs):
    require_locks()
    if args[:2] == ("systemctl", "is-active"):
        return SimpleNamespace(stdout="active\n", returncode=0)
    if args[:2] == ("systemctl", "restart"):
        with (STATE_DIR / "restarts").open("a") as log:
            print(identity(SERVER)[0], file=log)
    return SimpleNamespace(stdout="cubic\n", returncode=0)

calls, final = 0, False
def exchange(config, request, **kwargs):
    global calls, final
    version, digest = identity(SERVER, required=True)
    if request["role"] == "directory":
        final = version == "1.0.101"
        return {"devices": [{"deviceId": "fixture", "busy": False, "sshSessions": faults.get("ssh", 0)}]}
    assert request["role"] == "health"
    calls += 1
    if calls >= 3:
        require_locks()
    phase = "final" if final and version == "1.0.101" else calls
    return dict({"ok": True, "serverSourceSha256": digest, "serverVersion": version,
                 "deploymentGuard": 1, "busy": False}, **faults.get(phase, {}))
'''


class TransportChannelTests(unittest.TestCase):
    def test_apply_uses_one_ssh_channel_without_sftp_or_secrets_in_command(self):
        paramiko = mock.MagicMock()
        client = paramiko.SSHClient.return_value.__enter__.return_value
        stdin, stdout = mock.Mock(), mock.Mock()
        stdout.read.return_value = b'{"applied": true}'
        stdout.channel.recv_exit_status.return_value = 0
        client.exec_command.return_value = (stdin, stdout, None)
        with tempfile.TemporaryDirectory() as tmp:
            args = ["transport", "--host", "fixture.invalid", "--tls-pin", "ab" * 32, "--apply",
                    "--expected-sha256", "cd" * 32, "--output", str(Path(tmp) / "report")]
            with mock.patch.dict(sys.modules, paramiko=paramiko), mock.patch.object(sys, "argv", args), \
                    mock.patch.object(transport.getpass, "getpass", return_value="fixture-ssh-password"), \
                    mock.patch.object(sys, "stdout", io.StringIO()):
                self.assertEqual(0, transport.main())
        client.exec_command.assert_called_once_with("python3 -I -", timeout=300)
        client.open_sftp.assert_not_called()
        stdin.write.assert_called_once()
        program = stdin.write.call_args.args[0]
        self.assertNotIn(b"fixture-ssh-password", program)
        compile(program, "<remote>", "exec")
        stdin.channel.shutdown_write.assert_called_once()


@unittest.skipUnless(sys.platform == "linux", "requires Linux directory flock")
class RelayTransportUpdateTests(unittest.TestCase):
    def setUp(self):
        directory = tempfile.TemporaryDirectory()
        self.addCleanup(directory.cleanup)
        root = Path(directory.name)
        self.config, self.lib, self.state = root / "config", root / "lib", root / "state"
        for path in (self.config, self.lib, self.state):
            path.mkdir()
        self.server = self.lib / "remotedesk_relay_server.py"
        self.original = b'RELAY_RELEASE_VERSION = "1.0.100"\n'
        self.server.write_bytes(self.original)
        self.lock = self.config / ".install.lock"
        self.lock.touch()
        cert, key = self.config / "relay.crt", self.config / "relay.key"
        cert.write_text("-----BEGIN CERTIFICATE-----\nYWJj\n-----END CERTIFICATE-----\n")
        key.write_bytes(b"fixture")
        self.config_file = self.config / "config.json"
        self.config_bytes = json.dumps({"port": 1234, "access_token": "A" * 64,
                                        "cert_file": str(cert), "key_file": str(key)}).encode()
        self.config_file.write_bytes(self.config_bytes)

    def invoke(self, faults=None, success=False, candidate=b'RELAY_RELEASE_VERSION = "1.0.101"\n'):
        payload = transport.remote_program(hashlib.sha256(self.original).hexdigest(),
                                           hashlib.sha256(b"abc").hexdigest(), candidate, "cubic").decode()
        for path, target in (("/etc/remotedesk-relay", self.config), ("/var/lib/remotedesk-relay", self.state),
                             ("/usr/local/lib/remotedesk-relay", self.lib)):
            payload = payload.replace(path, str(target))
        marker = "def remote_main(*args):"
        self.assertEqual(payload.count(marker), 1)
        payload = payload.replace(marker, STUBS + "\nfaults = " + repr(faults or {}) + "\n" + marker)
        result = subprocess.run([sys.executable, "-I", "-"], input=payload, text=True,
                                capture_output=True, timeout=8)
        self.assertEqual(0 if success else 1, result.returncode, (result.stdout, result.stderr))
        self.assertNotIn("A" * 64, result.stdout + result.stderr)
        report = json.loads(result.stdout)
        self.assertNotIn("AssertionError", report.get("error", ""))
        return report

    def assert_untouched(self):
        self.assertEqual(self.original, self.server.read_bytes())
        self.assertEqual(self.config_bytes, self.config_file.read_bytes())
        self.assertEqual([], list(self.state.iterdir()))

    def test_unguarded_relay_allows_only_read_only_inspection(self):
        old = {1: {"deploymentGuard": 0}, 2: {"deploymentGuard": 0}}
        self.assertTrue(self.invoke(old, success=True, candidate=None)["dryRun"])
        self.assertIn("official installer", self.invoke(old)["error"])
        self.assert_untouched()

    def test_health_must_match_before_and_after_directory_and_under_lock(self):
        for call, fault in ((1, {"ok": False}), (1, {"busy": True}), (2, {"serverSourceSha256": ""}), (2, {"busy": 0}),
                            (2, {"serverVersion": "1.0.8"}), (3, {"busy": True}),
                            (3, {"deploymentGuard": True}), (3, {"serverSourceSha256": None})):
            with self.subTest(call=call, fault=fault):
                self.assertIn("error", self.invoke({call: fault}))
                self.assert_untouched()

    def test_directory_ssh_count_blocks_update_even_if_both_desktop_and_health_look_idle(self):
        self.assertIn("SSH session", self.invoke({"ssh": 1})["error"])
        self.assert_untouched()

    def test_inflight_session_or_other_installer_blocks_update(self):
        import fcntl
        import os
        for path, mode in ((self.config, fcntl.LOCK_SH), (self.lock, fcntl.LOCK_EX)):
            with self.subTest(path=path):
                fd = os.open(path, os.O_RDONLY)
                try:
                    fcntl.flock(fd, mode | fcntl.LOCK_NB)
                    self.assertIn("session is active", self.invoke()["error"])
                    self.assert_untouched()
                finally:
                    os.close(fd)

    def test_downgrade_and_same_version_rewrite_rejected(self):
        for candidate in (self.original.replace(b"100", b"99"), self.original + b"# changed\n"):
            self.assertIn("downgrade", self.invoke(candidate=candidate)["error"])
            self.assert_untouched()

    def test_guarded_update_holds_both_locks_through_verification(self):
        report = self.invoke(success=True)
        self.assertTrue(report["applied"])
        self.assertEqual("cubic", json.loads(self.config_file.read_bytes())["tcp_congestion_control"])
        self.assertEqual("1.0.101\n", (self.state / "restarts").read_text())
        self.assertFalse((self.state / "deployment-pending.json").exists())

    def test_failed_final_health_rolls_back_under_both_locks(self):
        report = self.invoke({"final": {"serverSourceSha256": "changed"}})
        self.assertTrue(report["rolledBack"])
        self.assertEqual("1.0.101\n1.0.100\n", (self.state / "restarts").read_text())
        self.assertEqual(self.original, self.server.read_bytes())
        self.assertEqual(self.config_bytes, self.config_file.read_bytes())
        self.assertFalse((self.state / "deployment-pending.json").exists())


if __name__ == "__main__":
    unittest.main()
