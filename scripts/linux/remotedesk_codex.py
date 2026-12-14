"""Private browser UI for one authenticated SSH stdio session."""
import base64
import collections
import hashlib
import hmac
import json
import os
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
FILES = {"index.html": "text/html", "app.js": "application/javascript", "wire.js": "application/javascript", "style.css": "text/css"}
METHODS = json.loads((ASSETS / "protocol.json").read_text(encoding="utf-8"))
MAX_FRAME = 8 * 1024 * 1024
UNKNOWN_SYSTEM_COMMAND = "codex -c thread_unload_delay_secs=1 app-server"


def remote_command(system):
    if system == "windows":
        script = (ASSETS / "launch-windows.ps1").read_text(encoding="utf-8")
        return "powershell.exe -NoProfile -NonInteractive -EncodedCommand " + base64.b64encode(script.encode("utf-16le")).decode("ascii")
    if system == "linux":
        return "sh -c " + shlex.quote((ASSETS / "launch-linux.sh").read_text(encoding="utf-8"))
    return UNKNOWN_SYSTEM_COMMAND


def client_frame(opcode, data):
    size = len(data)
    length = bytes([128 | size]) if size < 126 else (
        b"\xfe" + size.to_bytes(2, "big") if size <= 65535 else b"\xff" + size.to_bytes(8, "big"))
    mask = secrets.token_bytes(4)
    masked = bytes(value ^ mask[index % 4] for index, value in enumerate(data))
    return bytes([0x80 | opcode]) + length + mask + masked


class Panel:
    def __init__(self, command, label, *, system="auto"):
        self.label = label
        self.system = system
        self.token = secrets.token_urlsafe(32)
        key = base64.b64encode(secrets.token_bytes(16)).decode("ascii")
        self.accept = base64.b64encode(hashlib.sha1((key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11").encode("ascii")).digest()).decode("ascii")
        self.condition = threading.Condition()
        self.writer = threading.Lock()
        self.messages = collections.deque()
        self.size = 0
        self.closed = False
        self.reason = ""
        self.claimed = False
        self.stdio = command[-1] == UNKNOWN_SYSTEM_COMMAND
        self.last_visit = time.monotonic()
        self.process = subprocess.Popen(command, stdin=subprocess.PIPE, stdout=subprocess.PIPE)
        if self.stdio:
            marker = b"RD-CODEX-STDIO/1\r\n"
            self.messages.append(marker)
            self.size = len(marker)
        threading.Thread(target=self.read_output, daemon=True).start()
        if self.stdio:
            return
        try:
            self.write((f"GET / HTTP/1.1\r\nHost: localhost\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n"
                        f"Sec-WebSocket-Key: {key}\r\nSec-WebSocket-Version: 13\r\n\r\n").encode("ascii"))
        except OSError:
            pass  # read_output reports SSH's specific exit status.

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
        first = not self.stdio
        try:
            while True:
                chunk = os.read(self.process.stdout.fileno(), 32768)
                if not chunk:
                    try:
                        code = self.process.wait(timeout=1)
                        if code == 127:
                            reason = "SSH 已连接，但此系统账号找不到 Codex。请安装 Codex CLI 或 VS Code 的 Codex 扩展。"
                        elif code == 78:
                            reason = "远端 Codex 后台服务未就绪。请在目标账号的普通终端运行 codex app-server daemon start，并确认该版本支持 app-server proxy。"
                        elif code == 255:
                            reason = "SSH 连接或登录失败。请在此设备的 SSH 终端核对主机指纹、账号和端口后重试。"
                            if self.system == "windows":
                                reason += "Windows 没有登录密码时，请到目标电脑「被控端 → SSH 登录」核对 Windows 用户名并授权本机 SSH 公钥。"
                    except subprocess.TimeoutExpired:
                        pass
                    break
                if first:
                    self.stdio = chunk.startswith(b"R")
                    first = False
                with self.condition:
                    self.condition.wait_for(lambda: self.closed or self.size < MAX_FRAME)
                    if self.closed:
                        return
                    self.messages.append(chunk)
                    self.size += len(chunk)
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
        encoded = json.dumps(msg, separators=(",", ":"), ensure_ascii=False).encode()
        self.write(encoded + b"\n" if self.stdio else client_frame(1, encoded))

    def write(self, data):
        with self.writer:
            if self.closed:
                raise BrokenPipeError()
            self.process.stdin.write(data)
            self.process.stdin.flush()

    def events(self):
        with self.condition:
            self.condition.wait_for(lambda: self.closed or self.messages, timeout=15)
            batch, total = [], 0
            while self.messages and total < 256 * 1024:
                frame = self.messages.popleft()
                batch.append(base64.b64encode(frame).decode("ascii"))
                total += len(frame)
            self.size -= total
            self.condition.notify_all()
            return json.dumps({"wire": batch, "closed": self.closed and not self.messages,
                               "error": self.reason}, separators=(",", ":")).encode()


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
        try:
            self.end_headers()
            self.wfile.write(data)
        except (ConnectionError, TimeoutError):
            # A tab can close during the events poll. Do not report its socket
            # as an SSH failure or attempt another response on that socket.
            self.close_connection = True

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
                return self.respond(200, json.dumps({"label": panel.label, "accept": panel.accept}).encode())
            if not panel.claimed:
                return self.respond(409)
            if self.path == "/api/events":
                return self.respond(200, panel.events())
            if self.path == "/api/close":
                panel.end("已断开")
            elif self.path == "/api/send":
                panel.send(msg)
            elif self.path == "/api/pong":
                if panel.stdio or not isinstance(msg, str) or len(msg) > 168:
                    return self.respond(400)
                data = base64.b64decode(msg, validate=True)
                if len(data) > 125:
                    return self.respond(400)
                panel.write(client_frame(10, data))
            else:
                return self.respond(404)
        except (ValueError, TypeError, UnicodeError, RecursionError):
            return self.respond(400)
        except OSError:
            return self.respond(410, json.dumps({"error": panel.reason or "SSH 已断开，请核对目标系统、SSH 登录和 Codex 安装。"}).encode())
        self.respond(200)


def serve(command, label, opener=webbrowser.open, *, system="auto"):
    with ThreadingHTTPServer(("127.0.0.1", 0), Handler) as server:
        server.authority = f"127.0.0.1:{server.server_port}"
        panel = server.panel = Panel(command, label, system=system)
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
    serve([route[0], *options, *route[1:], remote_command(system)], label, system=system)


if __name__ == "__main__":
    try:
        main(sys.argv[1:])
    except (OSError, ValueError, KeyboardInterrupt) as exc:
        print(str(exc), file=sys.stderr)
        sys.exit(1)
