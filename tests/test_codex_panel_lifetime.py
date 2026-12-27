"""Exercise the Linux desktop bridge with an isolated local stdio peer."""
import base64
import http.client
import inspect
import json
from pathlib import Path
from queue import Queue
import sys
import tempfile
import threading
import time
import unittest
from unittest.mock import patch
from urllib.parse import urlsplit

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "scripts/linux"))
import remotedesk_codex as codex


def stdio_peer():
    import json, sys, time
    from pathlib import Path

    directory, version = Path(sys.argv[1]), sys.argv[2]
    stream, out = sys.stdin.buffer, sys.stdout.buffer
    if version in ("1", "2"):
        for line in stream:
            if line == b"\r\n":
                break
        out.write(b"RD-COD")
        time.sleep(.03)
        out.write(b"EX-STDIO/" + version.encode() + b"\r\n")

    def emit(obj):
        out.write(json.dumps(obj).encode() + b"\n")

    msg = json.loads(stream.readline())
    assert msg["method"] == "turn/start"
    (directory / "sent").touch()
    for _ in range(500):
        if (directory / "release").exists():
            break
        time.sleep(.01)
    else:
        raise TimeoutError("release")
    emit({"id": msg["id"], "result": {"turn": {"id": "owned", "status": "inProgress"}}})
    emit({"method": "turn/completed", "params": {"threadId": "other", "turn": {"id": "owned"}}})
    time.sleep(.05)
    # More output than the browser's unread queue can hold.
    for _ in range(9):
        emit({"method": "item/completed", "params": {"data": "a" * 1048576}})
    (directory / "finished").touch()
    emit({"method": "turn/completed", "params": {"threadId": "t", "turn": {"id": "owned"}}})
    stream.read()


START = {"method": "turn/start", "id": 1, "params": {"threadId": "t", "input": []}}


class CodexPanelLifetimeTests(unittest.TestCase):
    def test_vanished_browser_does_not_block_turn_on_full_queue(self):
        with tempfile.TemporaryDirectory() as directory, patch.object(codex, "UNREAD_QUEUE_TIMEOUT", .15):
            root = Path(directory)
            command = [sys.executable, "-u", "-c", inspect.getsource(stdio_peer) + "\nstdio_peer()",
                       directory, codex.UNKNOWN_SYSTEM_COMMAND]
            panel = codex.Panel(command, "fixture")
            try:
                panel.send(START)
                (root / "release").touch()
                with panel.condition:
                    self.assertTrue(panel.condition.wait_for(lambda: panel.detached, timeout=5))
                panel.drain(timeout=5)
                self.assertTrue((root / "finished").exists())
                self.assertFalse(panel.turns.active)
                self.assertEqual(0, panel.size)
            finally:
                panel.end("test finished")
                panel.process.wait(timeout=5)
                panel.process.stdin.close()
                panel.process.stdout.close()

    def test_close_before_start_reply_drains_only_v1(self):
        for marker in ("1", codex.UNKNOWN_SYSTEM_COMMAND, "2"):
            with self.subTest(marker=marker), tempfile.TemporaryDirectory() as directory:
                root = Path(directory)
                urls = Queue()
                command = [sys.executable, "-u", "-c", inspect.getsource(stdio_peer) + "\nstdio_peer()", directory, marker]
                worker = threading.Thread(target=codex.serve, args=(command, "fixture", lambda url: urls.put(url) or True),
                                          daemon=True)
                worker.start()
                url = urlsplit(urls.get(timeout=5))

                def post(api, body=None):
                    conn = http.client.HTTPConnection(url.hostname, url.port, timeout=5)
                    try:
                        conn.request("POST", "/api/" + api, json.dumps(body or {}), {
                            "Content-Type": "application/json", "Origin": "http://" + url.netloc,
                            "Authorization": "Bearer " + url.fragment})
                        response = conn.getresponse()
                        self.assertEqual(200, response.status)
                        return json.loads(response.read())
                    finally:
                        conn.close()

                try:
                    post("open")
                    self.assertEqual(codex.STDIO_V2 if marker == "2" else codex.STDIO_V1,
                                     b"".join(map(base64.b64decode, post("events")["wire"])))
                    post("send", START)
                    for _ in range(200):
                        if (root / "sent").exists():
                            break
                        time.sleep(.01)
                    self.assertTrue((root / "sent").exists())
                    post("close")
                    if marker != "2":
                        (root / "release").touch()
                    worker.join(3)
                    self.assertFalse(worker.is_alive())
                    self.assertEqual(marker != "2", (root / "finished").exists())
                finally:
                    (root / "release").touch()
                    worker.join(3)

    def test_matching_started_error_and_out_of_order_completion(self):
        tracker = codex.StdioTurns()

        def feed(obj):
            data = json.dumps(obj).encode() + b"\r\n"
            for i in range(0, len(data), 5):
                tracker.feed(data[i:i + 5])

        started = {"method": "turn/started", "params": {"threadId": "t", "turn": {"id": "owned"}}}
        completed = {**started, "method": "turn/completed"}
        tracker.pending[1] = "t"
        feed({"id": 7, "error": {"code": -32600}})
        feed({"method": "turn/started", "params": {"threadId": "other", "turn": {"id": "other"}}})
        self.assertFalse(tracker.active)
        feed(started)
        self.assertEqual({1: ("t", "owned")}, tracker.active)
        feed({"id": 1, "error": {"code": -32600}})
        self.assertFalse(tracker.active or tracker.pending)
        tracker.pending[2] = "t"
        feed(completed)
        feed({"id": 2, "result": {"turn": {"id": "owned", "status": "inProgress"}}})
        self.assertFalse(tracker.active or tracker.pending)

    def test_no_response_and_stuck_turn_have_separate_deadlines(self):
        panel = codex.Panel.__new__(codex.Panel)
        panel.condition = threading.Condition()
        panel.closed = False
        panel.turns = codex.StdioTurns()
        panel.turns.pending[1] = "t"
        start = time.monotonic()
        panel.drain(pending_timeout=.04, timeout=1)
        self.assertLess(time.monotonic() - start, .8)
        panel.turns.active[2] = ("t", "busy")
        start = time.monotonic()
        panel.drain(pending_timeout=.001, timeout=.05)
        self.assertGreaterEqual(time.monotonic() - start, .04)
        self.assertLess(time.monotonic() - start, .8)

    def test_same_thread_notification_cannot_consume_an_unanswered_start(self):
        tracker = codex.StdioTurns()
        tracker.pending[1] = "t"

        def event(kind, turn):
            tracker.feed(json.dumps({"method": "turn/" + kind,
                                     "params": {"threadId": "t", "turn": {"id": turn}}}).encode() + b"\n")

        event("started", "earlier")
        event("completed", "earlier")
        self.assertEqual({1: "t"}, tracker.pending)
        self.assertFalse(tracker.active)
        tracker.feed(b'{"id":1,"result":{"turn":{"id":"ours","status":"inProgress"}}}\n')
        self.assertEqual({1: ("t", "ours")}, tracker.active)
        event("completed", "ours")
        self.assertFalse(tracker.active or tracker.pending or tracker.completed)
