#!/usr/bin/env python3
"""RemoteDesk private relay.

The relay authenticates endpoints, publishes the online directory and copies
opaque RemoteDesk bytes. Remote-control passwords and session keys are never
sent in this protocol and remain end-to-end between viewer and host.
"""

from __future__ import annotations

import asyncio
import contextlib
import hashlib
import hmac
import ipaddress
import json
import os
import re
import signal
import stat
import socket
import ssl
import sys
import time
import tempfile
import types
import unicodedata
import uuid
from dataclasses import dataclass, field
from typing import Optional
from pathlib import Path


RELAY_RELEASE_VERSION = "1.0.107"
# Capture once when this process loads, not when an installer replaces the file.
RELAY_SOURCE_SHA256 = hashlib.sha256(Path(__file__).read_bytes()).hexdigest()

MAX_HANDSHAKE_BYTES = 64 * 1024
MAX_CONNECTIONS = 512
MAX_PENDING_SESSIONS = 256
HOST_IDLE_TIMEOUT_SECONDS = 45
PAIR_TIMEOUT_SECONDS = 12
COPY_BUFFER_BYTES = 128 * 1024
WRITE_BUFFER_HIGH_BYTES = 64 * 1024
WRITE_BUFFER_LOW_BYTES = 16 * 1024
TCP_NOTSENT_LOWAT_BYTES = 64 * 1024
BRIDGE_WRITE_TIMEOUT_SECONDS = 30
STREAM_CLOSE_TIMEOUT_SECONDS = 2
UPDATE_FINISH_TIMEOUT_SECONDS = 30
MAX_DIRECT_ADDRESSES = 8
MAX_DEVICE_NAMES = 4096
MAX_DEVICE_NAMES_BYTES = 1024 * 1024
LEGACY_SSH_SESSION_LIMIT = 4
MAX_SSH_SESSIONS_PER_HOST = 16
UPDATE_PLATFORMS = frozenset(("win-x64", "linux-deb-amd64", "linux-amd64", "linux-python", "android"))
MAX_UPDATE_SIZE = 256 * 1024 * 1024


def update_version(value):
    if isinstance(value, str) and re.fullmatch(r"(?:0|[1-9][0-9]{0,4})(?:\.(?:0|[1-9][0-9]{0,4})){2}", value):
        return tuple(map(int, value.split(".")))
    return ()


class UpdateChannel:
    """Only the system administrator can publish into this read-only directory."""
    def __init__(self, directory):
        self.directory = directory
        self.revision = None
        self.tickets = {}
        self.next_read = 0.0
        self.slots = asyncio.Semaphore(3)
        # A wave of large desktop downloads must leave room for a small package.
        self.small_slot = asyncio.Semaphore(1)

    def refresh(self, force=False):
        now = time.monotonic()
        if now < self.next_read and not force:
            return
        self.next_read = now + 5
        path = self.directory / "current.json"
        try:
            info = path.lstat()
            revision = (info.st_ino, info.st_size, info.st_mtime_ns)
            if revision == self.revision:
                return
            if not stat.S_ISREG(info.st_mode) or not 0 < info.st_size <= 16384:
                raise ValueError("invalid release manifest")
            with path.open("rb") as stream:
                data = json.loads(stream.read(16385))
            tickets = data["tickets"]
            if not isinstance(tickets, dict) or not tickets or tickets.keys() - UPDATE_PLATFORMS:
                raise ValueError("invalid release platforms")
            for platform, ticket in tickets.items():
                if (not isinstance(ticket, dict) or set(ticket) != {"platform", "version", "build", "size", "sha256", "signature"}
                        or ticket["platform"] != platform or not update_version(ticket["version"])
                        or not re.fullmatch(r"[0-9]{14}", ticket["build"])
                        or type(ticket["size"]) is not int or not 0 < ticket["size"] <= MAX_UPDATE_SIZE
                        or not re.fullmatch(r"[0-9a-f]{64}", ticket["sha256"])
                        or not re.fullmatch(r"[A-Za-z0-9+/]{682}==|[A-Za-z0-9+/]{683}=", ticket["signature"])):
                    raise ValueError("invalid release ticket")
            self.revision, self.tickets = revision, tickets
        except (OSError, KeyError, TypeError, ValueError):
            self.revision, self.tickets = None, {}

    def offer(self, hello):
        platform = hello.get("updatePlatform")
        installed = update_version(hello.get("appVersion"))
        if not isinstance(platform, str) or platform not in UPDATE_PLATFORMS or not installed:
            return {}
        self.refresh()
        candidate = self.tickets.get(platform)
        if candidate and update_version(candidate["version"]) > installed:
            return {"update": candidate}
        return {}

    async def download(self, writer, hello, reader):
        self.refresh()
        platform = hello.get("updatePlatform")
        ticket = self.tickets.get(platform) if isinstance(platform, str) else None
        if not ticket or ticket["sha256"] != hello.get("sha256"):
            await write_error(writer, "更新版本已变更，请等待下一次通知。")
            return
        slot = self.small_slot if self.slots.locked() and ticket["size"] <= 1024 * 1024 else self.slots
        if slot.locked():
            await write_json(writer, {"ok": False, "code": "update-busy", "error": "更新下载繁忙，请稍后重试。"})
            return
        async with slot:
            path = self.directory / (ticket["sha256"] + ".bin")
            try:
                fd = os.open(path, os.O_RDONLY | getattr(os, "O_NOFOLLOW", 0) | getattr(os, "O_NONBLOCK", 0))
            except OSError:
                await write_error(writer, "服务器上缺少此版本的更新包。")
                return
            with os.fdopen(fd, "rb") as source:
                info = os.fstat(source.fileno())
                if not stat.S_ISREG(info.st_mode) or info.st_size != ticket["size"]:
                    await write_error(writer, "服务器上的更新包不完整。")
                    return
                await write_json(writer, {"ok": True, "size": ticket["size"]})
                remaining = info.st_size
                loop = asyncio.get_running_loop()
                while remaining:
                    chunk = await loop.run_in_executor(None, source.read, min(128 * 1024, remaining))
                    if not chunk:
                        return
                    writer.write(chunk)
                    await asyncio.wait_for(writer.drain(), 15)
                    remaining -= len(chunk)
            # drain() may return with encrypted bytes still queued. All clients
            # read the advertised length and close, so let the receiver finish
            # before applying the short, interactive-stream shutdown deadline.
            with contextlib.suppress(asyncio.TimeoutError, ConnectionError):
                await asyncio.wait_for(reader.read(1), UPDATE_FINISH_TIMEOUT_SECONDS)


