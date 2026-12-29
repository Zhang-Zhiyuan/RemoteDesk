"""Private browser UI for one authenticated SSH target at a time."""
import base64
import collections
import hashlib
import hmac
import json
import os
from pathlib import Path
import re
import secrets
import shlex
import shutil
import subprocess
import sys
import threading
import time
import webbrowser
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from socketserver import TCPServer


ASSETS = Path(__file__).resolve().with_name("codex")
if not ASSETS.is_dir():
    ASSETS = Path(__file__).resolve().parents[2] / "src/RemoteDesk.Codex"
FILES = {"index.html": "text/html", "app.js": "application/javascript", "wire.js": "application/javascript",
         "quota.js": "application/javascript",
         "questions.js": "application/javascript",
         "images.js": "application/javascript", "markdown-it.min.js": "application/javascript",
         "prism.min.js": "application/javascript", "syntax-worker.js": "application/javascript",
         "markdown.js": "application/javascript", "style.css": "text/css"}
METHODS = json.loads((ASSETS / "protocol.json").read_text(encoding="utf-8"))
MAX_FRAME = 8 * 1024 * 1024
MAX_CONTROL_LINE = 256 * 1024
MAX_IMAGE_TURN = 2 * 1024 * 1024
MAX_IMAGE_URL = 448 * 1024
UNREAD_QUEUE_TIMEOUT = 15
UNKNOWN_SYSTEM_COMMAND = "codex -c thread_unload_delay_secs=1 app-server"
STDIO_V1 = b"RD-CODEX-STDIO/1\r\n"
STDIO_V2 = b"RD-CODEX-STDIO/2\r\n"


def unique_json_fields(pairs):
    # Reject ambiguous envelope and parameter names before dict conversion.
    fields = dict(pairs)
    if len(fields) != len(pairs):
        raise ValueError()
    return fields


def check_quota_request(msg, params):
    # Quota RPCs must be acknowledged. Do not accept notifications, null
    # identifiers or optional authorization fields supplied by the page.
    if (set(msg) != {"method", "params", "id"} or type(msg["id"]) is not int
            or not 0 < msg["id"] <= 9007199254740991):
        raise ValueError()
    if msg["method"] == "account/rateLimits/read":
        return
    key = params.get("idempotencyKey")
    if not isinstance(key, str) or not re.fullmatch(
            r"[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}", key, re.I):
        raise ValueError()
    if "creditId" in params:
        credit = params["creditId"]
        if (not isinstance(credit, str) or not credit.strip() or len(credit.encode("utf-16-le")) > 1024
                or re.search(r"[\x00-\x1f\x7f-\x9f]", credit)):
            raise ValueError()


def check_turn_input(parts, size):
    """Only inline, locally encoded images. Never accept remote paths or URLs."""
    if not isinstance(parts, list) or len(parts) > 5:
        raise ValueError()
    pictures = text = 0
    for part in parts:
        if not isinstance(part, dict):
            raise ValueError()
        if part.get("type") == "text":
            text += 1
            if (text > 1 or set(part).difference({"type", "text", "text_elements"})
                    or not isinstance(part.get("text"), str) or len(part["text"]) > 32000
                    or part.get("text_elements", []) != []):
                raise ValueError()
            continue
        pictures += 1
        url = part.get("url")
        if (pictures > 4 or part.get("type") != "image" or set(part) != {"type", "url"}
                or not isinstance(url, str) or len(url) > MAX_IMAGE_URL):
            raise ValueError()
        mime, _, payload = url.partition(",")
        signature = {"data:image/jpeg;base64": b"\xff\xd8\xff", "data:image/png;base64": b"\x89PNG\r\n\x1a\n"}.get(mime)
        if not signature or len(payload) % 4 or not base64.b64decode(payload, validate=True).startswith(signature):
            raise ValueError()
        size -= len(url)
    if size > MAX_CONTROL_LINE:
        raise ValueError()


def remote_command(system):
    if system == "windows":
        source = (ASSETS / "launch-windows.ps1").read_text(encoding="utf-8-sig")
        # Keep the encoded command below the Windows SSH shell's 8191-character limit.
        script = "\n".join(line.strip() for line in source.splitlines() if line.strip() and not line.strip().startswith("#"))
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


