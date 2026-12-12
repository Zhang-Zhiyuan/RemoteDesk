#!/usr/bin/env python3
"""Run Tk integration tests on disposable displays, one interpreter per module.

Tk 8.6 may crash in focus_force after other modules destroy their Tk roots.
Do not set the owned-display flags on a user's desktop. This launcher starts
Xvfb before the application or any test module is imported.
"""
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile

ROOT = Path(__file__).resolve().parents[1]


def main() -> int:
    if not shutil.which("xvfb-run"):
        raise SystemExit("Install Xvfb and xauth to run the Linux GUI checks.")
    modules = sorted(p for p in (ROOT / "tests").glob("test_*.py")
                     if "REMOTEDESK_RUN_TK_TESTS" in p.read_text(encoding="utf-8"))
    if not modules:
        raise SystemExit("No Tk test modules found.")
    failures = []
    for module in modules:
        for dpi in ((96, 120, 144, 192) if module.stem == "test_linux_dpi_layout" else (96,)):
            label = f"{module.name} ({dpi} dpi)"
            print(label, flush=True)
            with tempfile.TemporaryDirectory(prefix="remotedesk-tk-") as home:
                env = {**os.environ, "HOME": home, "XDG_CONFIG_HOME": home + "/.config",
                       "XDG_CACHE_HOME": home + "/.cache", "PYTHONDONTWRITEBYTECODE": "1",
                       "REMOTEDESK_ISOLATED_XVFB": "1", "REMOTEDESK_RUN_TK_TESTS": "1",
                       "REMOTEDESK_EXPECT_DPI": str(dpi)}
                for name in ("DISPLAY", "WAYLAND_DISPLAY", "XAUTHORITY", "DBUS_SESSION_BUS_ADDRESS", "SSH_AUTH_SOCK"):
                    env.pop(name, None)
                command = ["xvfb-run", "-a", "-s", f"-screen 0 1920x1080x24 -nolisten tcp -dpi {dpi}",
                           sys.executable, "-X", "faulthandler", "-m", "unittest",
                           "discover", "-s", "tests", "-p", module.name]
                if subprocess.run(command, env=env, cwd=ROOT).returncode:
                    failures.append(label)
    if failures:
        print("Failed modules", *failures, sep="\n", file=sys.stderr)
    return int(bool(failures))


if __name__ == "__main__":
    raise SystemExit(main())