def normalize_services(value):
    if not isinstance(value, list) or len(value) > 2 or any(
            not isinstance(item, str) or item not in ("desktop", "ssh") for item in value):
        raise ValueError("主机服务列表无效。")
    return frozenset(value)


def wsl_ssh_targets(host_id, entries):
    if not isinstance(entries, list) or len(entries) > 8:
        raise ValueError("WSL 目标列表无效。")
    targets = {}
    for item in entries:
        if not isinstance(item, dict):
            raise ValueError("WSL 目标无效。")
        distro = normalize_uuid(item.get("id"), "WSL 发行版")
        name = normalize_shared_name(item.get("name"))
        if not name:
            raise ValueError("WSL 发行版名称为空。")
        # Scope each SSH identity to its physical host and installed distribution.
        digest = hashlib.sha256(f"RemoteDesk/WSL/1\n{host_id}\n{distro}".encode("ascii")).hexdigest()
        route = str(uuid.UUID(digest[:32]))
        targets[route] = name
    return targets


def normalize_shared_name(value):
    if not isinstance(value, str):
        raise ValueError("设备名称必须是文字。")
    name = value.strip()
    if (len(name.encode("utf-16-le")) > 160 or
            any(unicodedata.category(c) in ("Cc", "Cf", "Cs", "Zl", "Zp") for c in name)):
        raise ValueError("名称过长或包含不可显示字符，请使用不超过 80 个字符的单行名称。")
    return name


def load_device_names(path):
    if path.is_symlink():
        raise ValueError("设备命名文件不能是符号链接。")
    if not path.exists():
        return {}
    with path.open("rb") as stream:
        raw = stream.read(MAX_DEVICE_NAMES_BYTES + 1)
    if len(raw) > MAX_DEVICE_NAMES_BYTES:
        raise ValueError("设备命名文件过大。")
    data = json.loads(raw)
    if (not isinstance(data, dict) or data.get("version") != 1 or
            not isinstance(data.get("names"), dict) or len(data["names"]) > MAX_DEVICE_NAMES):
        raise ValueError("设备命名文件格式无效。")
    result = {}
    for device_id, name in data["names"].items():
        result[normalize_device_id(device_id)] = normalize_shared_name(name)
    return result


def save_device_names(path, names):
    """Replace only this metadata file; never rewrite tokens or TLS settings."""
    if path.is_symlink() or (path.exists() and not path.is_file()):
        raise ValueError("设备命名文件不是普通文件。")
    raw = json.dumps({"version": 1, "names": names}, ensure_ascii=False).encode("utf-8")
    if len(raw) > MAX_DEVICE_NAMES_BYTES:
        raise ValueError("设备命名记录过多。")
    path.parent.mkdir(parents=True, exist_ok=True)
    descriptor, temporary = tempfile.mkstemp(prefix=".device-names-", suffix=".tmp", dir=path.parent)
    try:
        with os.fdopen(descriptor, "wb") as stream:
            stream.write(raw)
            stream.flush()
            os.fsync(stream.fileno())
        os.replace(temporary, path)
    finally:
        with contextlib.suppress(FileNotFoundError):
            os.unlink(temporary)


def normalize_address_report(message):
    """Optional literal unicast hints: never resolve DNS or dial a reported address."""
    port, values = message.get("directPort"), message.get("directAddresses")
    if type(port) is not int or not 1 <= port <= 65535 or not isinstance(values, list):
        return [], 0
    addresses = []
    for value in values[:32]:
        if not isinstance(value, str) or len(value) > 39 or "%" in value:
            continue
        try:
            address = ipaddress.ip_address(value)
        except ValueError:
            continue
        if (address.is_loopback or address.is_link_local or address.is_multicast or address.is_unspecified
                or (address.version == 4 and (int(address) >> 24 == 0 or int(address) >> 24 >= 224))
                or (address.version == 6 and (address.ipv4_mapped or address.is_site_local or int(address) < 2**32))):
            continue
        if str(address) not in addresses:
            addresses.append(str(address))
    bounded = addresses[:MAX_DIRECT_ADDRESSES]
    if len(bounded) == MAX_DIRECT_ADDRESSES and all((":" in value) == (":" in bounded[0]) for value in bounded):
        alternate = next((value for value in addresses if (":" in value) != (":" in bounded[0])), None)
        if alternate is not None: bounded[-1] = alternate
    return bounded, port if bounded else 0


# Reports are transient diagnostics on the authenticated control connection.
# Never forward host-supplied text, paths or the update ticket to the directory.
UPDATE_STAGES = frozenset(("viewing", "hosting", "ssh", "disabled", "busy", "download",
                           "verify", "install", "approval", "capacity", "network", "invalid", "retry",
                           "failed", "unsupported", "space"))


def update_report(message):
    report = message.get("updateStatus")
    if not isinstance(report, dict):
        return None
    stage, target = report.get("stage"), report.get("target")
    if not isinstance(stage, str) or stage not in UPDATE_STAGES or not update_version(target):
        return None
    safe = {"stage": stage, "target": target}
    percent = report.get("percent")
    if stage == "download" and type(percent) is int and 0 <= percent <= 100:
        safe["percent"] = percent
    return safe


@dataclass
class HostConnection:
    device_id: str
    machine_name: str
    platform: str
    build_stamp: Optional[str]
    reader: asyncio.StreamReader
    writer: asyncio.StreamWriter
    write_lock: asyncio.Lock = field(default_factory=asyncio.Lock)
    last_seen: float = field(default_factory=time.monotonic)
    active_sessions: int = 0
    direct_addresses: list = field(default_factory=list)
    direct_port: int = 0
    address_reported_at: Optional[float] = None
    services: frozenset = field(default_factory=lambda: frozenset(("desktop",)))
    active_ssh_sessions: int = 0
    ssh_session_limit: int = LEGACY_SSH_SESSION_LIMIT
    update_platform: str = ""
    app_version: str = ""
    wsl_targets: dict = field(default_factory=dict)
    update_report: Optional[dict] = None
    notice_version: str = ""
    notice_until: float = 0.0
    notice_delivered: bool = False

    def online(self, now):
        return not self.writer.is_closing() and now - self.last_seen < HOST_IDLE_TIMEOUT_SECONDS

    def update_status(self, tickets):
        if not self.update_platform:
            return {"stage": "unsupported"}
        ticket = tickets.get(self.update_platform)
        if not ticket:
            return {"stage": "unpublished"}
        target = ticket["version"]
        if update_version(self.app_version) >= update_version(target):
            return {"stage": "current", "target": target}
        if self.update_report and self.update_report["target"] == target:
            return self.update_report
        return {"stage": "available", "target": target}

    def update_addresses(self, message):
        # Missing fields mean a legacy heartbeat; an explicit empty/invalid
        # report clears old hints instead of advertising a no-longer-owned IP.
        if "directAddresses" in message or "directPort" in message:
            self.direct_addresses, self.direct_port = normalize_address_report(message)
            self.address_reported_at = time.monotonic()

    def update_services(self, message):
        if "services" in message:
            self.services = normalize_services(message["services"])
        if self.platform != "Windows" or "ssh" not in self.services:
            self.wsl_targets.clear()
        elif "sshWsl" in message:
            self.wsl_targets = wsl_ssh_targets(self.device_id, message["sshWsl"])