class StdioTurns:
    """Track only turns submitted by this panel to a private v1 server."""
    def __init__(self):
        self.pending = {}  # request id -> thread id
        self.active = {}   # request id -> (thread id, turn id)
        self.completed = set()
        self.line = bytearray()
        self.skip = False

    def feed(self, data):
        if not self.pending and not self.active:
            self.line.clear()
            self.skip = False
            return
        # SSH chunks can split or combine JSON lines. Never accumulate a
        # giant image while draining output for a browser that has gone away.
        for part in data.splitlines(keepends=True):
            if len(self.line) + len(part) > MAX_CONTROL_LINE:
                self.skip = True
            if not self.skip:
                self.line.extend(part)
            if part.endswith(b"\n"):
                if not self.skip:
                    self.observe()
                self.line.clear()
                self.skip = False

    def observe(self):
        try:
            msg = json.loads(self.line)
            method = msg.get("method")
            if method in ("turn/started", "turn/completed"):
                params = msg["params"]
                thread, turn = params["threadId"], params["turn"]["id"]
                if not isinstance(turn, str) or not turn:
                    return
                if method == "turn/started":
                    # A thread notification is provisional. Keep the request
                    # until its own reply identifies which turn was submitted.
                    pair = (thread, turn)
                    if pair not in self.completed and pair not in self.active.values():
                        for key, target in self.pending.items():
                            if target == thread and key not in self.active:
                                self.active[key] = pair
                                break
                else:
                    for key, pair in list(self.active.items()):
                        if pair == (thread, turn):
                            del self.active[key]
                    if thread in self.pending.values() and len(self.completed) < 64:
                        self.completed.add((thread, turn))
            elif "method" not in msg and "id" in msg:
                key = msg["id"]
                if key not in self.pending:
                    return
                thread = self.pending.pop(key)
                self.active.pop(key, None)
                turn = (msg.get("result") or {}).get("turn") or {}
                if turn.get("status") == "inProgress" and turn.get("id") and (thread, turn["id"]) not in self.completed:
                    self.active[key] = (thread, turn["id"])
            if not self.pending:
                self.completed.clear()
        except (ValueError, TypeError, AttributeError, KeyError, RecursionError):
            pass  # The browser handles malformed protocol messages.


