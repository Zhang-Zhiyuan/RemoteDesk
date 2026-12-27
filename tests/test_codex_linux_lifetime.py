"""Exercise the SSH launcher using synthetic, unprivileged local processes."""
import inspect
import json
import os
from pathlib import Path
import select
import shutil
import signal
import subprocess
import sys
import tempfile
import time
import unittest


LAUNCH = Path(__file__).resolve().parents[1] / "src/RemoteDesk.Codex/launch-linux.sh"


def cli():
    import json, os, select, signal, socket, sys, time
    from pathlib import Path
    signal.alarm(20)
    home = Path(os.environ["CODEX_HOME"])
    mode = os.environ["FIXTURE"]
    args = sys.argv[1:]
    if args[:2] == ["app-server", "daemon"]:
        if mode == "no-proxy":
            (home / "probed-daemon").touch()
            sys.exit(0)
        if mode == "false-start":
            assert sys.stdin.read() == ""
            sys.exit(0 if args[-1] == "start" else 1)
        sys.exit(0 if mode == "managed" else 1)
    if "--help" in args:
        assert sys.stdin.read() == ""
        if mode == "no-proxy":
            print("unsupported proxy")
            sys.exit(2)
        if mode == "unix":
            print("--sock")
        return
    if args[:2] == ["app-server", "proxy"]:
        if mode == "no-proxy":
            sys.exit(2)
        print("proxy", flush=True)
        sys.stdin.read()
        return
    if "--listen" in args:
        path = args[-1].split("unix://", 1)[1]
        with socket.socket(socket.AF_UNIX) as listener:
            listener.bind(path)
            listener.listen()
            while not (home / "release").exists():
                time.sleep(.025)
            (home / "completed").touch()
        return
    assert args[-1] == "app-server"

    def write(msg):
        print(json.dumps(msg), flush=True)

    def complete(turn, thread="t"):
        write({"method": "turn/completed", "params": {"threadId": thread, "turn": {"id": turn, "status": "completed"}}})

    for line in sys.stdin:
        msg = json.loads(line)
        if msg["method"] != "turn/start":
            write({"id": msg["id"], "result": {}})
            continue
        (home / "submitted").touch()
        if mode == "reject":
            write({"id": msg["id"], "error": {"message": "declined", "code": -1}})
            continue
        if mode == "slow":
            time.sleep(.45)
        if mode == "race":
            complete("a")
        if mode == "same-thread":
            write({"method": "turn/started", "params": {"threadId": "t", "turn": {"id": "earlier"}}})
            complete("earlier")
            time.sleep(.2)
        if mode == "started":
            write({"method": "turn/started", "params": {"threadId": "t", "turn": {"id": "a"}}})
        else:
            write({"id": msg["id"], "result": {"turn": {"id": "a", "status": "inProgress"}}})
        if mode == "race":
            continue
        complete("other-turn")
        complete("a", thread="other-thread")
        # The bridge must not approve requests on behalf of a disconnected viewer.
        write({"id": 99, "method": "item/fileChange/requestApproval", "params": {"threadId": "t"}})
        while not (home / "release").exists():
            if select.select([sys.stdin], [], [], .025)[0]:
                (home / "interrupted").write_text("replied" if sys.stdin.readline() else "EOF")
                return
        # Exercise backpressure once the SSH output pipe has gone away.
        write({"method": "item/agentMessage/delta", "params": {"delta": "z" * 200000}})
        (home / "completed").touch()
        complete("a")
    (home / "idle").touch()


