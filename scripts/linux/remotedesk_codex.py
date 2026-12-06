"""Private browser UI for one authenticated SSH stdio session."""
import base64
import collections
import hmac
import json
from pathlib import Path
import secrets
import shlex
import shutil
import subprocess
import sys
import threading
import time
import webbrowser
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer


ASSETS = Path(__file__).resolve().with_name("codex")
if not ASSETS.is_dir():
    ASSETS = Path(__file__).resolve().parents[2] / "src/RemoteDesk.Codex"
FILES = {"index.html": "text/html", "app.js": "application/javascript", "style.css": "text/css"}
METHODS = json.loads((ASSETS / "protocol.json").read_text(encoding="utf-8"))
MAX_FRAME = 8 * 1024 * 1024


def remote_command(system):
    if system == "windows":
        script = (ASSETS / "launch-windows.ps1").read_text(encoding="utf-8")
        return "powershell.exe -NoProfile -NonInteractive -EncodedCommand " + base64.b64encode(script.encode("utf-16le")).decode("ascii")
    if system == "linux":
        return "sh -c " + shlex.quote((ASSETS / "launch-linux.sh").read_text(encoding="utf-8"))
    return "codex -c thread_unload_delay_secs=1 app-server"


class Panel:
    def __init__(self, command, label):
        self.label = label
        self.token = secrets.token_urlsafe(32)
        self.condition = threading.Condition()
        self.writer = threading.Lock()
        self.messages = collections.deque()
        self.size = 0
        self.closed = False
        self.reason = ""
        self.claimed = False
        self.last_visit = time.monotonic()
        self.process = subprocess.Popen(command, stdin=subprocess.PIPE, stdout=subprocess.PIPE)
        threading.Thread(target=self.read_output, daemon=True).start()

    def end(self, reason):
        with self.condition:
            if self.closed:
                return
            self.closed, self.reason = True, reason
            self.condition.notify_all()
        if self.process.poll() is None:
            self.process.terminate()

    def read_output(self):
        reason = "远端 Codex 已退出。请确认目标系统账号已安装 Codex，并在其环境中登录。"
        try:
            while True:
                line = self.process.stdout.readline(MAX_FRAME + 1)
                if not line:
                    try:
                        code = self.process.wait(timeout=1)
                        if code == 127:
                            reason = "SSH 已连接，但此系统账号找不到 Codex。请安装 Codex CLI 或 VS Code 的 Codex 扩展。"
                        elif code == 255:
                            reason = "SSH 连接或登录失败。请在此设备的 SSH 终端核对主机指纹、账号和端口后重试。"
                    except subprocess.TimeoutExpired:
                        pass
                    break
                if len(line) > MAX_FRAME:
                    reason = "远端返回的单条消息过大。请在目标电脑查看此轮记录。"
                    break
                if not isinstance(json.loads(line), dict):
                    raise ValueError("Unexpected Codex frame")
                with self.condition:
                    self.condition.wait_for(lambda: self.closed or (len(self.messages) < 128 and self.size + len(line) <= MAX_FRAME))
                    if self.closed:
                        return
                    self.messages.append(line)
                    self.size += len(line)
                    self.condition.notify_all()
        except (OSError, ValueError, RecursionError):
            reason = "SSH 输出不符合 Codex 协议。请核对目标系统和 Codex 版本。"
        finally:
            self.end(reason)

    def send(self, msg):
        if not isinstance(msg, dict):
            raise ValueError()
        if "method" in msg:
            keys = METHODS.get(msg["method"])
            params = msg.get("params", {})
            if keys is None or not isinstance(params, dict) or set(params).difference(keys):
                raise ValueError()
        elif "id" not in msg or ("result" in msg) == ("error" in msg):
            raise ValueError()
        encoded = json.dumps(msg, separators=(",", ":"), ensure_ascii=False).encode() + b"\n"
        with self.writer:
            if self.closed:
                raise BrokenPipeError()
            self.process.stdin.write(encoded)
            self.process.stdin.flush()

    def events(self):
        with self.condition:
            self.condition.wait_for(lambda: self.closed or self.messages, timeout=15)
            batch, total = [], 0
            while self.messages and total < 256 * 1024:
                frame = self.messages.popleft()
                batch.append(frame.strip())
                total += len(frame)
            self.size -= total
            self.condition.notify_all()
            return (b'{"messages":[' + b",".join(batch) + b'],"closed":' +
                    json.dumps(self.closed and not self.messages).encode() + b',"error":' +
                    json.dumps(self.reason).encode() + b"}")


