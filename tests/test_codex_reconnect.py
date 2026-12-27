"""Exercise the actual local panel endpoint against an ephemeral SSH stand-in."""
import base64
import http.client
import inspect
import json
from pathlib import Path
import sys
import tempfile
import threading
import unittest
from queue import Queue
from urllib.parse import urlsplit

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "scripts/linux"))
import remotedesk_codex as codex


def peer():
    import json, sys
    from pathlib import Path
    root = Path(sys.argv[1])
    with (root / "sessions").open("a") as file:
        file.write("open\n")
    src = sys.stdin.buffer
    assert src.readline() == b"GET / HTTP/1.1\r\n"
    while src.readline().strip():
        pass
    sys.stdout.buffer.write(b"RD-CODEX-STDIO/2\r\n")
    sys.stdout.buffer.flush()
    for line in src:
        msg = json.loads(line)
        with (root / "sent").open("a") as file:
            file.write(msg["method"] + "\n")
        if msg["method"] == "initialize":
            sys.exit(255)
        if msg["method"] == "thread/list":
            sys.exit(127)
        if msg["method"] == "turn/start":
            print(json.dumps({"id": msg["id"], "result": {"turn": {"id": "owned"}}}), flush=True)
            sys.exit(255)
        if msg["method"] == "thread/read":
            print(json.dumps({"id": msg["id"], "result": {"thread": {"id": "t"}}}), flush=True)


class CodexReconnectTests(unittest.TestCase):
    def launch(self, command):
        urls = Queue()
        worker = threading.Thread(target=codex.serve, args=(command, "fixture", lambda url: urls.put(url) or True),
                                  daemon=True)
        worker.start()
        self.addCleanup(self.join_worker, worker)
        return urlsplit(urls.get(timeout=10))

    def join_worker(self, worker):
        worker.join(timeout=5)
        self.assertFalse(worker.is_alive())

    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.root = Path(tmp.name)
        command = [sys.executable, "-u", "-c", inspect.getsource(peer) + "\npeer()", tmp.name]
        self.url = self.launch(command)
        self.addCleanup(self.post, "close", {})

    def post(self, path, obj, session=None, expected=200):
        conn = http.client.HTTPConnection(self.url.hostname, self.url.port, timeout=5)
        try:
            headers = {"Content-Type": "application/json", "Origin": "http://" + self.url.netloc,
                       "Authorization": "Bearer " + self.url.fragment}
            if session:
                headers["X-RemoteDesk-Session"] = session
            conn.request("POST", "/api/" + path, json.dumps(obj), headers)
            response = conn.getresponse()
            self.assertEqual(expected, response.status, path)
            data = response.read()
            return json.loads(data) if response.status == 200 else None
        finally:
            conn.close()

    def test_replay_one_lost_batch_and_replace_an_exited_link_without_replaying_writes(self):
        old = self.post("open", {})["accept"]
        self.post("reconnect", {"accept": old}, expected=409)
        initial = self.post("events", {"sequence": 0}, old)
        self.assertEqual(codex.STDIO_V2, b"".join(map(base64.b64decode, initial["wire"])))
        self.assertEqual(initial, self.post("events", {"sequence": 0}, old))
        self.post("events", {"sequence": 2}, old, expected=409)
        self.post("events", {}, old, expected=409)
        self.post("send", {"method": "initialized", "params": {}}, old)
        start = {"id": 1, "method": "turn/start", "params": {"threadId": "t", "input": []}}
        self.post("send", start, old)
        sequence = 1
        response = b""
        while True:
            packet = self.post("events", {"sequence": sequence}, old)
            self.assertEqual(packet, self.post("events", {"sequence": sequence}, old))
            response += b"".join(map(base64.b64decode, packet["wire"]))
            sequence += 1
            if packet["closed"]:
                self.assertTrue(packet["retryable"])
                break
        self.assertEqual("owned", json.loads(response)["result"]["turn"]["id"])
        self.post("reconnect", {"accept": "other"}, expected=409)
        new = self.post("reconnect", {"accept": old})["accept"]
        self.assertNotEqual(old, new)
        self.assertEqual(new, self.post("reconnect", {"accept": old})["accept"])
        self.post("send", start, old, expected=409)
        self.post("send", start, expected=409)
        self.post("events", {"sequence": 0}, old, expected=409)
        self.post("events", {"sequence": 0}, new)
        self.post("reconnect", {"accept": old}, expected=409)
        self.post("send", {"id": 2, "method": "thread/read", "params": {"threadId": "t"}}, new)
        last = self.post("events", {"sequence": 1}, new)
        self.assertEqual("t", json.loads(b"".join(map(base64.b64decode, last["wire"])))["result"]["thread"]["id"])
        self.assertEqual(["open", "open"], (self.root / "sessions").read_text().splitlines())
        self.assertEqual(["initialized", "turn/start", "thread/read"], (self.root / "sent").read_text().splitlines())

    def check_terminal_failure(self, failure, initialized):
        session = self.post("open", {})["accept"]
        self.post("events", {"sequence": 0}, session)
        if initialized:
            self.post("send", {"method": "initialized", "params": {}}, session)
        self.post("send", {"id": 1, "method": failure, "params": {}}, session)
        batch = self.post("events", {"sequence": 1}, session)
        self.assertTrue(batch["closed"])
        self.assertFalse(batch["retryable"])
        self.post("reconnect", {"accept": session}, expected=409)
        self.assertEqual(["open"], (self.root / "sessions").read_text().splitlines())

    def test_first_login_failure_does_not_repeat_authentication(self):
        self.check_terminal_failure("initialize", False)

    def test_missing_codex_after_login_is_not_retried(self):
        self.check_terminal_failure("thread/list", True)
