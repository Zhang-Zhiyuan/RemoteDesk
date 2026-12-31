"""Run two browser panels against one isolated Codex over real direct and relayed SSH in WSL."""
import argparse
import asyncio
import contextlib
import json
import os
from pathlib import Path
import secrets
import shlex
import shutil
import subprocess
import sys
import tempfile
import threading
import time
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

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
            zstd = ["wsl.exe", "--", "zstd"] if os.name == "nt" and not shutil.which("zstd") else ["zstd"]
            data = subprocess.run([*zstd, "-qd", "-c"], input=data, capture_output=True, check=True).stdout
        request = json.loads(data)
        effort = (request.get("reasoning") or {}).get("effort")
        images = sum(part.get("type") == "input_image" and str(part.get("image_url", "")).startswith("data:image/")
                     for item in request.get("input", []) if isinstance(item, dict)
                     for part in item.get("content", []) if isinstance(part, dict))
        with self.server.lock:
            self.server.calls.append({"model": request.get("model"), "effort": effort,
                                      "images": images,
                                      "receivedTier": request.get("service_tier")})
            self.server.report.write_text(json.dumps(self.server.calls))
        # QA can hold a reply until after all of its submitting clients have exited.
        wait_file = self.server.report.parent / "hold-reply"
        deadline = time.monotonic() + 180
        while wait_file.exists() and time.monotonic() < deadline:
            time.sleep(.1)
        # An interrupted turn closes its response socket before QA releases the hold.
        with contextlib.suppress(BrokenPipeError, ConnectionResetError):
            self.reply(request)

    def reply(self, request):
        self.send_response(200)
        self.send_header("Content-Type", "text/event-stream")
        self.end_headers()
        ident = "msg_" + secrets.token_hex(4)
        rid = "resp_" + secrets.token_hex(4)
        answer = self.server.answer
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


async def run(destination, disconnect_test=False, preview_image=None):
    import owned_ssh_fixture
    import remotedesk_codex as panel
    import remotedesk_linux_relay as relay
    import remotedesk_linux_ssh as ssh
    destination.mkdir(parents=True, exist_ok=True)
    cache = Path.home() / ".cache"
    cache.mkdir(exist_ok=True)
    # Hidden directories are deliberately ineligible for file previews.
    with tempfile.TemporaryDirectory(prefix="rd-codex-probe-", dir=Path.home() if preview_image else cache) as private, ThreadingHTTPServer(("127.0.0.1", 0), Model) as model:
        root = Path(private)
        home = root / "account"
        home.mkdir()
        workspace = root / "project"
        workspace.mkdir()
        model.answer = "远端会话验证通过。"
        if preview_image:
            shutil.copyfile(preview_image, workspace / "图 1.png")
            generated = workspace / ".codex/generated_images/turn"
            generated.mkdir(parents=True)
            shutil.copyfile(preview_image, generated / "_参考图 (1).png")
            model.answer += (f"\n\n![相对路径](图%201.png)\n\n[绝对路径]({workspace}/图%201.png)"
                             "\n\n![未转义的路径](.codex/generated_images/turn/_参考图 (1).png)"
                             "\n\n" r"![仅核对路径](C:\QA Project\.codex\generated_images\turn\_盘符 (1).png)"
                             f"\n\n[缺失图片]({workspace}/missing.png)")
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
        # Every daemon and thread in this fixture belongs to a unique test account directory.
        binary = shutil.which("codex") or str(Path.home() / ".local/bin/codex")
        fixture = asyncio.create_task(owned_ssh_fixture.run(root, codex_home=home))
        clients = {}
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
            connections = set()
            async def proxy(reader, writer):
                peer = None
                try:
                    connections.add(writer)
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
                    connections.discard(writer)
                    writer.close()
                    if peer: peer.close()
            bridge = await asyncio.start_server(proxy, "127.0.0.1", 0)
            # Stop accepting before terminating the clients. Waiting here for open
            # tunnels to drain would depend on those same clients exiting first.
            with contextlib.closing(bridge):
                known = root / "known_hosts"
                known.write_text("owned-target " + info["sshHostKeyPublic"] + "\n")
                common = [shutil.which("ssh"), "-F", "/dev/null", "-T", "-o", "HostKeyAlias=owned-target", "-o", "StrictHostKeyChecking=yes",
                          "-o", "UserKnownHostsFile=" + str(known), "-o", "BatchMode=yes", "-i", info["linuxKeyPath"], "-l", info["sshUsername"]]
                # The target has an isolated CODEX_HOME. Open conversations in the empty project.
                def launch(name, port):
                    command = [*common, "-p", str(port), "--", "127.0.0.1", "cd " + shlex.quote(str(workspace)) + " && " + panel.remote_command("linux")]
                    clients[name] = subprocess.Popen([sys.executable, __file__, "--client-url",
                        str(destination / (name + ".url")), *command], stdin=subprocess.DEVNULL)
                launch("direct", info["sshPort"])
                relay_port = bridge.sockets[0].getsockname()[1]
                if not disconnect_test:
                    launch("relay", relay_port)
                (destination / "workspace.txt").write_text(str(workspace))
                print("Direct SSH and TLS relay ready. Test workspace and panel links are in the chosen output directory.", flush=True)
                for _ in range(2400):
                    if (destination / "stop").exists():
                        break
                    # Interrupt the temporary relay socket only. The browser,
                    # local bridge, SSH target and test Codex daemon stay up.
                    drop = destination / "interrupt-relay"
                    if drop.is_file():
                        for writer in list(connections):
                            writer.close()
                        drop.unlink(missing_ok=True)
                    if disconnect_test:
                        if (destination / "kill-client").is_file() and clients["direct"].poll() is None:
                            clients["direct"].kill()
                        if clients["direct"].poll() is not None:
                            (destination / "client-exited").touch(exist_ok=True)
                        if "relay" not in clients and (destination / "open-relay").is_file():
                            launch("relay", relay_port)
                    await asyncio.sleep(.25)
        finally:
            (destination / "hold-reply").unlink(missing_ok=True)
            for name, child in clients.items():
                if child.poll() is None:
                    child.terminate()
                child.wait(timeout=10)
                (destination / (name + ".url")).unlink(missing_ok=True)
            (root / "stop").touch()
            await fixture
            subprocess.run([binary, "app-server", "daemon", "stop"], cwd=workspace,
                           env=dict(os.environ, CODEX_HOME=str(home)), capture_output=True, timeout=30)
            model.shutdown()


if __name__ == "__main__":
    if sys.argv[1:2] == ["--client-url"]:
        sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "scripts/linux"))
        import remotedesk_codex as panel
        url_path = Path(sys.argv[2])
        panel.serve(sys.argv[3:], "QA · " + url_path.stem, lambda url: url_path.write_text(url) > 0)
        sys.exit(0)
    parser = argparse.ArgumentParser()
    parser.add_argument("--output", type=Path, required=True)
    parser.add_argument("--disconnect-test", action="store_true", help="Open the relay only on request, after detaching the first viewer")
    parser.add_argument("--preview-image", type=Path, help="Use a test PNG for relative and absolute SSH preview links")
    options = parser.parse_args()
    asyncio.run(run(options.output.resolve(), options.disconnect_test, options.preview_image))
