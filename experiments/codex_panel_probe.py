"""Run two browser panels against one isolated Codex over real direct and relayed SSH in WSL."""
import argparse
import asyncio
import json
from pathlib import Path
import secrets
import shlex
import shutil
import subprocess
import tempfile
import threading
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

import owned_ssh_fixture
import remotedesk_codex as panel
import remotedesk_linux_relay as relay
import remotedesk_linux_ssh as ssh


class Model(BaseHTTPRequestHandler):
    def log_message(self, *args):
        pass

    def do_GET(self):
        self.send_response(200)
        self.send_header("Content-Type", "application/json")
        self.end_headers()
        self.wfile.write(b'{"data":[]}')

    def do_POST(self):
        size = int(self.headers.get("Content-Length", 0))
        data = self.rfile.read(size)
        if self.headers.get("Content-Encoding") == "zstd":
            import subprocess
            data = subprocess.run(["zstd", "-qd", "-c"], input=data, capture_output=True, check=True).stdout
        request = json.loads(data)
        effort = (request.get("reasoning") or {}).get("effort")
        with self.server.lock:
            self.server.calls.append({"model": request.get("model"), "effort": effort})
            self.server.report.write_text(json.dumps(self.server.calls))
        self.send_response(200)
        self.send_header("Content-Type", "text/event-stream")
        self.end_headers()
        ident = "msg_" + secrets.token_hex(4)
        rid = "resp_" + secrets.token_hex(4)
        answer = "远端会话验证通过。"
        part = {"type":"output_text","text":answer,"annotations":[]}
        item = {"id":ident,"type":"message","role":"assistant","status":"completed","content":[part]}
        response = {"id":rid,"object":"response","model":request.get("model"),"status":"in_progress","output":[]}
        events = [("response.created", {"response":response}),
                  ("response.output_item.added", {"output_index":0,"item":dict(item,status="in_progress",content=[])}),
                  ("response.content_part.added", {"item_id":ident,"output_index":0,"content_index":0,"part":dict(part,text="")}),
                  ("response.output_text.delta", {"item_id":ident,"output_index":0,"content_index":0,"delta":answer}),
                  ("response.output_text.done", {"item_id":ident,"output_index":0,"content_index":0,"text":answer}),
                  ("response.content_part.done", {"item_id":ident,"output_index":0,"content_index":0,"part":part}),
                  ("response.output_item.done", {"output_index":0,"item":item}),
                  ("response.completed", {"response":dict(response,status="completed",output=[item],usage={"input_tokens":3,"output_tokens":4,"total_tokens":7})})]
        for seq, (kind, event) in enumerate(events):
            self.wfile.write(("event: " + kind + "\ndata: " + json.dumps(dict(event,type=kind,sequence_number=seq)) + "\n\n").encode())
            self.wfile.flush()


async def run(destination):
    destination.mkdir(parents=True, exist_ok=True)
    cache = Path.home() / ".cache"
    cache.mkdir(exist_ok=True)
    with tempfile.TemporaryDirectory(prefix="rd-codex-probe-", dir=cache) as private, ThreadingHTTPServer(("127.0.0.1", 0), Model) as model:
        root = Path(private)
        home = root / "account"
        home.mkdir()
        workspace = root / "project"
        workspace.mkdir()
        (home / "config.toml").write_text(f'''model = "gpt-5.4"
model_provider = "test"
model_reasoning_effort = "medium"
[model_providers.test]
name = "Local test responder"
base_url = "http://127.0.0.1:{model.server_port}/v1"
wire_api = "responses"
supports_websockets = false
''')
        model.report, model.calls, model.lock = destination / "model-calls.json", [], threading.Lock()
        threading.Thread(target=model.serve_forever, daemon=True).start()
        # Initialize the test account once before opening multiple app-server processes.
        import os
        binary = shutil.which("codex") or str(Path.home() / ".local/bin/codex")
        with subprocess.Popen([binary, "app-server"], cwd=workspace, env=dict(os.environ, CODEX_HOME=str(home)),
                              stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.DEVNULL) as warm:
            warm.stdin.write(b'{"id":1,"method":"initialize","params":{"clientInfo":{"name":"probe","version":"1"}}}\n')
            warm.stdin.flush()
            if "result" not in json.loads(warm.stdout.readline()):
                raise RuntimeError("Isolated Codex initialization failed")
            warm.stdin.close()
            warm.wait(timeout=10)
        fixture = asyncio.create_task(owned_ssh_fixture.run(root, codex_home=home))
        try:
            for _ in range(400):
                if fixture.done():
                    await fixture
                    raise RuntimeError("SSH target stopped")
                if (root / "connection.json").exists():
                    break
                await asyncio.sleep(.05)
            info = json.loads((root / "connection.json").read_text())
            (destination / "fixture-location.txt").write_text(str(root))
            route = relay.RelayOptions("127.0.0.1", info["port"], info["token"], info["tlsCertificateSha256"], info["deviceId"])
            async def proxy(reader, writer):
                peer = None
                try:
                    remote, peer = await ssh.connect_ssh(route, info["deviceKey"], allow_lan=False)
                    async def copy(source, sink):
                        while data := await source.read(65536):
                            sink.write(data)
                            await sink.drain()
                    tasks = [asyncio.create_task(copy(reader, peer)), asyncio.create_task(copy(remote, writer))]
                    _, pending = await asyncio.wait(tasks, return_when=asyncio.FIRST_COMPLETED)
                    for task in pending: task.cancel()
                    await asyncio.gather(*tasks, return_exceptions=True)
                finally:
                    writer.close()
                    if peer: peer.close()
            bridge = await asyncio.start_server(proxy, "127.0.0.1", 0)
            async with bridge:
                known = root / "known_hosts"
                known.write_text("owned-target " + info["sshHostKeyPublic"] + "\n")
                common = [shutil.which("ssh"), "-F", "/dev/null", "-T", "-o", "HostKeyAlias=owned-target", "-o", "StrictHostKeyChecking=yes",
                          "-o", "UserKnownHostsFile=" + str(known), "-o", "BatchMode=yes", "-i", info["linuxKeyPath"], "-l", info["sshUsername"]]
                # The target has an isolated CODEX_HOME. Open conversations in the empty project.
                for name, port in (("direct", info["sshPort"]), ("relay", bridge.sockets[0].getsockname()[1])):
                    command = [*common, "-p", str(port), "--", "127.0.0.1", "cd " + shlex.quote(str(workspace)) + " && " + panel.remote_command("linux")]
                    def start(url, name=name):
                        (destination / (name + ".url")).write_text(url)
                        return True
                    threading.Thread(target=panel.serve, args=(command, "QA · " + name, start), daemon=True).start()
                (destination / "workspace.txt").write_text(str(workspace))
                print("Direct SSH and TLS relay ready. Test workspace and panel links are in the chosen output directory.", flush=True)
                for _ in range(2400):
                    if (destination / "stop").exists():
                        break
                    await asyncio.sleep(.25)
        finally:
            (root / "stop").touch()
            await fixture
            model.shutdown()


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("--output", type=Path, required=True)
    asyncio.run(run(parser.parse_args().output.resolve()))