@unittest.skipUnless(sys.platform.startswith("linux"), "requires Linux process groups")
class LinuxCodexLifetimeTests(unittest.TestCase):
    def setUp(self):
        directory = tempfile.TemporaryDirectory()
        self.addCleanup(directory.cleanup)
        self.root = Path(directory.name)
        binary = self.root / ".local/bin/codex"
        binary.parent.mkdir(parents=True)
        binary.write_text("#!" + sys.executable + "\n" + inspect.getsource(cli) + "\ncli()\n")
        binary.chmod(0o700)

    def start(self, mode, python=True):
        env = dict(HOME=str(self.root), CODEX_HOME=str(self.root), FIXTURE=mode,
                   PATH=str(self.root / ".local/bin") + ":/usr/bin:/bin")
        if not python:
            env["PATH"] = str(self.root / ".local/bin")
            for name in ("uname", "id"):
                (self.root / ".local/bin" / name).symlink_to(shutil.which(name))
        viewer = subprocess.Popen(["/bin/sh", "-c", LAUNCH.read_text()], env=env, start_new_session=True,
                                  stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.PIPE, bufsize=0)

        def finish():
            (self.root / "release").touch()
            if viewer.poll() is None:
                viewer.communicate(timeout=5)
            for stream in (viewer.stdin, viewer.stdout, viewer.stderr):
                stream.close()
        self.addCleanup(finish)
        return viewer

    def line(self, viewer):
        self.assertTrue(select.select([viewer.stdout], [], [], 5)[0], "No response from local CLI fixture")
        return viewer.stdout.readline()

    def wait_for(self, name, timeout=5):
        limit = time.monotonic() + timeout
        while not (self.root / name).exists():
            if (self.root / "interrupted").exists():
                self.fail("Legacy Codex lost its input or received a fabricated reply")
            self.assertLess(time.monotonic(), limit, f"Timed out waiting for {name}")
            time.sleep(.025)

    def launch_turn(self, mode):
        viewer = self.start(mode)
        viewer.stdin.write(b"GET / HTTP/1.1\r\nHost: localhost\r\n\r\n")
        self.assertEqual(b"RD-CODEX-STDIO/2\r\n", self.line(viewer))
        viewer.stdin.write(b'{"id":1,"method":"turn/start","params":{"threadId":"t"}}\n')
        self.wait_for("submitted")
        return viewer

    def test_stdio_accepted_turn_survives_ssh_group_hangup(self):
        viewer = self.launch_turn("normal")
        self.assertEqual("inProgress", json.loads(self.line(viewer))["result"]["turn"]["status"])
        os.killpg(viewer.pid, signal.SIGHUP)
        viewer.communicate(timeout=4)
        (self.root / "release").touch()
        self.wait_for("completed")
        self.wait_for("idle")

    def test_stdio_eof_while_start_reply_is_pending(self):
        viewer = self.launch_turn("slow")
        viewer.communicate(timeout=4)
        self.assertEqual(0, viewer.returncode)
        time.sleep(.6)
        (self.root / "release").touch()
        self.wait_for("completed")
        self.wait_for("idle")

    def test_stdio_started_event_without_response_can_finish(self):
        viewer = self.launch_turn("started")
        self.assertEqual("turn/started", json.loads(self.line(viewer))["method"])
        viewer.communicate(timeout=4)
        (self.root / "release").touch()
        self.wait_for("completed")
        # A started/completed pair alone cannot resolve an unanswered RPC.
        # Completion stays immediate; stdin closes after the 15s reply window.
        self.wait_for("idle", timeout=18)

    def test_same_thread_notifications_do_not_end_an_unanswered_start(self):
        viewer = self.launch_turn("same-thread")
        self.assertEqual("turn/started", json.loads(self.line(viewer))["method"])
        self.assertEqual("turn/completed", json.loads(self.line(viewer))["method"])
        viewer.communicate(timeout=4)
        time.sleep(.4)
        (self.root / "release").touch()
        self.wait_for("completed")
        self.wait_for("idle")

    def test_daemon_probes_do_not_consume_handshake_or_trust_unready_service(self):
        viewer = self.launch_turn("false-start")
        viewer.communicate(timeout=4)
        (self.root / "release").touch()
        self.wait_for("completed")
        self.wait_for("idle")

    def test_missing_proxy_uses_protected_stdio_even_if_daemon_commands_succeed(self):
        viewer = self.launch_turn("no-proxy")
        self.assertEqual("inProgress", json.loads(self.line(viewer))["result"]["turn"]["status"])
        self.assertFalse((self.root / "probed-daemon").exists())
        viewer.communicate(timeout=4)
        (self.root / "release").touch()
        self.wait_for("completed")
        self.wait_for("idle")

    def test_no_python_keeps_legacy_transport(self):
        viewer = self.start("legacy", python=False)
        viewer.stdin.write(b'GET / HTTP/1.1\r\n\r\n{"id":5,"method":"initialize"}\n')
        self.assertEqual(b"RD-CODEX-STDIO/1\r\n", self.line(viewer))
        self.assertEqual(5, json.loads(self.line(viewer))["id"])
        viewer.communicate(timeout=4)
        self.assertEqual(0, viewer.returncode)

    def test_stdio_rejection_or_early_completion_does_not_pin_a_server(self):
        for mode in ("reject", "race"):
            with self.subTest(mode=mode):
                for name in ("submitted", "idle"):
                    (self.root / name).unlink(missing_ok=True)
                viewer = self.launch_turn(mode)
                viewer.communicate(timeout=4)
                self.wait_for("idle")

    def test_daemon_keeps_its_original_websocket_transport(self):
        viewer = self.start("managed")
        self.assertEqual(b"proxy\n", self.line(viewer))
        viewer.communicate(timeout=4)
        self.assertEqual(0, viewer.returncode)
        self.assertFalse((self.root / "remotedesk").exists())

    @unittest.skipUnless(sys.platform.startswith("linux") and os.geteuid() and shutil.which("flock"),
                         "private socket requires a non-root account and flock")
    def test_temporary_listener_survives_a_proxy_group_hangup(self):
        viewer = self.start("unix")
        self.assertEqual(b"proxy\n", self.line(viewer))
        self.assertTrue((self.root / "remotedesk/panel.sock").is_socket())
        os.killpg(viewer.pid, signal.SIGHUP)
        viewer.communicate(timeout=4)
        (self.root / "release").touch()
        self.wait_for("completed")
