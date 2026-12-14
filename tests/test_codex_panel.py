import base64
import http.client
import inspect
import io
import json
from pathlib import Path
import sys
import threading
import unittest
from queue import Queue
from types import SimpleNamespace
from unittest.mock import Mock
from urllib.parse import urlsplit

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "scripts/linux"))
import remotedesk_codex as codex


def echo_server():
    """Small binary-only peer. A stray JSON line or an unmasked frame fails the test."""
    import sys, json, base64, hashlib
    stream, out = sys.stdin.buffer, sys.stdout.buffer
    assert stream.readline() == b"GET / HTTP/1.1\r\n"
    headers = dict(line.rstrip().split(b": ", 1) for line in iter(stream.readline, b"\r\n"))
    key = headers[b"Sec-WebSocket-Key"]
    assert len(base64.b64decode(key, validate=True)) == 16
    accept = base64.b64encode(hashlib.sha1(key + b"258EAFA5-E914-47DA-95CA-C5AB0DC85B11").digest())
    out.write(b"HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: " + accept + b"\r\n\r\n")
    out.flush()
    while first := stream.read(2):
        assert first[0] in (0x81, 0x8a) and first[1] & 128
        size = first[1] & 127
        if size >= 126:
            size = int.from_bytes(stream.read(2 if size == 126 else 8), "big")
        mask = stream.read(4)
        body = bytes(b ^ mask[i % 4] for i, b in enumerate(stream.read(size)))
        if first[0] == 0x8a:
            assert body == b"ping"
            continue
        msg = json.loads(body)
        data = json.dumps({"id": msg["id"], "result":msg["params"]}, ensure_ascii=False).encode()
        assert len(data) < 65536
        length = bytes([len(data)]) if len(data) < 126 else b"\x7e" + len(data).to_bytes(2, "big")
        out.write(b"\x81" + length + data)
        out.flush()


