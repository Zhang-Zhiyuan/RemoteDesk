import http.client
import json
from pathlib import Path
import sys
import threading
import unittest
from queue import Queue
from urllib.parse import urlsplit

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "scripts/linux"))
import remotedesk_codex as codex


class CodexPanelTests(unittest.TestCase):
    def test_loopback_auth_protocol_and_close(self):
        urls = Queue()
        command = [sys.executable, "-u", "-c",
                   "import sys,json\nfor line in sys.stdin.buffer:\n"
                   " msg=json.loads(line); print(json.dumps({'id':msg['id'],'result':msg['params']}),flush=True)"]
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
            self.assertEqual((200, {"label":"系统账号"}), post("open", {}))
            self.assertEqual(409, post("open", {})[0])
            self.assertEqual(400, post("send", {"id":1,"method":"account/read","params":{}})[0])
            self.assertEqual(400, post("send", {"id":2,"method":"thread/resume","params":{"threadId":"t","config":{"x":True}}})[0])
            params = {"threadId":"t","input":[{"type":"text","text":"一行\n下一行"}],"model":"qa","effort":"high"}
            self.assertEqual(200, post("send", {"method":"turn/start","params":params,"id":3})[0])
            status, response = post("events", {})
            self.assertEqual(200, status)
            self.assertEqual([{"id":3,"result":params}], response["messages"])
            self.assertFalse(response["closed"])
        finally:
            post("close", {})
            worker.join(7)
            self.assertFalse(worker.is_alive())

    def test_remote_launchers_and_session_handoff(self):
        for system in ("linux", "windows", "auto"):
            self.assertTrue(codex.remote_command(system))
        self.assertEqual(["threadId"], codex.METHODS["thread/unsubscribe"])
        self.assertNotIn("sandbox", codex.METHODS["thread/start"])
        self.assertNotIn("approvalPolicy", codex.METHODS["turn/start"])

    def test_startup_reports_ssh_failures_even_before_browser_opens(self):
        for code, description in [(127, "找不到 Codex"), (255, "SSH 连接或登录失败")]:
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