@dataclass
class PendingSession:
    session_id: str
    device_id: str
    host_connection: HostConnection
    data_connected: asyncio.Future
    completed: asyncio.Future
    created_at: float = field(default_factory=time.monotonic)
    service: str = "desktop"
    ssh_target: Optional[str] = None


class RelayServer:
    def __init__(self, config: dict, *, deployment_dir: Optional[Path] = None):
        self.token = config["access_token"]
        self.bind = config.get("bind", "0.0.0.0")
        self.port = int(config.get("port", 56567))
        self.cert_file = config["cert_file"]
        self.key_file = config["key_file"]
        self.updates = UpdateChannel(Path(self.cert_file).parent / "updates")
        self.update_check_lock = asyncio.Lock()
        self.tcp_congestion_control = validate_congestion_control(config.get("tcp_congestion_control", ""))
        self.hosts: dict[str, HostConnection] = {}
        self.pending: dict[str, PendingSession] = {}
        self.state_lock = asyncio.Lock()
        self.names_lock = asyncio.Lock()
        self.names_path = Path(config.get("device_names_file") or Path(self.cert_file).parent / "device-names.json")
        self.names_error = None
        try:
            self.device_names = load_device_names(self.names_path)
        except (OSError, ValueError) as error:
            self.device_names = {}
            self.names_error = "设备命名记录无法读取，请检查服务器存储；原文件未修改。"
            print(self.names_error, file=sys.stderr, flush=True)
        self.connection_slots = asyncio.Semaphore(MAX_CONNECTIONS)
        self.connections: dict[asyncio.Task, asyncio.StreamWriter] = {}
        self.deployment_dir = deployment_dir
        self.active_operations = 0
        self.active_downloads = 0
        self.stopping = False
        self.live_reload = False

    @contextlib.contextmanager
    def reserve_operation(self):
        # The installer atomically replaces the files, never this directory.
        # Each session owns a separate open file description. A heartbeat
        # must not hold a shared lock for the lifetime of a registered host.
        fd = None
        try:
            if self.deployment_dir is not None:
                import fcntl
                fd = os.open(self.deployment_dir, os.O_RDONLY | os.O_DIRECTORY | os.O_NOFOLLOW)
                try:
                    fcntl.flock(fd, fcntl.LOCK_SH | fcntl.LOCK_NB)
                except BlockingIOError:
                    yield False
                    return
            self.active_operations += 1
            try:
                yield True
            finally:
                self.active_operations -= 1
        finally:
            if fd is not None:
                os.close(fd)

    async def handle_connection(
        self,
        reader: asyncio.StreamReader,
        writer: asyncio.StreamWriter,
    ) -> None:
        if self.stopping:
            await close_writer(writer)
            return
        task = asyncio.current_task()
        self.connections[task] = writer
        try:
            await self._handle_connection(reader, writer)
        finally:
            self.connections.pop(task, None)

    async def shutdown(self) -> None:
        # Python 3.12 Server.wait_closed() also waits for connected clients.
        # Stop persistent heartbeat/read tasks first, otherwise SIGTERM can
        # hang until systemd kills the service's perfectly idle connections.
        self.stopping = True
        connections = tuple(self.connections.items())
        for task, writer in connections:
            writer.close()
            task.cancel()
        if connections:
            _, pending = await asyncio.wait([task for task, _ in connections], timeout=5)
            for task, writer in connections:
                if task in pending:
                    writer.transport.abort()
                    task.cancel()
            await asyncio.gather(*(task for task, _ in connections), return_exceptions=True)

    async def _handle_connection(
        self,
        reader: asyncio.StreamReader,
        writer: asyncio.StreamWriter,
    ) -> None:
        # Reject excess sockets immediately; waiting on the semaphore here would
        # leave an unbounded queue of accepted TLS connections outside the cap.
        if self.connection_slots.locked():
            await close_writer(writer)
            return
        await self.connection_slots.acquire()
        try:
            configure_transport(writer, self.tcp_congestion_control)
            hello = await asyncio.wait_for(
                read_json(reader), timeout=10
            )
            if hello.get("version") != 1:
                await write_error(writer, "不支持的中继协议版本。")
                return
            if not self._token_matches(hello.get("token")):
                await write_error(writer, "中继访问密钥错误。")
                return

            role = hello.get("role")
            if role == "host-control":
                await self.handle_host_control(reader, writer, hello)
            elif role == "directory":
                await self.handle_directory(writer, hello)
            elif role in ("viewer", "ssh-viewer", "update-package"):
                # host-data pairs only with a viewer already holding this lock.
                with self.reserve_operation() as admitted:
                    if not admitted:
                        await write_json(writer, {"ok": False, "code": "relay-upgrading",
                                                  "error": "中继正在升级，请稍后重试。"})
                    elif role == "update-package":
                        # After the size header the client expects only package bytes.
                        self.active_downloads += 1
                        try:
                            await asyncio.wait_for(self.updates.download(writer, hello, reader), 600)
                        except (asyncio.TimeoutError, OSError) as exc:
                            print(f"update download interrupted: {type(exc).__name__}", file=sys.stderr, flush=True)
                        finally:
                            self.active_downloads -= 1
                    else:
                        await self.handle_viewer(reader, writer, hello, service="ssh" if role == "ssh-viewer" else "desktop")
            elif role == "update-check" and ("updatePlatform" in hello or "appVersion" in hello):
                platform = hello.get("updatePlatform")
                if not isinstance(platform, str) or platform not in UPDATE_PLATFORMS or not update_version(hello.get("appVersion")):
                    raise ValueError("更新平台或本机版本无效。")
                self.updates.refresh(force=True)
                published = self.updates.tickets.get(platform)
                await write_json(writer, {"ok": True, "updatePlatform": platform,
                                          "versions": {platform: published["version"]} if published else {},
                                          **self.updates.offer(hello)})
            elif role == "update-check":
                await write_json(writer, await self.notify_updates())
            elif role == "rename-device":
                await self.handle_rename_device(writer, hello)
            elif role == "host-data":
                await self.handle_host_data(reader, writer, hello)
            elif role == "health":
                async with self.state_lock:
                    desktops = sum(host.active_sessions for host in self.hosts.values())
                    ssh = sum(host.active_ssh_sessions for host in self.hosts.values())
                    busy = bool(self.active_operations or self.pending or desktops or ssh)
                    # Pending contains paired sessions too. Expose aggregate
                    # counts only; the busy flag also covers closing bridges.
                    activity = {"desktop": desktops, "ssh": ssh, "downloads": self.active_downloads,
                                "pairing": max(0, len(self.pending) - desktops - ssh)}
                await write_json(writer, {"ok": True, "serverVersion": RELAY_RELEASE_VERSION,
                                          "serverSourceSha256": RELAY_SOURCE_SHA256, "busy": busy, "activity": activity,
                                          "deploymentGuard": int(self.deployment_dir is not None),
                                          "liveReload": int(self.live_reload),
                                          "sshTunneling": True})
            else:
                await write_error(writer, "未知的中继连接类型。")
        except (asyncio.IncompleteReadError, ConnectionError):
            pass
        except asyncio.TimeoutError:
            with contextlib.suppress(Exception):
                await write_error(writer, "中继握手超时。")
        except (ValueError, json.JSONDecodeError) as exc:
            with contextlib.suppress(Exception):
                await write_error(writer, f"中继握手无效：{exc}")
        except Exception as exc:
            print(
                f"connection error: {type(exc).__name__}: {exc}",
                file=sys.stderr,
                flush=True,
            )
            with contextlib.suppress(Exception):
                await write_error(writer, "中继内部错误。")
        finally:
            self.connection_slots.release()
            await close_writer(writer)

    async def handle_host_control(
        self,
        reader: asyncio.StreamReader,
        writer: asyncio.StreamWriter,
        hello: dict,
    ) -> None:
        device_id = normalize_device_id(hello.get("deviceId"))
        machine_name = normalize_text(
            hello.get("machineName"), "未命名设备", 120
        )
        platform = normalize_text(hello.get("platform"), "未知", 40)
        build_stamp = normalize_build_stamp(hello.get("buildStamp"))
        host = HostConnection(
            device_id,
            machine_name,
            platform,
            build_stamp,
            reader,
            writer,
        )
        host.update_addresses(hello)
        host.update_services(hello)
        limit = hello.get("sshSessionLimit")
        if type(limit) is int and limit > 0:
            host.ssh_session_limit = min(limit, MAX_SSH_SESSIONS_PER_HOST)
        if update_version(hello.get("appVersion")):
            host.app_version = hello["appVersion"]
            if isinstance(hello.get("updatePlatform"), str) and hello["updatePlatform"] in UPDATE_PLATFORMS:
                host.update_platform = hello["updatePlatform"]
                host.update_report = update_report(hello)

        old_host = None
        async with self.state_lock:
            old_host = self.hosts.get(device_id)
            self.hosts[device_id] = host
        if old_host is not None and old_host is not host:
            old_host.writer.close()
        try:
            await self._write_host(
                host, {"ok": True, "type": "registered", "heartbeatAck": True, "addressReporting": True, "sshTunneling": True,
                       **self.updates.offer(hello)}
            )
            while True:
                message = await asyncio.wait_for(
                    read_json(reader),
                    timeout=HOST_IDLE_TIMEOUT_SECONDS,
                )
                if message.get("type") != "heartbeat":
                    raise ValueError("主机控制消息无效")
                host.last_seen = time.monotonic()
                host.update_report = update_report(message)
                host.update_addresses(message)
                host.update_services(message)
                await self._write_host(host, {"type": "heartbeat", "addressReporting": True, **self.updates.offer(hello)})
        finally:
            async with self.state_lock:
                if self.hosts.get(device_id) is host:
                    self.hosts.pop(device_id, None)
                abandoned = [
                    item
                    for item in self.pending.values()
                    if item.host_connection is host
                ]
                for item in abandoned:
                    self.pending.pop(item.session_id, None)
                    if not item.data_connected.done():
                        item.data_connected.set_exception(
                            ConnectionError("目标设备已离线。")
                        )
                    if not item.completed.done():
                        item.completed.set_result(None)

    async def notify_updates(self):
        # Overlapping checks must see the completed write result, not an old
        # global count. Only throttle the same release on the same connection.
        async with self.update_check_lock:
            self.updates.refresh(force=True)
            now = time.monotonic()
            hosts = [host for host in self.hosts.values() if host.online(now)]
            versions = {key: ticket["version"] for key, ticket in self.updates.tickets.items()}
            notified = 0
            pending = []
            for host in hosts:
                offer = self.updates.offer({"updatePlatform": host.update_platform, "appVersion": host.app_version})
                if not offer:
                    continue
                version = offer["update"]["version"]
                if host.notice_version == version and now < host.notice_until:
                    notified += host.notice_delivered
                else:
                    pending.append((host, version, {"type": "update", **offer}))
            results = await asyncio.gather(*(asyncio.wait_for(self._write_host(host, message), 2)
                                             for host, _, message in pending), return_exceptions=True)
            for (host, version, _), result in zip(pending, results):
                host.notice_version = version
                host.notice_until = now + 5
                host.notice_delivered = not isinstance(result, BaseException)
                notified += host.notice_delivered
            return {"ok": True, "online": len(hosts), "notified": notified, "versions": versions}

    async def handle_directory(self, writer: asyncio.StreamWriter, request=None) -> None:
        request = request or {}
        paged = "pageSize" in request
        offset, page_size = request.get("offset", 0), request.get("pageSize", 32)
        if (type(offset) is not int or not 0 <= offset < MAX_CONNECTIONS or
                type(page_size) is not int or not 1 <= page_size <= 32):
            raise ValueError("目录分页参数无效")
        include_updates = paged and request.get("updateStatus") is True and page_size <= 16
        if include_updates:
            self.updates.refresh()
        now = time.monotonic()
        async with self.state_lock:
            devices = [
                {
                    "deviceId": host.device_id,
                    "machineName": self.device_names.get(host.device_id) or host.machine_name,
                    "originalMachineName": host.machine_name,
                    "sharedName": self.device_names.get(host.device_id, ""),
                    "platform": host.platform,
                    "buildStamp": host.build_stamp,
                    "appVersion": host.app_version,
                    **({"updateStatus": host.update_status(self.updates.tickets)} if include_updates else {}),
                    "busy": host.active_sessions > 0
                    or any(
                        item.device_id == host.device_id and item.service == "desktop"
                        for item in self.pending.values()
                    ),
                    "services": sorted(host.services),
                    **({"sshTargets": [{"id": key, "name": value} for key, value in host.wsl_targets.items()]}
                       if request.get("sshTargets") is True and page_size <= 16 and host.wsl_targets else {}),
                    "sshSessions": host.active_ssh_sessions,
                    "sshSessionLimit": host.ssh_session_limit,
                    "lastSeenSeconds": max(
                        0, int(now - host.last_seen)
                    ),
                    "directAddresses": (list(host.direct_addresses) if host.address_reported_at is not None
                                        and now - host.address_reported_at < HOST_IDLE_TIMEOUT_SECONDS else []),
                    "directPort": (host.direct_port if host.address_reported_at is not None
                                   and now - host.address_reported_at < HOST_IDLE_TIMEOUT_SECONDS else 0),
                    "addressAgeSeconds": (max(0, int(now - host.address_reported_at))
                                          if host.address_reported_at is not None else None),
                }
                for host in self.hosts.values()
                if host.online(now)
            ]
        devices.sort(key=lambda item: (item["machineName"].casefold(), item["deviceId"]))
        if paged:
            page = devices[offset:offset + page_size]
            next_offset = offset + page_size if offset + page_size < len(devices) else None
            await write_json(writer, {"ok": True, "devices": page, "nextOffset": next_offset,
                                      "sshTunneling": True,
                                      "deviceNaming": self.names_error is None,
                                      "deviceNamingError": self.names_error or ""})
        else:
            # Old clients requested an unpaged directory and cannot use IP
            # metadata. Preserve their previous response size and shape.
            for device in devices:
                for key in ("directAddresses", "directPort", "addressAgeSeconds", "originalMachineName", "sharedName"):
                    device.pop(key, None)
            await write_json(writer, {"ok": True, "devices": devices, "sshTunneling": True})

    async def handle_rename_device(self, writer, request):
        device_id = normalize_device_id(request.get("deviceId"))
        name = normalize_shared_name(request.get("name"))
        if self.names_error:
            raise ValueError(self.names_error)
        async with self.names_lock:
            async with self.state_lock:
                if device_id not in self.hosts and device_id not in self.device_names:
                    raise ValueError("设备已离线或不存在，请刷新在线列表后重试。")
            updated = dict(self.device_names)
            if name:
                updated[device_id] = name
            else:
                updated.pop(device_id, None)
            if len(updated) > MAX_DEVICE_NAMES:
                raise ValueError("已达到设备命名数量上限。")
            if updated != self.device_names:
                try:
                    save = asyncio.get_running_loop().run_in_executor(None, save_device_names, self.names_path, updated)
                    try:
                        await asyncio.shield(save)
                    except asyncio.CancelledError:
                        # A disconnected/shutting-down handler must not release the
                        # lock while its atomic file replacement is still running.
                        await save
                        self.device_names = updated
                        raise
                except (OSError, ValueError) as error:
                    raise ValueError("设备名称保存失败，请检查服务器磁盘和目录权限；原名称未更改。") from error
                self.device_names = updated
        await write_json(writer, {"ok": True, "deviceId": device_id, "sharedName": name})

    async def handle_viewer(
        self,
        _reader: asyncio.StreamReader,
        writer: asyncio.StreamWriter,
        hello: dict,
        service: str = "desktop",
    ) -> None:
        device_id = normalize_device_id(hello.get("deviceId"))
        loop = asyncio.get_running_loop()
        async with self.state_lock:
            host = self.hosts.get(device_id)
            ssh_target = None
            if host is None and service == "ssh":
                host = next((h for h in self.hosts.values() if device_id in h.wsl_targets), None)
                if host is not None:
                    ssh_target, device_id = device_id, host.device_id
            if host is None or not host.online(time.monotonic()):
                raise ValueError("目标设备不在线。")
            if service not in host.services:
                raise ValueError("目标未开启 SSH 中继或版本不支持。" if service == "ssh" else "目标未开启远程桌面。")
            # Pending includes paired sessions until their bridge finishes. Do not
            # double-count active sessions or let SSH consume desktop ownership.
            if service == "ssh" and sum(item.host_connection is host and item.service == "ssh"
                    for item in self.pending.values()) >= host.ssh_session_limit:
                raise ValueError(f"目标的 {host.ssh_session_limit} 条 SSH 通道已占满。一个 VS Code 窗口可使用多条通道，请关闭闲置的远程窗口后重试。")
            if len(self.pending) >= MAX_PENDING_SESSIONS:
                raise ValueError("中继当前连接过多，请稍后重试。")
            session_id = str(uuid.uuid4())
            pending = PendingSession(
                session_id,
                device_id,
                host,
                loop.create_future(),
                loop.create_future(),
                service=service,
                ssh_target=ssh_target,
            )
            self.pending[session_id] = pending

        paired = False
        try:
            await self._write_host(
                host,
                {"type": "open-ssh" if service == "ssh" else "open", "sessionId": session_id,
                 **({"sshTarget": ssh_target} if ssh_target else {})},
            )
            host_reader, host_writer = await asyncio.wait_for(
                asyncio.shield(pending.data_connected),
                timeout=PAIR_TIMEOUT_SECONDS,
            )
            reply = {"ok": True, "type": "paired"}
            if service == "ssh":
                configure_ssh_keepalive(writer)
                configure_ssh_keepalive(host_writer)
                reply["service"] = "ssh"
            await write_json(host_writer, reply)
            await write_json(writer, reply)
            paired = True
            counter = "active_ssh_sessions" if service == "ssh" else "active_sessions"
            setattr(host, counter, getattr(host, counter) + 1)
            try:
                await bridge_streams(
                    _reader,
                    writer,
                    host_reader,
                    host_writer,
                )
            finally:
                setattr(host, counter, max(0, getattr(host, counter) - 1))
                if not pending.completed.done():
                    pending.completed.set_result(None)
        except asyncio.TimeoutError:
            if not paired:
                await write_error(writer, "目标设备建立中继通道超时。")
        except ConnectionError as exc:
            if not paired:
                await write_error(writer, str(exc))
        finally:
            async with self.state_lock:
                if self.pending.get(session_id) is pending:
                    self.pending.pop(session_id, None)
            if not pending.completed.done():
                pending.completed.set_result(None)
            if not pending.data_connected.done():
                pending.data_connected.cancel()
            elif not pending.data_connected.cancelled():
                # A host may leave while its open request is still being sent.
                pending.data_connected.exception()

    async def handle_host_data(
        self,
        reader: asyncio.StreamReader,
        writer: asyncio.StreamWriter,
        hello: dict,
    ) -> None:
        device_id = normalize_device_id(hello.get("deviceId"))
        session_id = normalize_uuid(hello.get("sessionId"), "会话标识")
        async with self.state_lock:
            pending = self.pending.get(session_id)
            if pending is None or pending.device_id != device_id:
                raise ValueError("中继会话不存在或已经过期。")
            if (hello.get("service", "desktop") != pending.service or
                    self.hosts.get(device_id) is not pending.host_connection or
                    hello.get("sshTarget") != pending.ssh_target or
                    (pending.ssh_target is not None and pending.ssh_target not in pending.host_connection.wsl_targets) or
                    pending.service not in pending.host_connection.services):
                raise ValueError("中继服务不匹配、已禁用或主机注册已更换。")
            if pending.data_connected.done():
                raise ValueError("中继会话已经建立。")
            pending.data_connected.set_result((reader, writer))
        await pending.completed

    async def _write_host(self, host: HostConnection, value: dict) -> None:
        async with host.write_lock:
            await write_json(host.writer, value)

    def _token_matches(self, presented) -> bool:
        return isinstance(presented, str) and hmac.compare_digest(
            self.token.encode("utf-8"), presented.encode("utf-8")
        )


