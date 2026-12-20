"""Run Linux GUI modules on private X11 displays. Run with python3 in Linux or WSL."""
from pathlib import Path
import os
import subprocess
import sys
import tempfile


def main() -> int:
    root = Path(__file__).resolve().parents[1]
    modules = [p for p in sorted((root / "tests").glob("test_*.py"))
               if "REMOTEDESK_RUN_TK_TESTS" in p.read_text(encoding="utf-8")]
    if not modules:
        raise SystemExit("No Tk test modules found.")
    # Tk focus state can outlive a destroyed interpreter. A fresh Python process
    # and X server per module also keep synthesized keys and clipboard events local.
    for module in modules:
        print(f"Running {module.name}", flush=True)
        with tempfile.TemporaryDirectory(prefix="remotedesk-x11-") as home:
            env = dict(os.environ, HOME=home, XDG_CONFIG_HOME=home, XDG_SESSION_TYPE="x11",
                       PYTHONDONTWRITEBYTECODE="1", REMOTEDESK_RUN_TK_TESTS="1", REMOTEDESK_ISOLATED_XVFB="1")
            for name in ("DISPLAY", "WAYLAND_DISPLAY", "XAUTHORITY"):
                env.pop(name, None)
            result = subprocess.run([
                "xvfb-run", "-a", "-s", "-screen 0 1920x1080x24 -nolisten tcp",
                sys.executable, "-X", "faulthandler", "-m", "unittest", "discover",
                "-s", "tests", "-p", module.name, "-v",
            ], cwd=root, env=env)
            if result.returncode:
                return result.returncode
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
