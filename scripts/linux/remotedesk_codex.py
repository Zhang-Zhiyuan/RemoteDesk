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
import select
import shlex
import shutil
import socket
import stat
import subprocess
import sys
import tempfile
import threading
import time
import unicodedata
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
MAX_PREVIEW = 8 * 1024 * 1024
PREVIEW_TIMEOUT = 30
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


def preview_path(value):
    """Mirror Android's confirmed absolute SFTP path, including /C:/ on Windows."""
    if not isinstance(value, str) or len(value) > 2048:
        return None
    drive = re.match(r"^/?([a-zA-Z]):[/\\]", value)
    if not drive and not value.startswith("/"):
        return None
    root = "/" + drive[1].upper() + ":/" if drive else "/"
    rest = value[drive.end():].replace("\\", "/") if drive else value[1:]
    if (re.search(r'[\\:*?"<>|%#\[\]{}]', rest)
            or any(unicodedata.category(c) in ("Cc", "Cf", "Cs", "Zl", "Zp") for c in rest)
            or len((root + rest).encode("utf-16-le")) > 4096):
        return None
    parts = rest.split("/")
    if len(parts) > 48 or not re.fullmatch(r".+\.(?:png|jpe?g|gif|webp)", parts[-1], re.I | re.ASCII):
        return None
    for i, name in enumerate(parts):
        if (not name or len(name.encode("utf-16-le")) > 510 or name != name.strip() or name.endswith(".")
                or (name.startswith(".") and not (name == ".codex" and i + 2 < len(parts)
                                                  and parts[i + 1] == "generated_images"))
                or (drive and "~" in name)
                or re.fullmatch(r"(?:con|prn|aux|nul|conin\$|conout\$|(?:com|lpt)[0-9¹²³]) *(?:\..*)?", name, re.I | re.ASCII)
                or name.lower() in ("windows", "appdata", "programdata", "system volume information",
                                    "$recycle.bin", "application data", "system32", "syswow64")
                or (not drive and i == 0 and name.lower() in ("dev", "proc", "sys", "etc", "run", "boot"))):
            return None
    return root + rest


class PreviewError(Exception):
    """Only static, local messages may be returned by the image endpoint."""
    def __init__(self, status, message):
        super().__init__(message)
        self.status = status


def _can_batch(sftp):
    # Paramiko has no public lstat batch API. Fall back to serial requests
    # on clients without the asynchronous dispatcher used by readv().
    return callable(getattr(sftp, "_async_request", None)) and callable(getattr(sftp, "_read_response", None))


def _image_batch(sftp, command, expected, requests):
    # Keep a single owner of the socket. Older Paramiko prefetch threads
    # can still be writing to the channel when a failed read closes it.
    if not 1 <= len(requests) <= 16:
        raise ValueError()
    received = [None] * len(requests)

    class Replies:
        def _async_response(self, kind, msg, seq):
            if kind != expected or seq not in pending:
                raise PreviewError(422, "图片已变化，请重新确认。")
            received[pending.pop(seq)] = msg

    replies = Replies()
    pending = {sftp._async_request(replies, command, *args): index for index, args in enumerate(requests)}
    while pending:
        sftp._read_response()
    return received


def _image_stats(sftp, paths, recheck):
    # Before OPEN, validate each parent before traversing it. Only after
    # closing the file can we safely batch the duplicate metadata checks.
    batchable = recheck and len(paths) > 1 and _can_batch(sftp)
    if batchable:
        from paramiko import SFTPAttributes
        batchable = callable(getattr(SFTPAttributes, "_from_msg", None))
    if not batchable:
        for name in paths:
            yield sftp.lstat(name)
        return
    from paramiko.sftp import CMD_LSTAT, CMD_ATTRS
    for offset in range(0, len(paths), 16):
        requests = [(name.encode("utf-8"),) for name in paths[offset:offset + 16]]
        for msg in _image_batch(sftp, CMD_LSTAT, CMD_ATTRS, requests):
            yield SFTPAttributes._from_msg(msg)