async def read_json(reader: asyncio.StreamReader) -> dict:
    length_bytes = await reader.readexactly(4)
    length = int.from_bytes(length_bytes, "big", signed=False)
    if length <= 0 or length > MAX_HANDSHAKE_BYTES:
        raise ValueError("握手消息大小无效")
    payload = await reader.readexactly(length)
    value = json.loads(payload.decode("utf-8"))
    if not isinstance(value, dict):
        raise ValueError("握手消息必须是对象")
    return value


async def write_json(writer: asyncio.StreamWriter, value: dict) -> None:
    payload = json.dumps(value, ensure_ascii=False, separators=(",", ":")).encode("utf-8")
    if len(payload) > MAX_HANDSHAKE_BYTES and "nextOffset" in value and "devices" in value:
        # Clients require a fixed page stride. Drop only optional metadata on
        # oversized pages, keeping every route, name and update status intact.
        for device in value["devices"]:
            device.pop("addressAgeSeconds", None)
            if device.get("originalMachineName") == device.get("machineName"):
                device.pop("originalMachineName", None)
        payload = json.dumps(value, ensure_ascii=False, separators=(",", ":")).encode("utf-8")
    if not payload or len(payload) > MAX_HANDSHAKE_BYTES:
        raise ValueError("握手响应大小无效")
    writer.write(len(payload).to_bytes(4, "big") + payload)
    await asyncio.wait_for(writer.drain(), timeout=10)