class Handler(BaseHTTPRequestHandler):
    def log_message(self, *args):
        pass

    def setup(self):
        super().setup()
        self.connection.settimeout(25)

    def respond(self, status, data=b"{}", mime="application/json"):
        self.send_response(status)
        for name, value in (("Content-Type", mime + "; charset=utf-8"), ("Content-Length", str(len(data))),
                            ("Cache-Control", "no-store"), ("X-Content-Type-Options", "nosniff"),
                            ("Content-Security-Policy", "frame-ancestors 'none'"), ("Referrer-Policy", "no-referrer")):
            self.send_header(name, value)
        self.end_headers()
        self.wfile.write(data)

    def do_GET(self):
        name = "index.html" if self.path == "/" else self.path.removeprefix("/")
        if self.headers.get("Host") != self.server.authority or name not in FILES:
            return self.respond(404)
        self.respond(200, (ASSETS / name).read_bytes(), FILES[name])

    def do_POST(self):
        panel = self.server.panel
        if (self.headers.get("Host") != self.server.authority or self.headers.get("Origin") != "http://" + self.server.authority
                or not hmac.compare_digest(self.headers.get("Authorization", "").encode("latin1"), ("Bearer " + panel.token).encode())):
            return self.respond(403)
        if self.headers.get_content_type() != "application/json":
            return self.respond(415)
        try:
            size = int(self.headers.get("Content-Length", "0"))
            if size < 1 or size > 256 * 1024:
                return self.respond(413)
            msg = json.loads(self.rfile.read(size))
            panel.last_visit = time.monotonic()
            if self.path == "/api/open":
                with panel.condition:
                    if panel.claimed:
                        return self.respond(409)
                    panel.claimed = True
                return self.respond(200, json.dumps({"label": panel.label}).encode())
            if not panel.claimed:
                return self.respond(409)
            if self.path == "/api/events":
                return self.respond(200, panel.events())
            if self.path == "/api/close":
                panel.end("已断开")
            elif self.path == "/api/send":
                panel.send(msg)
            else:
                return self.respond(404)
        except (ValueError, TypeError, UnicodeError, RecursionError):
            return self.respond(400)
        except OSError:
            return self.respond(410, json.dumps({"error": panel.reason or "SSH 已断开，请核对目标系统、SSH 登录和 Codex 安装。"}).encode())
        self.respond(200)


def serve(command, label, opener=webbrowser.open):
    with ThreadingHTTPServer(("127.0.0.1", 0), Handler) as server:
        server.authority = f"127.0.0.1:{server.server_port}"
        panel = server.panel = Panel(command, label)
        try:
            if not opener("http://" + server.authority + "/#" + panel.token):
                raise OSError("无法打开本机浏览器。")
            server.timeout = 0.5
            while time.monotonic() - panel.last_visit < 180:
                server.handle_request()
                if panel.closed and panel.claimed:
                    # Deliver the final frames/exit reason even if SSH ended before the first poll.
                    if time.monotonic() - panel.last_visit > 3:
                        break
        finally:
            panel.end("已断开")
            try:
                panel.process.wait(timeout=3)
            except subprocess.TimeoutExpired:
                panel.process.kill()
                panel.process.wait()
            panel.process.stdin.close()
            panel.process.stdout.close()


def main(args):
    from remotedesk_linux_ssh import DirectTarget, validate_alias
    system, mode, *values = args
    if system not in ("linux", "windows", "auto"):
        raise ValueError("未知的目标系统。")
    if mode == "--direct" and len(values) == 3:
        target = DirectTarget.parse(*values)
        route = target.terminal_arguments()
        label = ((target.user + "@") if target.user else "") + target.host
    elif mode == "--alias" and len(values) == 1:
        label = validate_alias(values[0])
        route = [shutil.which("ssh") or "ssh", "-F", str(Path.home() / ".ssh/remotedesk_aliases.conf"), "--", label]
    else:
        raise ValueError("请选择 RemoteDesk 中的 SSH 目标。")
    options = ["-T", "-o", "RemoteCommand=none", "-o", "ClearAllForwardings=yes", "-o", "ForwardAgent=no", "-o", "ConnectTimeout=20"]
    serve([route[0], *options, *route[1:], remote_command(system)], label)


if __name__ == "__main__":
    try:
        main(sys.argv[1:])
    except (OSError, ValueError, KeyboardInterrupt) as exc:
        print(str(exc), file=sys.stderr)
        sys.exit(1)