def _image_blocks(sftp, stream, data, size):
    if len(data) < size and _can_batch(sftp) and hasattr(stream, "handle"):
        from paramiko import sftp_client
        from paramiko.sftp import CMD_READ, CMD_DATA
        # Paramiko 3 renamed its protocol's 64-bit offset type.
        offset_type = getattr(sftp_client, "int64", None) or getattr(sftp_client, "long", None)
        if offset_type:
            while len(data) < size:
                end = min(len(data) + 512 * 1024, size)
                requests = [(stream.handle, offset_type(i), min(32768, end - i)) for i in range(len(data), end, 32768)]
                for req, msg in zip(requests, _image_batch(sftp, CMD_READ, CMD_DATA, requests)):
                    declared = msg.get_int()
                    block = msg.get_remainder()
                    if declared != len(block) or not 0 < declared <= req[2]:
                        raise PreviewError(422, "图片内容不完整。")
                    data.extend(block)
                    if declared < req[2]:
                        # SFTP permits a short DATA reply. All other replies
                        # in this batch are already buffered, so refill only
                        # this gap before appending the next offset.
                        stream.seek(len(data))
                        missing = req[2] - declared
                        tail = stream.read(missing)
                        if len(tail) != missing:
                            raise PreviewError(422, "图片内容不完整。")
                        data.extend(tail)
            stream.seek(size)  # Synchronize the normal EOF check below.
            return
    while len(data) < size:
        block = stream.read(min(32768, size - len(data)))
        if not block:
            raise PreviewError(422, "图片内容不完整。")
        data.extend(block)


def _inspect_image(sftp, path, recheck=False):
    # lstat checks only the last component. Reject links at every level.
    start = 4 if path[2:4] == ":/" else 1
    parents = [path[:i] for i in range(start, len(path)) if path[i] == "/"]
    stats = _image_stats(sftp, parents + [path], recheck)
    for _ in parents:
        if not stat.S_ISDIR(next(stats).st_mode or 0):
            raise PreviewError(422, "不支持链接或非目录路径。")
    info = next(stats)
    if not stat.S_ISREG(info.st_mode or 0) or sftp.normalize(path) != path:
        raise PreviewError(422, "只支持原路径下的普通图片文件。")
    if info.st_size is None or info.st_size < 16:
        raise PreviewError(422, "图片内容无效。")
    if info.st_size > MAX_PREVIEW:
        raise PreviewError(422, "图片超过 8 MiB。")
    return info.st_size, info.st_mtime


def _read_image(sftp, path):
    before = _inspect_image(sftp, path)
    size = before[0]
    with sftp.open(path, "rb", bufsize=0) as stream:
        info = stream.stat()
        if not stat.S_ISREG(info.st_mode or 0) or (info.st_size, info.st_mtime) != before:
            raise PreviewError(422, "图片已变化，请重新确认。")
        # Validate the first ordinary SFTP block before prefetching more.
        # Reading just the 16-byte signature used to cost another full relay
        # round trip even for icons and small screenshots.
        first = min(size, 32768)
        data = bytearray(stream.read(first))
        if len(data) != first:
            raise PreviewError(422, "图片内容不完整。")
        header = data[:16]
        ext = path.rsplit(".", 1)[1].lower()
        if ext == "png" and header == b"\x89PNG\r\n\x1a\n\x00\x00\x00\rIHDR":
            mime = "image/png"
        elif ext in ("jpg", "jpeg") and header.startswith(b"\xff\xd8\xff"):
            mime = "image/jpeg"
        elif ext == "gif" and header.startswith((b"GIF87a", b"GIF89a")):
            mime = "image/gif"
        elif ext == "webp" and header[:4] == b"RIFF" and header[8:] in (b"WEBPVP8 ", b"WEBPVP8L", b"WEBPVP8X"):
            mime = "image/webp"
        else:
            raise PreviewError(422, "图片格式与扩展名不符。")
        _image_blocks(sftp, stream, data, size)
        if stream.read(1):
            raise PreviewError(422, "图片大小已变化。")
    # SFTP v3 has no atomic no-follow open. Recheck the path after reading.
    if _inspect_image(sftp, path, recheck=True) != before:
        raise PreviewError(422, "图片已变化，请重新确认。")
    return data, mime


class _PreviewChannel:
    """Adapt the OpenSSH subsystem's private socket to Paramiko's channel API."""
    def __init__(self, sock, active):
        self.sock, self.active = sock, active
        self.deadline = time.monotonic() + PREVIEW_TIMEOUT
        self.sock.settimeout(0.25)

    def get_name(self):
        return "image"

    def send(self, data):
        if not self.active():
            raise PreviewError(410, "已取消读取图片。")
        if time.monotonic() >= self.deadline:
            raise PreviewError(504, "读取远端图片超时。")
        return self.sock.send(data)

    def recv(self, count):
        if count > 256 * 1024:
            raise PreviewError(502, "远端图片响应无效。")
        while self.active():
            if time.monotonic() >= self.deadline:
                raise PreviewError(504, "读取远端图片超时。")
            try:
                data = self.sock.recv(count)
            except socket.timeout:
                continue
            # The user may have dismissed the preview while we waited for
            # a directory or file check. Do not advance to OPEN in that case.
            if not self.active():
                break
            # A reply can arrive after the deadline but before the socket
            # timeout. Do not let that reply authorize the next SFTP request.
            if time.monotonic() >= self.deadline:
                raise PreviewError(504, "读取远端图片超时。")
            return data
        raise PreviewError(410, "已取消读取图片。")

    def close(self):
        self.sock.close()