async def close_writer(writer: asyncio.StreamWriter, *, abort: bool = False) -> None:
    if abort:
        # The paired session has already ended. Do not flush abandoned video
        # to a closed peer (also avoids CPython gh-115514 on older 3.12 builds).
        writer.transport.abort()
    else:
        writer.close()
    closed = asyncio.ensure_future(writer.wait_closed())
    def observe_close(task):
        if not task.cancelled():
            task.exception()
    closed.add_done_callback(observe_close)
    try:
        # wait_closed shares the protocol future with any later owner cleanup.
        # A timeout must not cancel/poison that shared future.
        await asyncio.wait_for(asyncio.shield(closed), timeout=STREAM_CLOSE_TIMEOUT_SECONDS)
    except asyncio.CancelledError:
        writer.transport.abort()
        raise
    except Exception:
        # SSL close_notify can stall on a dead peer. Closing only the writer
        # leaves its socket alive and makes Server.wait_closed() wait forever.
        writer.transport.abort()


async def write_error(writer: asyncio.StreamWriter, message: str) -> None:
    await write_json(writer, {"ok": False, "error": message[:300]})


async def bridge_streams(
    first_reader: asyncio.StreamReader,
    first_writer: asyncio.StreamWriter,
    second_reader: asyncio.StreamReader,
    second_writer: asyncio.StreamWriter,
) -> None:
    termination = None

    def record_termination(reason, direction, stage, error=None):
        nonlocal termination
        if termination is not None:
            return
        # Record only fixed categories and a bounded code type. Exception
        # messages can contain secrets, paths or peer data and are not logged.
        error_type = "" if error is None else "".join(
            char for char in type(error).__name__ if char.isascii() and (char.isalnum() or char == "_")
        )[:64]
        termination = f"reason={reason} direction={direction} stage={stage}"
        if error_type:
            termination += f" error={error_type}"

    async def pump(reader, writer, direction):
        stage = "read"
        try:
            while True:
                stage = "read"
                data = await reader.read(COPY_BUFFER_BYTES)
                if not data:
                    record_termination("eof", direction, stage)
                    return
                stage = "write"
                writer.write(data)
                # Bound unsent TLS data independently of TCP's in-flight window.
                # A stalled peer must not keep both bridge tasks alive forever.
                stage = "drain"
                await asyncio.wait_for(writer.drain(), BRIDGE_WRITE_TIMEOUT_SECONDS)
        except asyncio.CancelledError:
            record_termination("cancelled", direction, stage)
            raise
        except asyncio.TimeoutError as error:
            record_termination("drain-timeout" if stage == "drain" else "timeout", direction, stage, error)
            raise
        except ConnectionError as error:
            record_termination("connection-error", direction, stage, error)
            raise
        except Exception as error:
            record_termination("error", direction, stage, error)
            raise

    tasks = {
        asyncio.create_task(pump(first_reader, second_writer, "first-to-second")),
        asyncio.create_task(pump(second_reader, first_writer, "second-to-first")),
    }
    try:
        await asyncio.wait(tasks, return_when=asyncio.FIRST_COMPLETED)
    finally:
        record_termination("cancelled", "bridge", "wait")
        for task in tasks:
            task.cancel()
        await asyncio.gather(*tasks, return_exceptions=True)
        await asyncio.gather(close_writer(first_writer, abort=True), close_writer(second_writer, abort=True))
        # Preserve the original teardown even when stderr is unavailable.
        # Exactly one terminal reason per bridge, never one per chunk/task.
        with contextlib.suppress(Exception):
            print(f"relay bridge ended: {termination}"[:256], file=sys.stderr, flush=True)


