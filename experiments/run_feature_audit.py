#!/usr/bin/env python3
"""Product Windows client / physical Linux host, confined to a fresh Xvfb.

No local clipboard, physical input, installed configuration or service changes.
Key-authenticated SSH only; the test-session password stays in process pipes.
"""
import argparse
import hashlib
import io
import json
from pathlib import Path
import re
import secrets
import shlex
import subprocess
import sys
import tarfile
import time
import traceback
import uuid
from run_physical_interop import ROOT, WINDOWS, run


def read_relay_config(reader):
    """Read a bounded, already-approved relay identity before spawning children."""
    sys.path.insert(0, str(ROOT / "scripts/linux"))
    from remotedesk_linux_relay import RelayOptions
    try:
        raw = reader.readline(16385)
        if len(raw) > 16384:
            raise ValueError()
        value = json.loads(raw)
        if not isinstance(value, dict):
            raise ValueError()
        # Never reuse/replace an installed host's registration identity.
        value["deviceId"] = str(uuid.uuid4())
        value["publish"] = True
        return RelayOptions.from_dict(value).to_dict()
    except (TypeError, ValueError, AttributeError, OverflowError):
        raise ValueError("Invalid relay configuration on stdin; contents omitted") from None


def click_feedback_ms(client):
    timing = json.loads((client / "click-times.json").read_text(encoding="utf-8-sig"))
    samples = run(["ffmpeg", "-v", "error", "-i", str(client / "click.h264"), "-vf",
                   "crop=12:12:120:380,scale=1:1", "-vsync", "0", "-pix_fmt", "rgb24", "-f", "rawvideo", "pipe:1"])
    pixels = list(zip(samples[::3], samples[1::3], samples[2::3]))
    first_green = next((i for i, (r, g, b) in enumerate(pixels) if g > 110 and g > 2*r), None)
    if (len(pixels) != len(timing["arrivals"]) or not pixels or pixels[0][0] < 140
            or pixels[0][0] < 1.5*pixels[0][1] or first_green is None):
        raise RuntimeError("Cannot verify the click transition in decoded frames")
    elapsed_ms = round(timing["arrivals"][first_green] - timing["clickTime"], 1)
    if elapsed_ms < 0:
        raise RuntimeError("Changed frame preceded the click")
    return elapsed_ms