def _sftp_preview(binary, control, path, active):
    import paramiko
    # The private master owns the authenticated direct/relay route. Never
    # fall back to a fresh login, another host or a changed user SSH config.
    command = [binary, "-F", "/dev/null", "-S", control, "-o", "ProxyCommand=/bin/false",
               "-o", "BatchMode=yes", "-T", "-s", "--", "remotedesk.invalid", "sftp"]
    local, child = socket.socketpair()
    with local, child, subprocess.Popen(command, stdin=child, stdout=child, stderr=subprocess.DEVNULL) as process:
        child.close()
        try:
            with paramiko.SFTPClient(_PreviewChannel(local, active)) as sftp:
                try:
                    return _read_image(sftp, path)
                except (FileNotFoundError, PermissionError):
                    raise PreviewError(422, "远端图片不存在或当前账号无权读取。") from None
        finally:
            local.close()
            if process.poll() is None:
                process.kill()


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
        self.preview_lock = threading.Lock()
        self.master = None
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
        if sys.platform.startswith("linux") and Path(command[0]).name == "ssh":
            # A unique 0700 directory per login, even across reconnects. Keep
            # the UNIX socket short and independent of any user ControlPath.
            try:
                self.master = tempfile.TemporaryDirectory(prefix="rd-codex-", dir="/tmp", ignore_cleanup_errors=True)
            except OSError:
                pass  # A read-only temporary directory need not prevent a conversation.
            else:
                self.control = os.path.join(self.master.name, "ssh")
                launch = [launch[0], "-M", "-S", self.control, "-o", "ControlPersist=no", *launch[1:]]
        try:
            self.process = subprocess.Popen(launch, stdin=subprocess.PIPE, stdout=subprocess.PIPE)
        except OSError:
            self._release_master()
            raise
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

    def _release_master(self):
        if self.master is not None:
            self.master.cleanup()
            self.master = None

    def end(self, reason, retryable=False):
        with self.condition:
            if self.closed:
                return
            self.closed_at = time.monotonic()
            self.retryable = retryable and (self.initialized or self.previous_accept is not None)
            self.closed, self.reason = True, reason
            self._release_master()
            self.condition.notify_all()
        if self.process.poll() is None:
            self.process.terminate()

    def detach(self):
        with self.condition:
            self.detached = True
            self._release_master()
            self.messages.clear()
            self.size = 0
            self.condition.notify_all()

    def preview(self, msg, connected):
        path = preview_path(msg["path"]) if isinstance(msg, dict) and set(msg) == {"path"} else None
        if not path:
            raise PreviewError(400, "不支持此图片路径。")

        def active():
            return not self.detached and not self.closed and connected()

        try:
            if not self.initialized or not active():
                raise PreviewError(410, "当前会话已断开，请重新连接。")
            if self.master is None:
                raise PreviewError(502, "无法打开 SFTP 通道。")
            result = _sftp_preview(self.command[0], self.control, path, active)
            if not active():
                raise PreviewError(410, "已取消读取图片。")
            return result
        except PreviewError:
            raise
        except ImportError:
            raise PreviewError(502, "缺少 SSH 组件，请安装 python3-paramiko。") from None
        except Exception:
            # SFTP status, protocol and launch errors may all include paths.
            if self.closed or self.detached:
                raise PreviewError(410, "SSH 已断开，请重新连接后再试。") from None
            raise PreviewError(502, "无法通过 SFTP 读取图片。请确认远端已启用 SFTP。") from None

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
        if not mime.startswith("image/"):
            mime += "; charset=utf-8"
        for name, value in (("Content-Type", mime), ("Content-Length", str(len(data))),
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
            if self.path == "/api/image-preview":
                if session != panel.accept:
                    return self.respond(409, json.dumps({"error": "会话已变更，请重新打开图片。"}).encode())
                # Closing the preview aborts its fetch. Cancel the SFTP channel
                # independently of the ongoing Codex stream and other turns.
                def connected():
                    return self.server.panel is panel and not select.select([self.connection], [], [], 0)[0]
                if not panel.preview_lock.acquire(blocking=False):
                    return self.respond(409, json.dumps({"error": "正在读取另一张图片，请稍后重试。"}).encode())
                try:
                    data, mime = panel.preview(msg, connected)
                    return self.respond(200, data, mime)
                except PreviewError as exc:
                    return self.respond(exc.status, json.dumps({"error": str(exc)}).encode())
                finally:
                    panel.preview_lock.release()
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
