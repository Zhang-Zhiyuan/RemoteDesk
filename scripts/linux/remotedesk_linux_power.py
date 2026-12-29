"""Temporary, host-scoped idle protection. No changes to system power policy."""
from __future__ import annotations

from contextlib import suppress
import os
from pathlib import Path
import shutil
import subprocess
import threading
import time


def is_wsl() -> bool:
    return bool(os.environ.get("WSL_INTEROP") or
                (hasattr(os, "uname") and "microsoft" in os.uname().release.lower()))


def on_external_power(root: Path = Path("/sys/class/power_supply")) -> bool | None:
    """Ignore peripheral batteries. No supplies on a normal desktop means fixed power."""
    try:
        sources = list(root.iterdir())
    except OSError:
        return None
    has_input = has_battery = charging = uncertain = False
    for source in sources:
        try:
            scope = source / "scope"
            if scope.exists() and scope.read_text().strip() == "Device":
                continue
            kind = (source / "type").read_text().strip()
            if kind in ("Battery", "UPS"):
                has_battery = True
                status = source / "status"
                if status.exists() and status.read_text().strip() == "Charging":
                    charging = True
                continue
            online = source / "online"
            if online.exists():
                state = online.read_text().strip()
                if state in ("1", "2"):
                    return True
                if state == "0":
                    has_input = True
                else:
                    uncertain = True
        except (OSError, UnicodeError):
            # A hot-unplugged or unreadable peripheral must not hide another
            # supply that positively reports external power.
            uncertain = True
    if has_input:
        return False if not uncertain else None
    if charging:
        return True
    return None if has_battery or uncertain else True


def _idle_action() -> str | None:
    # Ask logind which policy is actually active, including distribution
    # defaults and drop-ins. A generic idle lock can also inhibit auto-lock.
    try:
        result = subprocess.run(
            ["busctl", "--system", "get-property", "org.freedesktop.login1",
             "/org/freedesktop/login1", "org.freedesktop.login1.Manager", "IdleAction"],
            stdin=subprocess.DEVNULL, capture_output=True, timeout=2, check=True, text=True)
        output = result.stdout.strip()
        return output[3:-1] if output.startswith('s "') and output.endswith('"') else None
    except (OSError, subprocess.SubprocessError, UnicodeError):
        return None


_SLEEP_ACTIONS = {"suspend", "hibernate", "hybrid-sleep", "suspend-then-hibernate", "sleep"}


def inhibitor_commands():
    reason = "RemoteDesk 被控端正在接电等待连接"
    desktop = os.environ.get("XDG_CURRENT_DESKTOP", "").lower().split(":")
    gnome = shutil.which("gnome-session-inhibit")
    if gnome and "gnome" in desktop:
        yield [gnome, "--app-id", "RemoteDesk", "--inhibit", "suspend", "--reason", reason]
    systemd = shutil.which("systemd-inhibit")
    if systemd:
        # Inhibit logind's idle action, not explicit suspend, lid switches or shutdown.
        yield [systemd, "--what=idle", "--mode=block", "--who=RemoteDesk", "--why=" + reason]


def _release(process):
    # Only the GUI process holds the write end. A crash also sends EOF to cat.
    with suppress(OSError):
        process.stdin.close()
    try:
        process.wait(timeout=2)
    except subprocess.TimeoutExpired:
        with suppress(OSError):
            process.kill()
        process.wait()


class HostPower:
    """All sysfs reads and helper startup/shutdown happen off the Tk thread."""

    def __init__(self, notify):
        self._notify = notify
        self._policy_note = None
        self._check_after = 0.0
        self._stop = threading.Event()
        self._thread = threading.Thread(target=self._run, name="RemoteDeskHostPower", daemon=True)

    def start(self):
        self._thread.start()

    def close(self):
        self._stop.set()

    def _can_inhibit_idle(self):
        action = _idle_action()
        self._check_after = time.monotonic() + 60
        if action in _SLEEP_ACTIONS:
            return True
        self._policy_note = {
            "ignore": "系统未设置空闲睡眠，桌面仍按自身电源策略运行",
            "lock": "系统空闲时仅锁屏，保留自动锁屏",
            None: "无法确认系统空闲策略，未阻止睡眠，将自动重试",
        }.get(action, "系统空闲动作不是睡眠，保留原设置")
        return False

    def _acquire(self):
        self._policy_note = None
        for command in inhibitor_commands():
            if "--what=idle" in command and not self._can_inhibit_idle():
                continue
            if self._stop.is_set():
                break
            try:
                process = subprocess.Popen([*command, "/bin/cat"], stdin=subprocess.PIPE,
                                           stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
            except OSError:
                continue
            if not self._stop.wait(0.4) and process.poll() is None:
                return process
            _release(process)
        return None

    def _run(self):
        process = previous = None
        try:
            while not self._stop.is_set():
                ac = on_external_power()
                if process is not None and (not ac or process.poll() is not None):
                    _release(process)
                    process = None
                if (process is not None and "--what=idle" in process.args
                        and time.monotonic() >= self._check_after and not self._can_inhibit_idle()):
                    _release(process)
                    process = None
                elif ac and process is None:
                    process = self._acquire()
                if self._stop.is_set():
                    break
                if process is not None:
                    state = ("已申请阻止桌面自动挂起" if "--inhibit" in process.args
                             else "已申请阻止系统空闲休眠，桌面策略可能另有限制")
                elif ac is None:
                    state = "电源状态未知，已暂停"
                elif not ac:
                    state = "正在使用电池，已暂停"
                else:
                    state = self._policy_note or "系统未接受防睡眠请求，将自动重试"
                if previous != state:
                    self._notify(self, state)
                    previous = state
                if self._stop.wait(60 if ac and process is None else 5):
                    break
        finally:
            if process is not None:
                _release(process)
