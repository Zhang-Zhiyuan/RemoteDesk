"""Exercise the shipped installer in a private directory with OS services stubbed.

No real users, systemd units, firewall rules or /etc configuration are changed.
OpenSSL, Python, file permissions and the installer itself execute normally.
"""
from __future__ import annotations

import ast
from concurrent.futures import ThreadPoolExecutor, TimeoutError as FutureTimeout
from contextlib import contextmanager
import json
import os
from pathlib import Path
import shutil
import signal
import socket
import ssl
import struct
import subprocess
import sys
import tempfile
import time
import unittest
import uuid


SCRIPTS = Path(__file__).resolve().parents[1] / "scripts" / "relay"
SERVER_SOURCE = (SCRIPTS / "remotedesk_relay_server.py").read_text(encoding="utf-8")
VERSION_NODE, = (node for node in ast.parse(SERVER_SOURCE).body
                 if isinstance(node, ast.Assign) and any(isinstance(target, ast.Name)
                 and target.id == "RELAY_RELEASE_VERSION" for target in node.targets))
CURRENT_VERSION = ast.literal_eval(VERSION_NODE.value)
VERSION_ASSIGNMENT = ast.get_source_segment(SERVER_SOURCE, VERSION_NODE)
_version_parts = [int(part) for part in CURRENT_VERSION.split(".")]
NEXT_VERSION = ".".join(map(str, _version_parts[:-1] + [_version_parts[-1] + 1]))
LATER_VERSION = ".".join(map(str, _version_parts[:-1] + [_version_parts[-1] + 2]))