def configure_ssh_keepalive(writer):
    # A laptop losing its network may never send FIN. Probe the TCP peers so
    # detached VS Code sockets release their slots while idle healthy shells stay open.
    sock = writer.get_extra_info("socket")
    if sock is None:
        return
    with contextlib.suppress(OSError):
        sock.setsockopt(socket.SOL_SOCKET, socket.SO_KEEPALIVE, 1)
    for name, value in (("TCP_KEEPIDLE", 45), ("TCP_KEEPINTVL", 15), ("TCP_KEEPCNT", 3), ("TCP_USER_TIMEOUT", 90000)):
        option = getattr(socket, name, None)
        if option is not None:
            with contextlib.suppress(OSError):
                sock.setsockopt(socket.IPPROTO_TCP, option, value)


def validate_congestion_control(value: str) -> str:
    if value not in ("", "cubic", "bbr"):
        raise ValueError("tcp_congestion_control must be empty, cubic or bbr")
    return value


def configure_transport(writer: asyncio.StreamWriter, congestion_control: str = "") -> None:
    # SSL transports otherwise permit a large plaintext backlog before drain()
    # applies backpressure. This changes no encrypted bytes and never drops or
    # reorders a chunk inside an end-to-end authenticated RemoteDesk message.
    writer.transport.set_write_buffer_limits(
        high=WRITE_BUFFER_HIGH_BYTES, low=WRITE_BUFFER_LOW_BYTES)
    sock = writer.get_extra_info("socket")
    if sock is None:
        return
    options = [(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)]
    if hasattr(socket, "TCP_NOTSENT_LOWAT"):
        options.append((socket.IPPROTO_TCP, socket.TCP_NOTSENT_LOWAT, TCP_NOTSENT_LOWAT_BYTES))
    if congestion_control and hasattr(socket, "TCP_CONGESTION"):
        options.append((socket.IPPROTO_TCP, socket.TCP_CONGESTION, congestion_control.encode("ascii")))
    for level, name, value in options:
        # Per-socket only. Older kernels/containers retain their working TCP
        # implementation; no global sysctl, routing or firewall changes.
        with contextlib.suppress(OSError, AttributeError, NotImplementedError):
            sock.setsockopt(level, name, value)