class Panel:
    def __init__(self, command, label, *, system="auto", previous=None):
        self.label = label
        self.system = system
        self.token = previous.token if previous else secrets.token_urlsafe(32)
        self.previous_accept = previous.accept if previous else None
        self.command = command
        key = base64.b64encode(secrets.token_bytes(16)).decode("ascii")
        self.accept = base64.b64encode(hashlib.sha1((key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11").encode("ascii")).digest()).decode("ascii")
        self.condition = threading.Condition()
        self.writer = threading.Lock()
        self.poller = threading.Lock()
        self.last_sequence = -1
        self.last_batch = None
        self.retryable = False
        self.initialized = False
        self.closed_at = None
        self.messages = collections.deque()
        self.size = 0
        self.closed = False
        self.detached = False
        self.reason = ""
        self.claimed = previous is not None
        self.stdio = command[-1] == UNKNOWN_SYSTEM_COMMAND
        self.turns = StdioTurns() if self.stdio else None
        self.last_visit = time.monotonic()
        launch = command
        if previous and Path(command[0]).name in ("ssh", "ssh.exe"):
            # Never repeat interactive prompts or trust a new key on an automatic retry.
            launch = [command[0], "-o", "BatchMode=yes", "-o", "StrictHostKeyChecking=yes", *command[1:]]
        self.process = subprocess.Popen(launch, stdin=subprocess.PIPE, stdout=subprocess.PIPE)
        if self.stdio:
            self.messages.append(STDIO_V1)
            self.size = len(STDIO_V1)
        threading.Thread(target=self.read_output, daemon=True).start()
        if self.stdio:
            return
        try:
            self.write((f"GET / HTTP/1.1\r\nHost: localhost\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n"
                        f"Sec-WebSocket-Key: {key}\r\nSec-WebSocket-Version: 13\r\n\r\n").encode("ascii"))
        except OSError:
            pass  # read_output reports SSH's specific exit status.

    def end(self, reason, retryable=False):
        with self.condition:
            if self.closed:
                return
            self.closed_at = time.monotonic()
            self.retryable = retryable and (self.initialized or self.previous_accept is not None)
            self.closed, self.reason = True, reason
            self.condition.notify_all()
        if self.process.poll() is None:
            self.process.terminate()

    def detach(self):
        with self.condition:
            self.detached = True
            self.messages.clear()
            self.size = 0
            self.condition.notify_all()

    def drain(self, pending_timeout=15, timeout=6 * 3600):
        # A daemon or v2 launcher owns its tasks independently. A private
        # v1 server still needs our SSH pipes until its accepted turns finish.
        with self.condition:
            if self.turns is None:
                return
            deadline = time.monotonic() + timeout
            self.condition.wait_for(lambda: self.closed or not self.turns.pending, min(pending_timeout, timeout))
            self.condition.wait_for(lambda: self.closed or not self.turns.active, deadline - time.monotonic())

    def read_output(self):
        reason = "远端 Codex 已退出。请确认目标系统账号已安装 Codex，并在其环境中登录。"
        first = not self.stdio
        prefix = b""
        retryable = False
        try:
            while True:
                chunk = os.read(self.process.stdout.fileno(), 32768)
                if not chunk:
                    try:
                        code = self.process.wait(timeout=1)
                        retryable = code not in (78, 127)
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
                    chunk = prefix + chunk
                    if chunk.startswith(b"R") and len(chunk) < len(STDIO_V1):
                        prefix = chunk
                        continue
                    self.stdio = chunk.startswith((STDIO_V1, STDIO_V2))
                    if chunk.startswith(STDIO_V1):
                        self.turns = StdioTurns()
                    first = False
                with self.condition:
                    if self.turns is not None:
                        self.turns.feed(chunk)
                    # An abruptly killed browser can miss pagehide. Once the
                    # event queue fills, don't block Codex until idle expiry.
                    if not self.condition.wait_for(lambda: self.closed or self.detached or self.size < MAX_FRAME,
                                                   timeout=UNREAD_QUEUE_TIMEOUT):
                        self.detach()
                    if self.closed:
                        return
                    if not self.detached:
                        self.messages.append(chunk)
                        self.size += len(chunk)
                    self.condition.notify_all()
        except (OSError, ValueError, RecursionError):
            reason = "SSH 输出不符合 Codex 协议。请核对目标系统和 Codex 版本。"
        finally:
            self.end(reason, retryable)

    def send(self, msg, request_size=0):
        if not isinstance(msg, dict):
            raise ValueError()
        if "method" in msg:
            keys = METHODS.get(msg["method"])
            params = msg.get("params", {})
            if keys is None or not isinstance(params, dict) or set(params).difference(keys):
                raise ValueError()
            if msg["method"].startswith("account/"):
                check_quota_request(msg, params)
        elif "id" not in msg or ("result" in msg) == ("error" in msg):
            raise ValueError()
        encoded = json.dumps(msg, separators=(",", ":"), ensure_ascii=False).encode()
        size = max(len(encoded), request_size)
        if size > MAX_IMAGE_TURN:
            raise ValueError()
        if msg.get("method") == "turn/start":
            check_turn_input(params.get("input"), size)
        elif size > MAX_CONTROL_LINE:
            raise ValueError()
        request = None
        if msg.get("method") == "turn/start" and type(msg.get("id")) in (int, str):
            thread = msg.get("params", {}).get("threadId")
            if isinstance(thread, str) and thread:
                request = (msg["id"], thread)
        if msg.get("method") == "initialized":
            self.initialized = True
        self.write(encoded + b"\n" if self.stdio else client_frame(1, encoded), request)

    def write(self, data, turn_request=None):
        with self.writer:
            with self.condition:
                if self.closed or self.detached:
                    raise BrokenPipeError()
                if self.turns is not None and turn_request is not None:
                    self.turns.pending[turn_request[0]] = turn_request[1]
            try:
                self.process.stdin.write(data)
                self.process.stdin.flush()
            except OSError:
                with self.condition:
                    if self.turns is not None and turn_request is not None:
                        self.turns.pending.pop(turn_request[0], None)
                        self.condition.notify_all()
                raise

    def events(self):
        with self.condition:
            self.condition.wait_for(lambda: self.closed or self.detached or self.messages, timeout=15)
            batch, total = [], 0
            while self.messages and total < 256 * 1024:
                frame = self.messages.popleft()
                batch.append(base64.b64encode(frame).decode("ascii"))
                total += len(frame)
            self.size -= total
            self.condition.notify_all()
            return json.dumps({"wire": batch, "closed": self.detached or (self.closed and not self.messages),
                               "retryable": self.retryable and not self.detached,
                               "error": self.reason}, separators=(",", ":")).encode()

    def read_batch(self, sequence):
        # Only advance the SSH byte stream once. Replaying a lost loopback
        # response must not replay a client command or split a websocket frame.
        with self.poller:
            if type(sequence) is not int or not 0 <= sequence <= 2**53 - 1:
                return None
            if sequence == self.last_sequence:
                return self.last_batch
            if sequence != self.last_sequence + 1:
                return None
            self.last_batch = self.events()
            self.last_sequence = sequence
            return self.last_batch

    def reconnect(self):
        with self.condition:
            if not (self.closed and self.retryable and not self.detached and not self.messages):
                return None
        # Wait for any failed write to finish against its original, dead pipe.
        with self.writer:
            for stream in (self.process.stdin, self.process.stdout):
                try:
                    stream.close()
                except BrokenPipeError:
                    pass
            return Panel(self.command, self.label, system=self.system, previous=self)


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
            if self.path == "/api/events" and status == 200 and not getattr(self, "replayable", False):
                self.server.panel.detach()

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
            if size < 1 or size > (MAX_IMAGE_TURN if self.path == "/api/send" else MAX_CONTROL_LINE):
                return self.respond(413)
            msg = json.loads(self.rfile.read(size), object_pairs_hook=unique_json_fields)
            panel.last_visit = time.monotonic()
            if self.path == "/api/open":
                with panel.condition:
                    if panel.claimed:
                        return self.respond(409)
                    panel.claimed = True
                return self.respond(200, json.dumps({"label": panel.label, "accept": panel.accept}).encode())
            if not panel.claimed:
                return self.respond(409)
            if self.path == "/api/reconnect":
                accept = msg.get("accept") if isinstance(msg, dict) else None
                if not isinstance(accept, str) or not accept:
                    return self.respond(400)
                with self.server.replacing:
                    current = self.server.panel
                    if current.detached:
                        return self.respond(410)
                    if accept == current.accept:
                        try:
                            replacement = current.reconnect()
                        except OSError:
                            return self.respond(503)
                        if replacement is None:
                            return self.respond(409)
                        self.server.panel = current = replacement
                    elif accept != current.previous_accept or current.last_sequence >= 0:
                        return self.respond(409)
                    info = {"label": current.label, "accept": current.accept}
                return self.respond(200, json.dumps(info).encode())
            if self.path == "/api/close":
                with self.server.replacing:
                    self.server.panel.detach()
                return self.respond(200)
            session = self.headers.get("X-RemoteDesk-Session")
            if ((session is not None or getattr(panel, "previous_accept", None)) and session != panel.accept):
                return self.respond(409)
            if self.path == "/api/events":
                if isinstance(msg, dict) and "sequence" in msg:
                    self.replayable = True
                    batch = panel.read_batch(msg["sequence"])
                    if batch is None:
                        return self.respond(409)
                    return self.respond(200, batch)
                if getattr(panel, "last_sequence", -1) >= 0:
                    return self.respond(409)
                return self.respond(200, panel.events())
            if self.path == "/api/send":
                panel.send(msg, size)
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


class _PanelServer(ThreadingHTTPServer):
    def server_bind(self):
        # HTTPServer normally does a synchronous reverse lookup before
        # opening the panel. The browser uses this numeric loopback address.
        TCPServer.server_bind(self)
        self.server_name, self.server_port = self.server_address[:2]


def serve(command, label, opener=webbrowser.open, *, system="auto"):
    with _PanelServer(("127.0.0.1", 0), Handler) as server:
        server.authority = f"127.0.0.1:{server.server_port}"
        server.replacing = threading.Lock()
        panel = server.panel = Panel(command, label, system=system)
        try:
            if not opener("http://" + server.authority + "/#" + panel.token):
                raise OSError("无法打开本机浏览器。")
            server.timeout = 0.5
            while True:
                server.handle_request()
                with server.replacing:
                    panel = server.panel
                    if panel.detached or time.monotonic() - panel.last_visit >= 180:
                        break
                    if panel.closed and panel.claimed:
                        # Keep the authenticated browser endpoint for bounded
                        # reconnects only after a previously established session.
                        deadline = panel.closed_at + 120 if panel.retryable else max(panel.closed_at, panel.last_visit) + 3
                        if time.monotonic() > deadline:
                            break
        finally:
            with server.replacing:
                panel = server.panel
                panel.detach()
            server.server_close()
            try:
                panel.drain()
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
    options = ["-T", "-o", "RemoteCommand=none", "-o", "ClearAllForwardings=yes", "-o", "ForwardAgent=no", "-o", "ConnectTimeout=20",
               "-o", "ServerAliveInterval=15", "-o", "ServerAliveCountMax=2"]
    serve([route[0], *options, *route[1:], remote_command(system)], label, system=system)


if __name__ == "__main__":
    try:
        main(sys.argv[1:])
    except (OSError, ValueError, KeyboardInterrupt) as exc:
        print(str(exc), file=sys.stderr)
        sys.exit(1)