@unittest.skipUnless(os.name == "posix" and shutil.which("openssl"), "requires Linux shell and OpenSSL")
class RelayInstallerTests(unittest.TestCase):
    def setUp(self):
        self.temporary = tempfile.TemporaryDirectory(prefix="remotedesk-installer-test-")
        self.addCleanup(self.temporary.cleanup)
        self.root = Path(self.temporary.name)
        self.bin = self.root / "bin"
        self.bin.mkdir()
        self.config = self.root / "config"
        self.units = self.root / "units"
        self.units.mkdir()
        installer = (SCRIPTS / "install_remotedesk_relay.sh").read_text(encoding="utf-8")
        for original, replacement in {
            "/etc/remotedesk-relay": self.config,
            "/var/lib/remotedesk-relay": self.root / "state",
            "/usr/local/lib/remotedesk-relay": self.root / "lib",
            "/etc/systemd/system/remotedesk-relay.service": self.units / "remotedesk-relay.service",
        }.items():
            installer = installer.replace(original, str(replacement))
        self.installer = self.root / "install.sh"
        installer = installer.replace("HEALTH_TIMEOUT = 12", "HEALTH_TIMEOUT = 2")
        installer = installer.replace('bind=config.get("bind", "0.0.0.0")', 'bind=config.get("bind", "127.0.0.1")')
        self.installer.write_text(installer, encoding="utf-8")
        self.log = self.root / "commands"
        self.port = self._free_port()
        self._command("id", '#!/bin/sh\n[ "$1" != "-u" ] || printf "0\\n"\n')
        self._command("chown", "#!/bin/sh\nexit 0\n")
        self._command("useradd", "#!/bin/sh\nexit 0\n")
        # On non-root Ubuntu logins /usr/sbin may be absent from PATH. Never
        # let a missing fixture command fall through to a real package manager.
        for manager in ("apt-get", "dnf", "yum"):
            self._command(manager, "#!/bin/sh\necho 'Unexpected package installation in fixture' >&2\nexit 99\n")
        self._command("ufw", "#!/bin/sh\nexit 1\n")
        self._command("firewall-cmd", "#!/bin/sh\nexit 1\n")
        # Real Python/TLS relay, but ONLY a private fixture process. No systemd
        # or host firewall operation escapes this stub.
        self._command("systemctl", "#!" + sys.executable + "\n" + r'''
import json, os, signal, subprocess, sys, time
from pathlib import Path
root = Path(os.environ["RELAY_TEST_ROOT"])
pid_file = root / "service.pid"
server = str(root / "lib/remotedesk_relay_server.py")
with (root / "commands").open("a") as log:
    print(" ".join(sys.argv[1:]), file=log)
def alive():
    try:
        pid = int(pid_file.read_text())
        data = Path("/proc") / str(pid)
        args = (data / "cmdline").read_bytes().split(b"\0")
        return pid if server.encode() in args and (data / "stat").read_text().split()[2] != "Z" else None
    except (OSError, ValueError):
        return None
def stop():
    pid = alive()
    if pid:
        os.kill(pid, signal.SIGTERM)
        deadline = time.monotonic() + 4
        while alive() and time.monotonic() < deadline:
            time.sleep(.02)
        if alive():
            os.kill(pid, signal.SIGKILL)  # Exact owned fixture, never a system service.
    pid_file.unlink(missing_ok=True)
action = sys.argv[1]
pause = root / "pause-once"
if pause.exists() and pause.read_text().strip() == action:
    pause.unlink()
    (root / "paused").touch()
    deadline = time.monotonic() + 10
    while not (root / "continue").exists():
        if time.monotonic() >= deadline:
            raise SystemExit(98)
        time.sleep(.01)
for marker in ("fail-once", "fail-recovery-once"):
    failure = root / marker
    if failure.exists() and failure.read_text().strip() == action:
        failure.unlink()
        raise SystemExit(1)
override = root / "reply-once"
if override.exists():
    method, code, reply = json.loads(override.read_text())
    if method == action:
        override.unlink()
        print(reply)
        raise SystemExit(code)
if action == "restart" and (root / "fail-all-restarts").exists():
    raise SystemExit(1)
if action == "show":
    print("LoadState=" + ("loaded" if (root / "units/remotedesk-relay.service").exists() else "not-found"))
    print("ActiveState=" + ("active" if alive() else "inactive"))
if action == "is-active":
    active = bool(alive())
    print("active" if active else "inactive")
    raise SystemExit(0 if active else 3)
if action == "is-enabled":
    enabled = (root / "enabled").exists()
    print("enabled" if enabled else "disabled")
    raise SystemExit(0 if enabled else 1)
if action == "stop":
    stop()
elif action == "reload":
    pid = alive()
    if not pid:
        raise SystemExit(3)
    os.kill(pid, signal.SIGHUP)
elif action == "restart":
    stop()
    with (root / "server.log").open("ab") as log:
        process = subprocess.Popen([sys.executable, server, str(root / "config/config.json")],
            stdin=subprocess.DEVNULL, stdout=log, stderr=log, start_new_session=True)
    pid_file.write_text(str(process.pid))
    (root / "restarted").touch()
elif action == "enable":
    (root / "enabled").touch()
elif action == "disable":
    (root / "enabled").unlink(missing_ok=True)
''')
        self.environment = dict(os.environ, PATH=str(self.bin) + os.pathsep + os.environ["PATH"],
                                RELAY_TEST_LOG=str(self.log), RELAY_TEST_ROOT=str(self.root))
        self.addCleanup(self._stop_service)

    def _command(self, name, content):
        target = self.bin / name
        target.write_text(content, encoding="utf-8")
        target.chmod(0o700)

    @staticmethod
    def _free_port():
        with socket.socket() as reservation:
            reservation.bind(("127.0.0.1", 0))
            return reservation.getsockname()[1]

    def _stop_service(self):
        subprocess.run([str(self.bin / "systemctl"), "stop", "remotedesk-relay.service"],
                       env=self.environment, capture_output=True, timeout=10)

    def install(self, token="ab" * 32, port=None, source=None, wait_idle=False, live=False):
        args = ["sh", str(self.installer), str(source or SCRIPTS / "remotedesk_relay_server.py")]
        if wait_idle:
            args.append("--wait-idle")
        if live:
            args.append("--live")
        return subprocess.run(
            args,
            input=f"{token}\n{self.port if port is None else port}\n", text=True, capture_output=True,
            env=self.environment, timeout=30,
        )

    def candidate(self, version=NEXT_VERSION, broken=False):
        self.assertEqual(1, SERVER_SOURCE.count(VERSION_ASSIGNMENT))
        value = SERVER_SOURCE.replace(VERSION_ASSIGNMENT, 'RELAY_RELEASE_VERSION = "' + version + '"')
        if broken:
            value = value.replace("asyncio.run(run(config_path))", 'raise RuntimeError("deliberate test-only startup failure")')
        path = self.root / ("candidate-" + version + ".py")
        path.write_text(value)
        return path

    def installed_files(self):
        return {str(path.relative_to(self.root)): (path.read_bytes(), path.stat().st_mode & 0o777)
                for path in (self.config / "config.json", self.config / "relay.crt", self.config / "relay.key",
                             self.root / "lib/remotedesk_relay_server.py",
                             self.units / "remotedesk-relay.service", self.root / "state/deployment.json") if path.exists()}

    def tls(self):
        context = ssl.create_default_context(cafile=str(self.config / "relay.crt"))
        context.check_hostname = False
        sock = context.wrap_socket(socket.create_connection(("127.0.0.1", self.port), timeout=3), server_hostname=None)
        self.addCleanup(sock.close)
        return sock

    @staticmethod
    def send(sock, value):
        data = json.dumps(value).encode()
        sock.sendall(struct.pack(">I", len(data)) + data)

    @staticmethod
    def receive(sock):
        def exact(count):
            data = bytearray()
            while len(data) < count:
                chunk = sock.recv(count - len(data))
                if not chunk:
                    raise EOFError()
                data.extend(chunk)
            return data
        return json.loads(exact(struct.unpack(">I", exact(4))[0]))

    def result(self, process):
        self.assertEqual(0, process.returncode, process.stderr)
        marker = "REMOTEDESK_RELAY_RESULT="
        return json.loads(next(line[len(marker):] for line in process.stdout.splitlines() if line.startswith(marker)))

    def test_repeat_install_preserves_identity_and_does_not_restart(self):
        first = self.result(self.install())
        self.assertTrue(first["installed"])
        self.log.write_text("", encoding="utf-8")
        second = self.result(self.install(token="cd" * 32))
        self.assertFalse(second["installed"])
        self.assertEqual(first["accessToken"], second["accessToken"])
        self.assertEqual(first["tlsCertificateSha256"], second["tlsCertificateSha256"])
        self.assertNotIn("restart", self.log.read_text())
        self.assertTrue(second["healthVerified"])
        self.assertEqual(CURRENT_VERSION, second["serverVersion"])
        self.assertEqual(1, len(list((self.root / "state").glob("update-*"))))
        self.assertEqual(0o640, (self.config / "config.json").stat().st_mode & 0o777)
        self.assertEqual(0o640, (self.config / "relay.key").stat().st_mode & 0o777)

    def test_custom_port_and_changed_port_restart_only_when_needed(self):
        self.assertEqual(self.port, self.result(self.install())["port"])
        self.log.write_text("", encoding="utf-8")
        changed_port = self._free_port()
        self.assertEqual(changed_port, self.result(self.install(port=changed_port))["port"])
        self.assertEqual(1, self.log.read_text().count("restart remotedesk-relay.service"))

    def test_shared_names_survive_verified_upgrade_and_use_separate_writable_state(self):
        self.result(self.install())
        config = json.loads((self.config / 'config.json').read_text())
        names = Path(config['device_names_file'])
        self.assertEqual(self.root / 'state-names/device-names.json', names)
        unit = (self.units / 'remotedesk-relay.service').read_text()
        self.assertIn('ProtectSystem=strict', unit)
        self.assertIn('StateDirectory=remotedesk-relay-names', unit)
        self.assertIn('StateDirectoryMode=0700', unit)
        device_id = str(uuid.uuid4())
        def register():
            host = self.tls()
            self.send(host, dict(version=1, token='ab' * 32, role='host-control', deviceId=device_id,
                                 machineName='Installer fixture', platform='test'))
            self.assertTrue(self.receive(host)['ok'])
            return host
        host = register()
        with self.tls() as writer:
            self.send(writer, dict(version=1, token='ab' * 32, role='rename-device', deviceId=device_id, name='共享备注'))
            self.assertTrue(self.receive(writer)['ok'])
        contents = names.read_bytes()
        host.close()
        self.result(self.install(source=self.candidate()))
        host = register()
        with self.tls() as reader:
            self.send(reader, dict(version=1, token='ab' * 32, role='directory', pageSize=32, offset=0))
            response = self.receive(reader)
            self.assertEqual('共享备注', response['devices'][0]['machineName'])
        self.assertEqual(contents, names.read_bytes())

    def test_corrupt_existing_config_is_not_silently_replaced(self):
        self.result(self.install())
        path = self.config / "config.json"
        broken = '{"access_token":null}'
        path.write_text(broken, encoding="utf-8")
        self.log.write_text("", encoding="utf-8")
        self.assertNotEqual(0, self.install().returncode)
        self.assertEqual(broken, path.read_text())
        self.assertNotIn("restart", self.log.read_text())

    def test_access_token_is_not_exposed_in_child_arguments(self):
        python = shutil.which("python3")
        self._command("python3", f'''#!/bin/sh
printf '%s\\n' "$*" >> "$RELAY_TEST_LOG"
exec '{python}' "$@"
''')
        token = "ef" * 32
        self.result(self.install(token=token))
        self.assertNotIn(token, self.log.read_text())

    def test_downgrade_rejected_before_changing_config_or_restarting(self):
        self.result(self.install())
        before = self.installed_files()
        self.log.write_text("")
        result = self.install(source=self.candidate("1.0.7"), port=self._free_port())
        self.assertNotEqual(0, result.returncode)
        self.assertIn("downgrade", result.stderr)
        self.assertEqual(before, self.installed_files())
        self.assertNotIn("restart", self.log.read_text())

    def test_same_version_different_source_is_rejected(self):
        self.result(self.install())
        before = self.installed_files()
        result = self.install(source=self.candidate(CURRENT_VERSION, broken=True))
        self.assertNotEqual(0, result.returncode)
        self.assertIn("version bump", result.stderr)
        self.assertEqual(before, self.installed_files())

    def test_verified_metadata_blocks_downgrade_after_older_file_was_copied_over_server(self):
        self.result(self.install())
        old = self.candidate("1.0.7")
        (self.root / "lib/remotedesk_relay_server.py").write_bytes(old.read_bytes())
        before = self.installed_files()
        result = self.install(source=old)
        self.assertNotEqual(0, result.returncode)
        self.assertIn("downgrade", result.stderr)
        self.assertEqual(before, self.installed_files())

    def test_legacy_unversioned_server_migrates_with_same_certificate_and_token(self):
        first = self.result(self.install())
        self._stop_service()
        server = self.root / "lib/remotedesk_relay_server.py"
        server.write_text(server.read_text().replace(VERSION_ASSIGNMENT, '# Legacy unversioned server'))
        (self.root / "state/deployment.json").unlink()
        subprocess.run([str(self.bin / "systemctl"), "restart", "remotedesk-relay.service"],
                       env=self.environment, check=True, capture_output=True, timeout=10)
        deadline = time.monotonic() + 5
        while True:
            try:
                with self.tls() as sock:
                    self.send(sock, dict(version=1, token="ab" * 32, role="directory", pageSize=32, offset=0))
                    self.assertTrue(self.receive(sock)["ok"])
                break
            except OSError:
                if time.monotonic() >= deadline:
                    raise
                time.sleep(.02)
        result = self.result(self.install())
        self.assertEqual(CURRENT_VERSION, result["serverVersion"])
        self.assertEqual(first["accessToken"], result["accessToken"])
        self.assertEqual(first["tlsCertificateSha256"], result["tlsCertificateSha256"])

    def test_symlinked_installation_file_is_not_overwritten(self):
        self.result(self.install())
        server = self.root / "lib/remotedesk_relay_server.py"
        unrelated = self.root / "unrelated.py"
        unrelated.write_bytes(server.read_bytes())
        server.unlink()
        server.symlink_to(unrelated)
        before = unrelated.read_bytes()
        result = self.install(source=self.candidate())
        self.assertNotEqual(0, result.returncode)
        self.assertIn("non-regular", result.stderr)
        self.assertTrue(server.is_symlink())
        self.assertEqual(before, unrelated.read_bytes())

    def test_missing_candidate_version_is_rejected(self):
        candidate = self.root / "legacy.py"
        candidate.write_text("print('not an upgrade')\n")
        result = self.install(source=candidate)
        self.assertNotEqual(0, result.returncode)
        self.assertFalse((self.config / "config.json").exists())

    def test_healthy_upgrade_retains_credentials_and_private_rollback_backup(self):
        first = self.result(self.install())
        previous = self.installed_files()
        result = self.result(self.install(source=self.candidate()))
        self.assertEqual(NEXT_VERSION, result["serverVersion"])
        self.assertEqual(first["accessToken"], result["accessToken"])
        self.assertEqual(first["tlsCertificateSha256"], result["tlsCertificateSha256"])
        self.assertFalse((self.root / "state/deployment-pending.json").exists())
        metadata = json.loads((self.root / "state/deployment.json").read_text())
        backup = Path(metadata["previousBackup"])
        self.assertEqual(0o700, backup.stat().st_mode & 0o777)
        self.assertEqual(previous["config/config.json"][0], (backup / "config.json").read_bytes())
        self.assertEqual(0o600, (backup / "relay.key").stat().st_mode & 0o777)

    def test_new_process_failing_health_rolls_back_all_files_and_service(self):
        self.result(self.install())
        previous = self.installed_files()
        result = self.install(source=self.candidate(broken=True), port=self._free_port())
        self.assertNotEqual(0, result.returncode)
        self.assertIn("previous files/service restored", result.stderr)
        self.assertEqual(previous, self.installed_files())
        self.assertFalse((self.root / "state/deployment-pending.json").exists())
        self.assertEqual(CURRENT_VERSION, self.result(self.install())["serverVersion"])

    def test_restart_failure_rolls_back_and_reports_failure_not_success(self):
        self.result(self.install())
        previous = self.installed_files()
        (self.root / "fail-once").write_text("restart")
        result = self.install(source=self.candidate())
        self.assertNotEqual(0, result.returncode)
        self.assertNotIn("REMOTEDESK_RELAY_RESULT=", result.stdout)
        self.assertEqual(previous, self.installed_files())
        self.assertEqual(CURRENT_VERSION, self.result(self.install())["serverVersion"])

    def test_failed_or_transitional_queries_never_mean_inactive_or_disabled(self):
        self.result(self.install())
        before = self.installed_files()
        self.log.write_text("")
        candidate = self.candidate(broken=True)
        for action, code, output in (
                ("is-active", 1, ""), ("is-active", 3, "activating"), ("is-active", 3, "failed"),
                ("is-active", 0, "reloading"), ("is-enabled", 1, ""), ("is-enabled", 1, "masked")):
            with self.subTest(action=action, code=code, output=output):
                (self.root / "reply-once").write_text(json.dumps([action, code, output]))
                result = self.install(source=candidate)
                self.assertEqual(1, result.returncode)
                self.assertIn("systemctl " + action, result.stderr)
                self.assertNotIn("restored", result.stderr)
        self.assertNotIn("restart", self.log.read_text())
        self.assertEqual(before, self.installed_files())
        with self._request("health") as sock:
            self.assertEqual(CURRENT_VERSION, self.receive(sock)["serverVersion"])

    def test_stop_failure_during_first_install_recovery_preserves_live_inputs_and_marker(self):
        (self.root / "fail-once").write_text("enable")
        (self.root / "fail-recovery-once").write_text("stop")
        result = self.install()
        self.assertIn("manual recovery", result.stderr)
        self.assertNotIn("previous files/service restored", result.stderr)
        self.assertTrue((self.root / "state/deployment-pending.json").exists())
        with self._request("health") as sock:
            self.assertEqual(CURRENT_VERSION, self.receive(sock)["serverVersion"])
        self.assertIn("interrupted deployment", self.install().stderr)

    def test_successful_stop_must_actually_stop_the_candidate(self):
        (self.root / "fail-once").write_text("enable")
        (self.root / "reply-once").write_text(json.dumps(["stop", 0, ""]))
        result = self.install()
        self.assertIn("manual recovery", result.stderr)
        self.assertTrue((self.root / "state/deployment-pending.json").exists())
        self.assertTrue((self.config / "config.json").exists())

    def test_disable_failure_does_not_report_successful_recovery(self):
        (self.root / "fail-once").write_text("enable")
        (self.root / "fail-recovery-once").write_text("disable")
        result = self.install()
        self.assertIn("manual recovery", result.stderr)
        self.assertTrue((self.root / "state/deployment-pending.json").exists())
        self.assertFalse((self.root / "service.pid").exists())

    def test_concurrent_installer_timeout_is_distinct_from_session_busy(self):
        import fcntl
        self.config.mkdir()
        self.installer.write_text(self.installer.read_text().replace("flock -w 120", "flock -w 1"))
        with (self.config / ".install.lock").open("ab") as lock:
            fcntl.flock(lock, fcntl.LOCK_EX | fcntl.LOCK_NB)
            result = self.install(wait_idle=True)
        self.assertEqual(73, result.returncode)
        self.assertIn("REMOTEDESK_RELAY_LOCKED", result.stderr)
        self.assertNotIn("REMOTEDESK_RELAY_BUSY", result.stderr)
        self.assertEqual({}, self.installed_files())

    def test_first_install_failure_removes_candidate_and_disables_service(self):
        result = self.install(source=self.candidate(broken=True))
        self.assertNotEqual(0, result.returncode)
        self.assertEqual({}, self.installed_files())
        self.assertFalse((self.root / "enabled").exists())
        self.assertFalse((self.root / "service.pid").exists())
        self.assertFalse((self.root / "state/deployment-pending.json").exists())

    def test_failed_rollback_keeps_recovery_marker_and_blocks_another_update(self):
        self.result(self.install())
        (self.root / "fail-all-restarts").touch()
        result = self.install(source=self.candidate())
        self.assertNotEqual(0, result.returncode)
        self.assertIn("manual recovery", result.stderr)
        pending = self.root / "state/deployment-pending.json"
        self.assertTrue(pending.exists())
        before = self.installed_files()
        another = self.install(source=self.candidate(LATER_VERSION))
        self.assertIn("interrupted deployment", another.stderr)
        self.assertEqual(before, self.installed_files())

    def test_missing_existing_certificate_does_not_rotate_identity(self):
        self.result(self.install())
        (self.config / "relay.crt").unlink()
        before = self.installed_files()
        self.log.write_text("")
        result = self.install(source=self.candidate())
        self.assertNotEqual(0, result.returncode)
        self.assertEqual(before, self.installed_files())
        self.assertNotIn("restart", self.log.read_text())

    def test_candidate_invalid_syntax_fails_before_mutation(self):
        self.result(self.install())
        before = self.installed_files()
        candidate = self.root / "invalid.py"
        candidate.write_text("def broken(:\n")
        result = self.install(source=candidate)
        self.assertNotEqual(0, result.returncode)
        self.assertEqual(before, self.installed_files())

    def test_active_pending_session_blocks_upgrade_but_not_noop_configuration(self):
        self.result(self.install())
        host, viewer = self.tls(), self.tls()
        device_id = str(uuid.uuid4())
        self.send(host, dict(version=1, token="ab" * 32, role="host-control",
                             deviceId=device_id, machineName="Owned installer fixture", platform="test"))
        self.assertTrue(self.receive(host)["ok"])
        self.send(viewer, dict(version=1, token="ab" * 32, role="viewer", deviceId=device_id))
        self.assertEqual("open", self.receive(host)["type"])
        before = self.installed_files()
        self.assertEqual(CURRENT_VERSION, self.result(self.install())["serverVersion"])
        result = self.install(source=self.candidate())
        self.assertNotEqual(0, result.returncode)
        self.assertIn("active/pending", result.stderr)
        self.assertEqual(before, self.installed_files())

    def _request(self, role, **fields):
        sock = self.tls()
        self.send(sock, dict(version=1, token="ab" * 32, role=role, **fields))
        return sock

    def _register(self):
        device = str(uuid.uuid4())
        host = self._request("host-control", deviceId=device, services=["desktop", "ssh"])
        self.assertTrue(self.receive(host)["ok"])
        return host, device

    def _pair(self, host, device, service):
        viewer = self._request("ssh-viewer" if service == "ssh" else "viewer", deviceId=device)
        request = self.receive(host)
        self.assertEqual("open-ssh" if service == "ssh" else "open", request["type"])
        data = self._request("host-data", deviceId=device, sessionId=request["sessionId"], service=service)
        self.assertTrue(self.receive(viewer)["ok"])
        self.assertTrue(self.receive(data)["ok"])
        return viewer, data

    def _assert_traffic(self, pair):
        viewer, data = pair
        viewer.sendall(b"v")
        self.assertEqual(b"v", data.recv(1))
        data.sendall(b"d")
        self.assertEqual(b"d", viewer.recv(1))

    def _pause_preflight(self):
        # Delay consumption of the first health snapshot, not the relay.
        # A real viewer can pair before the installer acts on that snapshot.
        source = self.installer.read_text()
        marker = 'if __name__ == "__main__":'
        self.assertEqual(1, source.count(marker))
        self.installer.write_text(source.replace(marker, '''
_real_status = status
def status(config, expected):
    result = _real_status(config, expected)
    root = Path(os.environ["RELAY_TEST_ROOT"])
    (root / "paused").touch()
    deadline = time.monotonic() + 10
    while not (root / "continue").exists():
        if time.monotonic() >= deadline:
            raise DeploymentError("Installer fixture paused too long.")
        time.sleep(.01)
    return result

''' + marker))

    def test_live_request_waits_if_core_or_environment_changes(self):
        self.result(self.install(live=True))
        host, device = self._register()
        pair = self._pair(host, device, "ssh")
        before = self.installed_files()
        self.log.write_text("")
        for change in ("port", "startup", "heartbeat", "limits", "method signature"):
            with self.subTest(change=change):
                candidate = self.candidate(broken=change == "startup")
                if change in ("heartbeat", "limits", "method signature"):
                    old, new = {
                        "heartbeat": ('"主机控制消息无效"', '"fixture changed"'),
                        "limits": ("MAX_PENDING_SESSIONS = 256", "MAX_PENDING_SESSIONS = 100"),
                        "method signature": ("async def notify_updates(self):",
                                             "async def notify_updates(self, flag=False):"),
                    }[change]
                    source = candidate.read_text()
                    self.assertIn(old, source)
                    candidate.write_text(source.replace(old, new))
                result = self.install(source=candidate, live=True,
                                      port=self._free_port() if change == "port" else self.port)
                self.assertEqual(75, result.returncode, result.stderr)
                self.assertEqual(before, self.installed_files())
                self._assert_traffic(pair)
        self.assertNotIn("reload ", self.log.read_text())
        self.assertNotIn("restart ", self.log.read_text())

    def test_bad_live_health_restores_old_version_and_keeps_both_generations_connected(self):
        self.result(self.install())
        before = self.installed_files()
        host, device = self._register()
        original = self._pair(host, device, "desktop")
        self.log.write_text("")
        candidate = self.candidate()
        candidate.write_text(candidate.read_text().replace(
            '"serverVersion": RELAY_RELEASE_VERSION,', '"serverVersion": "0.0.0",'))
        with ThreadPoolExecutor(max_workers=1) as pool:
            job = pool.submit(self.install, source=candidate, live=True)
            deadline = time.monotonic() + 8
            while True:
                with self._request("health") as probe:
                    if self.receive(probe)["serverVersion"] == "0.0.0":
                        break
                if time.monotonic() >= deadline or job.done():
                    self.fail("Candidate did not reach live health check")
                time.sleep(.03)
            second = self._pair(host, device, "ssh")
            for pair in (original, second):
                self._assert_traffic(pair)
            result = job.result(timeout=10)
        self.assertEqual(1, result.returncode)
        self.assertIn("previous files/service restored", result.stderr)
        self.assertEqual(before, self.installed_files())
        self.assertFalse((self.root / "state/deployment-pending.json").exists())
        self.assertFalse((self.root / "lib/.live-sha256").exists())
        self.assertEqual(2, self.log.read_text().count("reload remotedesk-relay.service"))
        self.assertNotIn("stop ", self.log.read_text())
        self.assertNotIn("restart ", self.log.read_text())
        with self._request("health") as probe:
            self.assertEqual(CURRENT_VERSION, self.receive(probe)["serverVersion"])
        for pair in (original, second, self._pair(host, device, "ssh")):
            self._assert_traffic(pair)

    def test_failed_live_recovery_blocks_retry_without_stopping_sessions(self):
        self.result(self.install())
        host, device = self._register()
        pair = self._pair(host, device, "ssh")
        self.log.write_text("")
        for marker in ("fail-once", "fail-recovery-once"):
            (self.root / marker).write_text("reload")
        result = self.install(source=self.candidate(), live=True)
        self.assertEqual(1, result.returncode)
        self.assertIn("needs manual recovery", result.stderr)
        self.assertTrue((self.root / "state/deployment-pending.json").exists())
        self.assertFalse((self.root / "lib/.live-sha256").exists())
        self.assertIn("interrupted deployment", self.install(source=self.candidate(), live=True).stderr)
        self.assertNotIn("stop ", self.log.read_text())
        self.assertNotIn("restart ", self.log.read_text())
        self._assert_traffic(pair)

    @contextmanager
    def _pause_upgrade(self, step, wait_idle=False):
        if step == "preflight":
            self._pause_preflight()
        else:
            (self.root / "pause-once").write_text(step)
        with ThreadPoolExecutor(max_workers=1) as pool:
            job = pool.submit(self.install, source=self.candidate(), wait_idle=wait_idle)
            try:
                deadline = time.monotonic() + 10
                while not (self.root / "paused").exists():
                    if job.done():
                        self.fail("Installer stopped before " + step + ": " + job.result().stderr)
                    if time.monotonic() >= deadline:
                        self.fail("Installer never reached " + step)
                    time.sleep(.01)
                yield job
            finally:
                (self.root / "continue").touch()

    def test_session_arriving_after_idle_snapshot_blocks_activation_before_backup(self):
        self.result(self.install())
        before = self.installed_files()
        backups = set((self.root / "state").glob("update-*"))
        self.log.write_text("")
        with self._pause_upgrade("preflight") as job:
            host, device = self._register()
            pairs = [self._pair(host, device, service) for service in ("desktop", "ssh")]
            for pair in pairs:
                self._assert_traffic(pair)
        self.assertEqual(75, job.result().returncode)
        self.assertIn("REMOTEDESK_RELAY_BUSY", job.result().stderr)
        for pair in pairs:
            self._assert_traffic(pair)
        self.assertNotIn("restart", self.log.read_text())
        self.assertEqual(before, self.installed_files())
        self.assertEqual(backups, set((self.root / "state").glob("update-*")))

    def test_legacy_relay_admitting_ssh_during_daemon_reload_keeps_running(self):
        # An older installation does not participate in the directory lock yet.
        source = self.root / "unguarded.py"
        source.write_text(SERVER_SOURCE.replace(
            "self.deployment_dir = deployment_dir", "self.deployment_dir = None"))
        self.result(self.install(source=source))
        before = self.installed_files()
        self.log.write_text("")
        with self._pause_upgrade("daemon-reload") as job:
            host, device = self._register()
            pair = self._pair(host, device, "ssh")
            self._assert_traffic(pair)
        self.assertEqual(75, job.result().returncode, job.result().stderr)
        self._assert_traffic(pair)
        self.assertNotIn("stop ", self.log.read_text())
        self.assertNotIn("restart ", self.log.read_text())
        self.assertEqual(before, self.installed_files())
        self.assertFalse((self.root / "state/deployment-pending.json").exists())

    def _check_activation(self, rollback):
        first = self.result(self.install())
        if rollback:
            (self.root / "fail-once").write_text("enable")
        # Before restart the old process is live. Before enable the new one has
        # passed health checks but may still be rolled back.
        with self._pause_upgrade("enable" if rollback else "restart") as job:
            host, device = self._register()
            with self._request("health") as sock:
                status = self.receive(sock)
            self.assertTrue(status["ok"])
            self.assertEqual(1, status.get("deploymentGuard"))
            self.assertEqual(NEXT_VERSION if rollback else CURRENT_VERSION, status["serverVersion"])
            for role in ("viewer", "ssh-viewer", "update-package"):
                with self._request(role, deviceId=device) as sock:
                    response = self.receive(sock)
                self.assertIs(response.get("ok"), False)
                self.assertEqual("relay-upgrading", response.get("code"), role)
            self.send(host, {"type": "heartbeat"})
            self.assertEqual("heartbeat", self.receive(host)["type"])
        result = job.result()
        if rollback:
            self.assertNotEqual(0, result.returncode)
            self.assertIn("previous files/service restored", result.stderr)
        expected = first if rollback else self.result(result)
        with self._request("health") as sock:
            status = self.receive(sock)
        self.assertEqual(expected["serverSourceSha256"], status["serverSourceSha256"])
        self.assertEqual(expected["serverVersion"], status["serverVersion"])
        host, device = self._register()
        for service in ("desktop", "ssh"):
            self._assert_traffic(self._pair(host, device, service))

    def test_activation_blocks_only_new_transfers_until_verified(self):
        self._check_activation(rollback=False)

    def test_rollback_blocks_only_new_transfers_until_previous_service_recovers(self):
        self._check_activation(rollback=True)

    def test_wait_idle_leaves_active_desktop_and_ssh_live_until_both_end(self):
        self.result(self.install())
        host, device = self._register()
        desktop = self._pair(host, device, "desktop")
        ssh = self._pair(host, device, "ssh")
        with self._pause_upgrade("preflight", wait_idle=True) as job:
            (self.root / "continue").touch()
            with self.assertRaises(FutureTimeout):
                job.result(timeout=.5)
            self._assert_traffic(desktop)
            self._assert_traffic(ssh)
            for sock in desktop:
                sock.close()
            with self.assertRaises(FutureTimeout):
                job.result(timeout=.5)
            self._assert_traffic(ssh)
            for sock in ssh:
                sock.close()
        self.assertEqual(NEXT_VERSION, self.result(job.result())["serverVersion"])

    def test_wait_idle_timeout_defers_without_snapshot_or_restart(self):
        self.result(self.install())
        before = self.installed_files()
        backups = set((self.root / "state").glob("update-*"))
        self.log.write_text("")
        self.installer.write_text(self.installer.read_text().replace("IDLE_WAIT=30", "IDLE_WAIT=1"))
        host, device = self._register()
        pair = self._pair(host, device, "ssh")
        started = time.monotonic()
        result = self.install(source=self.candidate(), wait_idle=True)
        self.assertEqual(75, result.returncode)
        self.assertIn("REMOTEDESK_RELAY_BUSY", result.stderr)
        self.assertGreaterEqual(time.monotonic() - started, .9)
        self._assert_traffic(pair)
        self.assertNotIn("restart", self.log.read_text())
        self.assertEqual(before, self.installed_files())
        self.assertEqual(backups, set((self.root / "state").glob("update-*")))

    def test_slow_idle_health_response_cannot_activate_after_deadline(self):
        self.result(self.install())
        self.installer.write_text(self.installer.read_text().replace("IDLE_WAIT=30", "IDLE_WAIT=1"))
        self.log.write_text("")
        with self._pause_upgrade("preflight", wait_idle=True) as job:
            time.sleep(1.1)
        self.assertEqual(75, job.result().returncode)
        self.assertIn("REMOTEDESK_RELAY_BUSY", job.result().stderr)
        self.assertNotIn("restart", self.log.read_text())

    def test_lost_command_channel_or_termination_cancels_waiting_upgrade(self):
        self.result(self.install())
        self.log.write_text("")
        before = self.installed_files()
        self._pause_preflight()
        host, device = self._register()
        for mode in ("terminate", "closed-pipe"):
            with self.subTest(mode=mode):
                pair = self._pair(host, device, "ssh")
                paused, resume = self.root / "paused", self.root / "continue"
                paused.unlink(missing_ok=True)
                resume.unlink(missing_ok=True)
                with subprocess.Popen(["sh", str(self.installer), str(self.candidate()), "--wait-idle"],
                                      stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.PIPE,
                                      env=self.environment, text=True) as process:
                    try:
                        process.stdin.write("ab" * 32 + "\n" + str(self.port) + "\n")
                        process.stdin.close()
                        deadline = time.monotonic() + 8
                        while not paused.exists() and process.poll() is None and time.monotonic() < deadline:
                            time.sleep(.01)
                        self.assertTrue(paused.exists())
                        if mode == "terminate":
                            process.terminate()
                        else:
                            process.stdout.close()
                        self._assert_traffic(pair)
                        for sock in pair:
                            sock.close()
                        resume.touch()
                        self.assertEqual(1, process.wait(timeout=7))
                        if mode == "closed-pipe":
                            self.assertIn("output channel closed", process.stderr.read())
                    finally:
                        if process.poll() is None:
                            process.kill()
                self.assertNotIn("restart", self.log.read_text())
                self.assertEqual(before, self.installed_files())
                self.assertFalse((self.root / "state/deployment-pending.json").exists())

    def test_signal_during_candidate_health_check_restores_previous_service(self):
        self.result(self.install())
        before = self.installed_files()
        (self.root / "restarted").unlink()
        process = subprocess.Popen(["sh", str(self.installer), str(self.candidate(broken=True))],
                                   stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.PIPE,
                                   env=self.environment, text=True)
        try:
            process.stdin.write("ab" * 32 + "\n" + str(self.port) + "\n")
            process.stdin.close()
            process.stdin = None
            deadline = time.monotonic() + 10
            while not (self.root / "restarted").exists() and process.poll() is None and time.monotonic() < deadline:
                time.sleep(.02)
            self.assertTrue((self.root / "restarted").exists())
            process.send_signal(signal.SIGTERM)
            output, error = process.communicate(timeout=15)
            self.assertNotEqual(0, process.returncode)
            self.assertNotIn("REMOTEDESK_RELAY_RESULT=", output)
            self.assertIn("previous files/service restored", error)
            self.assertEqual(before, self.installed_files())
        finally:
            if process.poll() is None:
                process.kill()
                process.communicate()


if __name__ == "__main__":
    unittest.main()