def normalize_text(value, fallback: str, max_length: int) -> str:
    if not isinstance(value, str) or not value.strip():
        return fallback
    return value.strip()[:max_length]


def normalize_uuid(value, label: str) -> str:
    if not isinstance(value, str):
        raise ValueError(f"{label}无效")
    try:
        return str(uuid.UUID(value))
    except ValueError as exc:
        raise ValueError(f"{label}无效") from exc


def normalize_device_id(value) -> str:
    return normalize_uuid(value, "设备标识")


def normalize_build_stamp(value) -> Optional[str]:
    if (
        isinstance(value, str)
        and len(value) == 14
        and value.isascii()
        and value.isdigit()
    ):
        return value
    return None


def load_config(path: str) -> dict:
    with open(path, "r", encoding="utf-8") as stream:
        config = json.load(stream)
    token = config.get("access_token")
    if not isinstance(token, str) or len(token) < 32:
        raise ValueError("access_token 缺失或过短")
    port = int(config.get("port", 56567))
    if port < 1 or port > 65535:
        raise ValueError("port 无效")
    for name in ("cert_file", "key_file"):
        if not isinstance(config.get(name), str) or not config[name]:
            raise ValueError(f"{name} 缺失")
    validate_congestion_control(config.get("tcp_congestion_control", ""))
    return config


class RelayRuntime:
    """Stable listener and control connections, replaceable request handlers."""

    def __init__(self, relay, config_path, config):
        self.current = relay
        self.config_path = config_path
        self.config = config
        self.source = Path(__file__).absolute()
        self.ticket = self.source.with_name(".live-sha256")
        self.owner = self.source.stat().st_uid
        self.changed = asyncio.Event()

    async def dispatch(self, reader, writer):
        # Resolve at accept, not at start_server. In-flight coroutines retain
        # their original module globals even across multiple deployments.
        await self.current.handle_connection(reader, writer)

    def _read(self, path, limit):
        with os.fdopen(os.open(path, os.O_RDONLY | os.O_NOFOLLOW | os.O_NONBLOCK), "rb") as stream:
            info = os.fstat(stream.fileno())
            if (not stat.S_ISREG(info.st_mode) or info.st_uid != self.owner or
                    info.st_mode & 0o022 or not 0 < info.st_size <= limit):
                raise ValueError("Unexpected live installation file")
            return stream.read(limit + 1)

    def _load(self):
        # No public reload command. Only the installer writes the short-lived
        # approval in the protected program directory after its ABI checks.
        directory = self.source.parent.stat()
        if (self.owner not in (0, os.geteuid()) or directory.st_uid != self.owner or
                directory.st_mode & 0o022):
            raise ValueError("Unexpected relay installation directory")
        digest = self._read(self.ticket, 64).decode("ascii")
        data = self._read(self.source, 2 * 1024 * 1024)
        if hashlib.sha256(data).hexdigest() != digest or load_config(self.config_path) != self.config:
            raise ValueError("Relay deployment changed")
        # Compile only those exact bytes. Never reuse a .pyc or mutate the
        # running module's globals. Dataclasses need a module during creation.
        name = "_remotedesk_relay_" + digest
        module = types.ModuleType(name)
        module.__file__ = str(self.source)
        sys.modules[name] = module
        try:
            exec(compile(data, module.__file__, "exec", dont_inherit=True), module.__dict__)
            if module.RELAY_SOURCE_SHA256 != digest:
                raise ValueError("Relay changed during activation")
            return digest, object.__new__(module.RelayServer)
        finally:
            sys.modules.pop(name, None)

    async def watch(self):
        while True:
            await self.changed.wait()
            self.changed.clear()
            try:
                digest, candidate = await asyncio.get_running_loop().run_in_executor(None, self._load)
                # Recheck after the executor yields. A rollback may already
                # have superseded this request, even before its signal arrives.
                if (self.changed.is_set() or self.current.stopping or
                        self._read(self.ticket, 64) != digest.encode("ascii")):
                    continue
                # Sharing the actual dictionary preserves integer counters,
                # reassigned device names, pending futures and all quotas.
                candidate.__dict__ = self.current.__dict__
                self.current = candidate
            except FileNotFoundError:
                continue  # No deployment in progress (e.g. manual SIGHUP).
            except Exception as error:
                print("live activation refused: " + type(error).__name__, file=sys.stderr, flush=True)