class CodexPanelTests(unittest.TestCase):
    def request(self, path):
        handler = codex.Handler.__new__(codex.Handler)
        panel = SimpleNamespace(token="local", claimed=True, events=lambda: b"{}", reason="SSH disconnected")
        handler.server = SimpleNamespace(authority="localhost", panel=panel)
        handler.request_version = "HTTP/1.1"
        handler.path = "/api/" + path
        handler.requestline = f"POST {handler.path} HTTP/1.1"
        handler.headers = http.client.HTTPMessage()
        for key, value in {"Host": "localhost", "Origin": "http://localhost", "Authorization": "Bearer local",
                           "Content-Type": "application/json", "Content-Length": "2"}.items():
            handler.headers[key] = value
        handler.rfile = io.BytesIO(b"{}")
        handler.wfile = io.BytesIO()
        return handler

    def test_closed_browser_does_not_retry_events_as_an_ssh_failure(self):
        for failure, writes in [(BrokenPipeError(), 1), (ConnectionResetError(), 2), (TimeoutError(), 2)]:
            with self.subTest(error=type(failure)):
                handler = self.request("events")
                handler.wfile = Mock()
                handler.wfile.write.side_effect = [None] * (writes - 1) + [failure]
                handler.do_POST()
                self.assertTrue(handler.close_connection)
                self.assertEqual(writes, handler.wfile.write.call_count)

    def test_broken_ssh_still_returns_the_disconnect_reason(self):
        handler = self.request("send")
        handler.server.panel.send = Mock(side_effect=BrokenPipeError())
        handler.do_POST()
        header, body = handler.wfile.getvalue().split(b"\r\n\r\n", 1)
        self.assertIn(b" 410 ", header)
        self.assertEqual("SSH disconnected", json.loads(body)["error"])

    def test_loopback_auth_protocol_and_close(self):
        urls = Queue()
        command = [sys.executable, "-u", "-c", inspect.getsource(echo_server) + "\necho_server()"]
        worker = threading.Thread(target=codex.serve, args=(command, "系统账号", lambda url: urls.put(url) or True), daemon=True)
        worker.start()
        endpoint = urlsplit(urls.get(timeout=10))
        self.assertEqual("127.0.0.1", endpoint.hostname)
        self.assertFalse(endpoint.query)
        origin = "http://" + endpoint.netloc
        headers = {"Authorization": "Bearer " + endpoint.fragment, "Origin": origin, "Content-Type": "application/json"}
        def post(path, body, override=None):
            connection = http.client.HTTPConnection(endpoint.hostname, endpoint.port, timeout=5)
            try:
                connection.request("POST", "/api/"+path, json.dumps(body), headers | (override or {}))
                response = connection.getresponse()
                return response.status, json.loads(response.read())
            finally:
                connection.close()
        try:
            self.assertEqual(403, post("open", {}, {"Origin":"https://unrelated.invalid"})[0])
            self.assertEqual(403, post("open", {}, {"Authorization":"Bearer wrong"})[0])
            self.assertEqual(403, post("open", {}, {"Host":"unrelated.invalid"})[0])
            status, info = post("open", {})
            self.assertEqual((200, "系统账号"), (status, info["label"]))
            self.assertEqual(20, len(base64.b64decode(info["accept"], validate=True)))
            status, batch = post("events", {})
            handshake = b"".join(map(base64.b64decode, batch["wire"]))
            self.assertIn(b"Sec-WebSocket-Accept: " + info["accept"].encode() + b"\r\n", handshake)
            self.assertEqual(409, post("open", {})[0])
            self.assertEqual(400, post("pong", base64.b64encode(b"x"*126).decode())[0])
            self.assertEqual(200, post("pong", base64.b64encode(b"ping").decode())[0])
            self.assertEqual(400, post("send", {"id":1,"method":"account/read","params":{}})[0])
            self.assertEqual(400, post("send", {"id":2,"method":"thread/resume","params":{"threadId":"t","config":{"x":True}}})[0])
            params = {"threadId":"t","input":[{"type":"text","text":"一行\n下一行"}],"model":"qa","effort":"high"}
            self.assertEqual(200, post("send", {"method":"turn/start","params":params,"id":3})[0])
            status, response = post("events", {})
            self.assertEqual(200, status)
            frame = b"".join(map(base64.b64decode, response["wire"]))
            self.assertEqual(b"\x81\x7e", frame[:2])
            self.assertEqual(len(frame)-4, int.from_bytes(frame[2:4], "big"))
            self.assertEqual({"id":3,"result":params}, json.loads(frame[4:]))
            self.assertFalse(response["closed"])
        finally:
            post("close", {})
            worker.join(7)
            self.assertFalse(worker.is_alive())

    def test_remote_launchers_and_session_handoff(self):
        for system in ("linux", "windows", "auto"):
            self.assertTrue(codex.remote_command(system))
        command = codex.remote_command("windows")
        script = base64.b64decode(command.split()[-1]).decode("utf-16le")
        self.assertIn("Get-AppxPackage -Name OpenAI.Codex", script)
        self.assertIn(r"app\resources\codex.exe", script)
        # Windows OpenSSH can hand the encoded command to cmd.exe with CRLF assets.
        crlf = script.replace("\r\n", "\n").replace("\n", "\r\n")
        self.assertLess(len(command.rsplit(" ", 1)[0]) + len(base64.b64encode(crlf.encode("utf-16le"))), 8100)
        self.assertEqual(["threadId"], codex.METHODS["thread/unsubscribe"])
        self.assertNotIn("sandbox", codex.METHODS["thread/start"])
        self.assertNotIn("approvalPolicy", codex.METHODS["turn/start"])

    def test_startup_reports_ssh_failures_even_before_browser_opens(self):
        for code, description in [(127, "找不到 Codex"), (255, "SSH 连接或登录失败"), (78, "后台服务未就绪")]:
            with self.subTest(code=code):
                panel = codex.Panel([sys.executable, "-c", f"raise SystemExit({code})"], "test")
                try:
                    batch = json.loads(panel.events())
                    self.assertTrue(batch["closed"])
                    self.assertIn(description, batch["error"])
                finally:
                    panel.end("test complete")
                    panel.process.wait(timeout=3)
                    panel.process.stdin.close()
                    panel.process.stdout.close()