def run_client(config, inspect_paused, output, timeout):
    client_dir = Path(config["output"])
    deadline = time.monotonic() + timeout
    paused = None
    with (output / "probe.log").open("wb") as log, subprocess.Popen(
            [str(WINDOWS), "features"], stdin=subprocess.PIPE, stdout=log, stderr=log) as probe:
        try:
            probe.stdin.write(json.dumps(config).encode() + b"\n")
            probe.stdin.close()
            while probe.poll() is None:
                if paused is None and (client_dir / "inspect-paused-peer").is_file():
                    paused = inspect_paused()
                    (client_dir / "peer-inspected").touch()
                if time.monotonic() >= deadline:
                    raise TimeoutError("Windows feature probe exceeded its deadline")
                time.sleep(.1)
        finally:
            if probe.poll() is None:
                probe.kill()
                probe.wait(timeout=10)
    print((output / "probe.log").read_text(encoding="utf-8", errors="replace"), flush=True)
    return probe.returncode, paused


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--linux", required=True)
    parser.add_argument("--direct-host", help="Desktop address when --linux uses a separate SSH management alias")
    parser.add_argument("--output", required=True)
    parser.add_argument("--linux-path", help="Prepend these user-installed tools and Python to PATH on the test host")
    parser.add_argument("--host-sources", type=Path, default=ROOT / "scripts/linux", help="Linux application files to test")
    parser.add_argument("--measure-click", action="store_true", help="Measure click feedback in the decoded H.264 stream")
    parser.add_argument("--idle-seconds", type=int, default=0, metavar="0..120",
                        help="Keep the owned desktop static and wait before the first click")
    parser.add_argument("--relay-stdin", action="store_true",
                        help="Read verified serverAddress/port/accessToken/tlsCertificateSha256 JSON on stdin; never deploys or falls back to LAN")
    args = parser.parse_args()
    if not 0 <= args.idle_seconds <= 120:
        parser.error("--idle-seconds must be between 0 and 120")
    if args.relay_stdin and args.direct_host:
        parser.error("--direct-host applies only to a direct desktop session")
    relay = read_relay_config(sys.stdin) if args.relay_stdin else None
    route = dict(relay=relay) if relay else {}
    output = Path(args.output).resolve()
    output.mkdir(parents=True, exist_ok=False)
    ssh_options = ["-o", "BatchMode=yes", "-o", "StrictHostKeyChecking=yes", "-o", "ConnectTimeout=10"]
    ssh = ["ssh", *ssh_options, args.linux]
    report = {"complete": False, "scope": "Actual Windows product client to physical Linux host on fresh owned Xvfb",
              "route": "native public relay TLS/TCP; no LAN fallback" if relay else "direct LAN"}
    remote = ""
    child = None
    log = None
    def sh(command, **kwargs): return run(ssh + [command], **kwargs)
    tool_path = ("export PATH=" + shlex.quote(args.linux_path) + ':"$PATH"; ') if args.linux_path else ""
    try:
        remote = sh("mktemp -d /tmp/remotedesk-feature-XXXXXXXX").decode().strip()
        if not re.fullmatch(r"/tmp/remotedesk-feature-[A-Za-z0-9]{8}", remote):
            remote = ""
            raise RuntimeError("Unexpected remote staging path")
        report["ownedRemoteDirectory"] = remote
        archive = output / "sources.tar.gz"
        with tarfile.open(archive, "w:gz") as tar:
            for path in args.host_sources.glob("*.py"):
                tar.add(path, arcname="scripts/linux/" + path.name)
            path = ROOT / "experiments/interop_linux_node.py"
            tar.add(path, arcname=path.relative_to(ROOT))
        run(["scp", *ssh_options, "-q", str(archive), args.linux + ":" + remote + "/sources.tar.gz"])
        sh(f"tar -xzf {remote}/sources.tar.gz -C {remote}")
        password = secrets.token_urlsafe(24)
        log = (output / "host-process.log").open("wb")
        launch = (tool_path + f"umask 077; export XDG_CONFIG_HOME={remote}/config REMOTEDESK_ISOLATED_XVFB=1; "
                  f'exec xvfb-run -a -s "-screen 0 1920x1080x24 -nolisten tcp -noreset" '
                  f"python3 -u {remote}/experiments/interop_linux_node.py host --output {remote}/host")
        child = subprocess.Popen(ssh + [launch],
                                 stdin=subprocess.PIPE, stdout=log, stderr=log)
        child.stdin.write(json.dumps(dict(password=password, featureFixtures=True, useOwnedDisplay=True, staticDesktop=bool(args.idle_seconds),
                                          bindAddress="127.0.0.1" if relay else "0.0.0.0", **route)).encode() + b"\n")
        child.stdin.close()
        endpoint = None
        for _ in range(70):
            if child.poll() is not None: raise RuntimeError("Owned Linux host stopped before startup")
            try:
                endpoint = json.loads(sh(f"cat {remote}/host/endpoint.json"))
                break
            except RuntimeError: time.sleep(.5)
        if not endpoint or not re.fullmatch(r":\d+", endpoint["display"]):
            raise RuntimeError("Owned Linux Xvfb endpoint is unavailable")
        report["endpoint"] = endpoint
        config = dict(host=args.direct_host or args.linux.split("@")[-1], port=endpoint["port"], password=password,
                      output=str(output / "client"), ownedInputFixture=True, verifyPausedPeer=True, measureClick=args.measure_click,
                      idleSeconds=args.idle_seconds, **route)
        if not relay:
            report["directHost"] = config["host"]
        def inspect_paused():
            # The viewer is holding the same live connection, before its retry or resume.
            script = f"""
import json, os, subprocess
from pathlib import Path
root = Path({(remote + '/host')!r})
receive = root / 'receive'
target = json.loads((root / 'target.json').read_text(encoding='utf-8'))
location = subprocess.check_output(['xdotool', 'getmouselocation', '--shell'], text=True, timeout=5,
    env={{**os.environ, 'DISPLAY': {endpoint['display']!r}, 'XAUTHORITY': {endpoint['xauthority']!r}}})
position = dict(line.split('=', 1) for line in location.splitlines())
print(json.dumps(dict(clicks=target['clicks'], text=target['text'], wheelSteps=target['wheelSteps'],
                      pointer=[int(position['X']), int(position['Y'])], editorPress=target['editorPress'],
                      receiveDirectoryExists=receive.is_dir(), receivedEntries=sorted(p.name for p in receive.glob('*')))))
"""
            return json.loads(sh(tool_path + "python3 -", data=script.encode()))
        code, paused = run_client(config, inspect_paused, output, 500 if relay else 260)
        report["whilePaused"] = paused
        report["pausedInputVerified"] = bool(paused and paused["clicks"] == 1 and paused["wheelSteps"] == 0
                                             and paused["text"] == "A RemoteDesk 中文😀" and paused["pointer"] == paused["editorPress"])
        report["cancelCleanupVerifiedBeforeRetry"] = bool(paused and paused["receiveDirectoryExists"]
                                                          and not paused["receivedEntries"])
        # Read only files from this newly allocated test host. Never touch the
        # user's real graphical-session clipboard or enumerate their directories.
        inspect = f"""
import hashlib, json, os, subprocess, zipfile
from pathlib import Path
root = Path({(remote + '/host')!r})
files = []
for path in sorted((root / 'receive').rglob('*')):
    if not path.is_file(): continue
    row = dict(name=path.name, length=path.stat().st_size, sha256=hashlib.sha256(path.read_bytes()).hexdigest())
    if zipfile.is_zipfile(path):
        with zipfile.ZipFile(path) as archive:
            row['entries'] = {{entry: hashlib.sha256(archive.read(entry)).hexdigest() for entry in archive.namelist() if not entry.endswith('/')}}
    files.append(row)
clipboard = subprocess.run(['xclip', '-selection', 'clipboard', '-o'], env={{**os.environ, 'DISPLAY': {endpoint['display']!r},
    'XAUTHORITY': {endpoint['xauthority']!r}}}, capture_output=True, timeout=5)
target = json.loads((root / 'target.json').read_text())
print(json.dumps(dict(files=files, clicks=target['clicks'], wheelSteps=target['wheelSteps'],
    inputMatched=target['clicks'] == 2 and target['wheelSteps'] == 1 and target['text'] == 'A RemoteDesk 中文😀!',
    clipboardMatched=clipboard.returncode == 0 and clipboard.stdout.decode('utf-8') == 'RemoteDesk clipboard 中文😀')))
"""
        verified = json.loads(sh(tool_path + "python3 -", data=inspect.encode("utf-8")))
        report["remoteVerification"] = verified
        expected = hashlib.sha256(bytes(i % 239 for i in range(128 * 1024 + 31))).hexdigest()
        uploads = [row for row in verified["files"] if row["sha256"] == expected]
        empty = [row for row in verified["files"] if row["name"] == "empty.txt" and row["length"] == 0]
        nested = hashlib.sha256("nested 中文😀".encode()).hexdigest()
        directories = [row for row in verified["files"] if list(row.get("entries", {}).values()) == [nested]]
        retry_hash = hashlib.sha256("Retry after cancellation 中文😀\n".encode()).hexdigest()
        report["sameNameRetryVerified"] = any(row["name"] == "retry-after-cancel.bin" and row["sha256"] == retry_hash
                                              for row in verified["files"])
        report["uploadHashesVerified"] = len(uploads) == 2 and len({row["name"] for row in uploads}) == 2
        report["emptyFileVerified"] = len(empty) == 1
        report["directoryContentsVerified"] = len(directories) == 1
        report["client"] = json.loads((output / "client/features.json").read_text(encoding="utf-8-sig"))
        report["complete"] = (code == 0 and report["client"]["complete"] and report["pausedInputVerified"]
            and report["cancelCleanupVerifiedBeforeRetry"] and report["sameNameRetryVerified"] and
            report["uploadHashesVerified"] and report["emptyFileVerified"] and report["directoryContentsVerified"]
            and verified["clipboardMatched"] and verified["inputMatched"])
        if not report["complete"]:
            failures = [key for key in ("pausedInputVerified", "cancelCleanupVerifiedBeforeRetry", "sameNameRetryVerified",
                                        "uploadHashesVerified", "emptyFileVerified", "directoryContentsVerified") if not report[key]]
            failures.extend(key for key in ("inputMatched", "clipboardMatched") if not verified[key])
            report["failure"] = report["client"].get("failure") or f"Failed peer checks: {', '.join(failures)}"
        if args.measure_click and (output / "client/click-times.json").is_file():
            report["clickToChangedFrameMs"] = click_feedback_ms(output / "client")
    except Exception as error:
        report["complete"] = False
        report["failure"] = type(error).__name__ + ": " + str(error)
        report["failureLocation"] = [
            f"{Path(frame.filename).name}:{frame.lineno} in {frame.name}"
            for frame in traceback.extract_tb(error.__traceback__)
        ]
    finally:
        if remote:
            try:
                sh(f"touch {remote}/host/stop", check=False)
                if child: child.wait(timeout=15)
                if sh(f"if test -d {remote}/host; then echo present; fi").strip():
                    packed = sh(f"tar -czf - -C {remote}/host .", timeout=90)
                    with tarfile.open(fileobj=io.BytesIO(packed), mode="r:gz") as tar:
                        tar.extractall(output / "linux-evidence", filter="data")
                cleanup = f"""
import os, re, shutil
from pathlib import Path
p = Path({remote!r})
if (p.parent != Path('/tmp') or not re.fullmatch(r'remotedesk-feature-[A-Za-z0-9]{{8}}', p.name)
        or p.resolve() != p or p.stat().st_uid != os.getuid()):
    raise RuntimeError('Unexpected fixture directory during cleanup')
shutil.rmtree(p)
"""
                sh("python3 -", data=cleanup.encode())
                report["removedOwnedRemoteDirectory"] = True
            except Exception as error:
                report["cleanupFailure"] = type(error).__name__ + ": " + str(error)
                report["complete"] = False
        if child and child.poll() is None:
            child.terminate()
            child.wait(timeout=5)
        if log: log.close()
        (output / "result.json").write_text(json.dumps(report, ensure_ascii=False, indent=2), encoding="utf-8")
    print(json.dumps({"complete": report["complete"], "failure": report.get("failure"), "output": str(output)}))
    return 0 if report["complete"] else 1


if __name__ == "__main__":
    raise SystemExit(main())