async def run(config_path: str) -> None:
    config = load_config(config_path)
    relay = RelayServer(config, deployment_dir=Path(config_path).absolute().parent if sys.platform == "linux" else None)
    runtime = RelayRuntime(relay, config_path, config)
    tls_context = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
    tls_context.minimum_version = ssl.TLSVersion.TLSv1_2
    tls_context.load_cert_chain(relay.cert_file, relay.key_file)
    server = await asyncio.start_server(
        runtime.dispatch,
        # asyncio owns separate sockets, preserving IPv4 if IPv6 is unavailable.
        None if relay.bind == "0.0.0.0" and config.get("enable_ipv6", True) else relay.bind,
        relay.port,
        ssl=tls_context,
        ssl_handshake_timeout=10,
        limit=MAX_HANDSHAKE_BYTES + COPY_BUFFER_BYTES,
        backlog=256,
    )
    stop = asyncio.Event()
    loop = asyncio.get_running_loop()
    for sig in (signal.SIGINT, signal.SIGTERM):
        with contextlib.suppress(NotImplementedError):
            loop.add_signal_handler(sig, stop.set)
    watcher = None
    if sys.platform == "linux":
        with contextlib.suppress(NotImplementedError):
            loop.add_signal_handler(signal.SIGHUP, runtime.changed.set)
            watcher = asyncio.create_task(runtime.watch())
            relay.live_reload = True
    sockets = ", ".join(str(sock.getsockname()) for sock in server.sockets)
    print(f"RemoteDesk relay listening on {sockets}", flush=True)
    try:
        await stop.wait()
    finally:
        server.close()
        if watcher is not None:
            watcher.cancel()
            await asyncio.gather(watcher, return_exceptions=True)
        await relay.shutdown()
        await server.wait_closed()


def main() -> int:
    if sys.argv[1:] == ["--version"]:
        print(RELAY_RELEASE_VERSION)
        return 0
    config_path = (
        sys.argv[1]
        if len(sys.argv) > 1
        else os.environ.get(
            "REMOTEDESK_RELAY_CONFIG",
            "/etc/remotedesk-relay/config.json",
        )
    )
    try:
        if sys.argv[1:] == ["--publish-updates"]:
            publish_updates(Path("/etc/remotedesk-relay/updates"), sys.stdin.buffer)
            return 0
        asyncio.run(run(config_path))
        return 0
    except Exception as exc:
        print(f"fatal: {type(exc).__name__}: {exc}", file=sys.stderr)
        return 1


def publish_updates(directory, source):
    """Local admin/SSH entry point. No write operation is exposed on the relay protocol."""
    import fcntl
    try:
        directory.mkdir(mode=0o755)
    except FileExistsError:
        pass
    else:
        directory.chmod(0o755)
    if directory.is_symlink() or directory.stat().st_uid != os.geteuid() or directory.stat().st_mode & 0o022:
        raise ValueError("更新目录必须归发布账户所有，且其他账户不能写入。")
    with (directory / ".publish.lock").open("a+b") as lock, tempfile.TemporaryDirectory(dir=directory) as staging:
        fcntl.flock(lock, fcntl.LOCK_EX)
        length = int.from_bytes(source.read(4), "big")
        if not 0 < length <= 16384:
            raise ValueError("更新清单长度无效。")
        manifest = source.read(length)
        stage = Path(staging)
        pointer = stage / "current.json"
        pointer.write_bytes(manifest)
        candidate = UpdateChannel(stage)
        candidate.refresh()
        previous = UpdateChannel(directory)
        previous.refresh()
        if (set(candidate.tickets) != UPDATE_PLATFORMS or
                len({(t["version"], t["build"]) for t in candidate.tickets.values()}) != 1):
            raise ValueError("发布必须包含同一版本的全部平台包。")
        for platform, ticket in sorted(candidate.tickets.items()):
            old = previous.tickets.get(platform)
            if old and (update_version(old["version"]) > update_version(ticket["version"]) or
                        old["version"] == ticket["version"] and old != ticket):
                raise ValueError("不能降级或覆盖已发布的同版本。")
            size = ticket["size"]
            digest = hashlib.sha256()
            with (stage / (ticket["sha256"] + ".bin")).open("wb") as dest:
                while size:
                    data = source.read(min(size, 128 * 1024))
                    if not data:
                        raise ValueError("更新包传输中断。")
                    dest.write(data)
                    digest.update(data)
                    size -= len(data)
                dest.flush()
                os.fsync(dest.fileno())
                os.fchmod(dest.fileno(), 0o644)
            if not hmac.compare_digest(digest.hexdigest(), ticket["sha256"]):
                raise ValueError("更新包内容与发布清单不符。")
        if source.read(1):
            raise ValueError("更新包长度有误。")
        current = {ticket["sha256"] + ".bin" for ticket in candidate.tickets.values()}
        retirement = directory / ".retire.json"
        known = {ticket["sha256"] + ".bin" for ticket in previous.tickets.values()}
        if retirement.exists():
            with retirement.open("rb") as journal:
                entries = json.loads(journal.read(16385))
            if not isinstance(entries, list) or any(not isinstance(n, str) or not re.fullmatch(r"[0-9a-f]{64}\.bin", n) for n in entries):
                raise ValueError("清理记录无效，原文件已保留。")
            known.update(entries)
        # If publication stops between moving a package and switching the pointer,
        # a later successful publication can retire only these recorded payloads.
        planned = stage / ".retire.json"
        planned.write_text(json.dumps(sorted(known | current)), encoding="ascii")
        os.replace(planned, retirement)
        for name in current:
            os.replace(stage / name, directory / name)
        pointer.chmod(0o644)
        with pointer.open("rb") as stream:
            os.fsync(stream.fileno())
        os.replace(pointer, directory / "current.json")
        fd = os.open(directory, os.O_DIRECTORY)
        try:
            os.fsync(fd)
            for name in known - current:
                (directory / name).unlink(missing_ok=True)
            os.fsync(fd)
            retirement.unlink()
        finally:
            os.close(fd)
        print(f"已发布 {ticket['version']}，在线设备将在下次心跳收到更新。", flush=True)


if __name__ == "__main__":
    raise SystemExit(main())
