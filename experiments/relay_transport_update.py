#!/usr/bin/env python3
"""Check a known relay or apply a guarded, idle-only transport update.

Use the existing SSH host key and a pinned, authenticated health check on the
server. The access token and old configuration never leave the machine.
"""
import argparse
import getpass
import json
from pathlib import Path
import sys

SCRIPTS = Path(__file__).resolve().parents[1] / "scripts/relay"


# One remote process owns both locks through restart, verification and rollback.
# Closing the SSH channel cannot release a separate lock while a write continues.
TRANSACTION = r'''

def checked_health(config, expected, require_guard):
    value = exchange(config, {"role": "health"})
    if (value.get("ok") is not True or value.get("serverVersion") != expected[0]
            or value.get("serverSourceSha256") != expected[1]):
        raise DeploymentError("Running relay version/source differs from the installed server.")
    if value.get("busy") is not False:
        raise DeploymentError("Cannot confirm that the relay is idle, including SSH and pending sessions.")
    guard = value.get("deploymentGuard", 0)
    if type(guard) is not int or guard not in (0, 1) or (require_guard and guard != 1):
        raise DeploymentError("Deployment guard unavailable. Use the official installer in a maintenance window.")
    return guard


def online(config):
    ids = set()
    for offset in range(0, 512, 32):
        page = exchange(config, {"role": "directory", "offset": offset, "pageSize": 32})
        for row in page["devices"]:
            if row.get("busy") is not False or row.get("sshSessions", 0) != 0:
                raise DeploymentError("Relay directory reports an active desktop or SSH session.")
            ids.add(row["deviceId"])
        if page.get("nextOffset") is None:
            return ids
        if page["nextOffset"] != offset + 32:
            break
    raise DeploymentError("Invalid relay directory pagination.")


def inspect_server(expected_sha, tls_pin, require_guard):
    for directory in (CONFIG_DIR, INSTALL_DIR, STATE_DIR):
        if directory.is_symlink() or not directory.is_dir():
            raise DeploymentError("Invalid relay installation directory.")
    for path in (SERVER, CONFIG, CERT, KEY, METADATA, PENDING):
        regular_file(path)
    if PENDING.exists():
        raise DeploymentError("A pending deployment needs recovery.")
    current = identity(SERVER, required=True)
    if current[1] != expected_sha:
        raise DeploymentError("Installed relay differs from the inspected baseline.")
    config = read_config()
    cert = ssl.PEM_cert_to_DER_cert(CERT.read_text(encoding="ascii"))
    if hashlib.sha256(cert).hexdigest() != tls_pin:
        raise DeploymentError("TLS identity changed.")
    return current, config, checked_health(config, current, require_guard)


def install(candidate, policy, current, config, devices, report):
    with tempfile.TemporaryDirectory() as tmp:
        source = Path(tmp) / "candidate.py"
        source.write_bytes(candidate)
        incoming = identity(source, required=True)
    previous = json.loads(METADATA.read_bytes()) if METADATA.exists() else {}
    for version, digest in (current, (previous.get("version", "0.0.0"), previous.get("sha256"))):
        if version_tuple(incoming[0]) < version_tuple(version) or (incoming[0] == version and incoming[1] != digest):
            raise DeploymentError("Refusing a downgrade or a source change without a version bump.")
    if policy == "bbr":
        command("modprobe", "tcp_bbr")
        if "bbr" not in command("sysctl", "-n", "net.ipv4.tcp_available_congestion_control").stdout.split():
            raise DeploymentError("Installed kernel does not offer BBR.")
    updated = dict(config)
    if policy is not None:
        updated["tcp_congestion_control"] = "" if policy == "system" else policy
    if updated == config and current == incoming:
        report["unchanged"] = True
        return

    backup = Path(tempfile.mkdtemp(prefix="transport-backup-", dir=STATE_DIR))
    report["backup"] = str(backup)
    snapshot = {}
    for path in (SERVER, CONFIG, METADATA):
        if path.exists():
            attrs = path.stat()
            data = path.read_bytes()
            snapshot[path] = (data, stat.S_IMODE(attrs.st_mode), f"{attrs.st_uid}:{attrs.st_gid}")
            atomic_write(backup / path.name, data, 0o600)

    # If SSH drops mid-restart, finish locally rather than leaving a half-update.
    for signum in (signal.SIGHUP, signal.SIGINT, signal.SIGTERM):
        signal.signal(signum, signal.SIG_IGN)
    checked_health(config, current, True)
    atomic_write(PENDING, json_bytes({"backup": str(backup), "version": incoming[0]}), 0o600)
    try:
        atomic_write(SERVER, candidate, *snapshot[SERVER][1:])
        atomic_write(CONFIG, json_bytes(updated), *snapshot[CONFIG][1:])
        started = time.monotonic()
        command("systemctl", "restart", SERVICE)
        wait_healthy(updated, incoming)
        checked_health(updated, incoming, True)
        report["restartSeconds"] = round(time.monotonic() - started, 3)
        deadline = time.monotonic() + 35
        while True:
            after = online(updated)
            if devices.issubset(after):
                break
            if time.monotonic() >= deadline:
                raise DeploymentError("Registered hosts did not return after relay restart.")
            time.sleep(1)
        checked_health(updated, incoming, True)
        atomic_write(METADATA, json_bytes({"version": incoming[0], "sha256": incoming[1],
                                           "previousBackup": str(backup)}), 0o600)
        PENDING.unlink()
    except BaseException:
        command("systemctl", "stop", SERVICE, check=False)
        for path, snapshot_data in snapshot.items():
            atomic_write(path, *snapshot_data)
        if METADATA not in snapshot:
            METADATA.unlink(missing_ok=True)
        command("systemctl", "restart", SERVICE)
        wait_healthy(config, current)
        checked_health(config, current, True)
        PENDING.unlink()
        report["rolledBack"] = True
        raise
    report.update(applied=True, onlineAfter=len(after), newSha256=incoming[1],
                  congestionControl=updated.get("tcp_congestion_control") or "system default")


def run(expected_sha, tls_pin, candidate, policy, report):
    current, config, guard = inspect_server(expected_sha, tls_pin, candidate is not None)
    devices = online(config)
    if checked_health(config, current, candidate is not None) != guard:
        raise DeploymentError("Deployment guard changed during preflight.")
    report.update(previousSha256=current[1], serverVersion=current[0], onlineBefore=len(devices),
                  busyBefore=False, deploymentGuard=guard)
    if candidate is None:
        report["dryRun"] = True
        return

    lock = CONFIG_DIR / ".install.lock"
    regular_file(lock)
    with os.fdopen(os.open(lock, os.O_RDONLY | os.O_NOFOLLOW), "rb") as installer:
        fcntl.flock(installer, fcntl.LOCK_EX | fcntl.LOCK_NB)
        directory = os.open(CONFIG_DIR, os.O_RDONLY | os.O_DIRECTORY | os.O_NOFOLLOW)
        try:
            fcntl.flock(directory, fcntl.LOCK_EX | fcntl.LOCK_NB)
            if inspect_server(expected_sha, tls_pin, True) != (current, config, guard):
                raise DeploymentError("Relay configuration changed during preflight.")
            report["globalCongestionControl"] = command("sysctl", "-n", "net.ipv4.tcp_congestion_control").stdout.strip()
            install(candidate, policy, current, config, devices, report)
        finally:
            os.close(directory)


def remote_main(*args):
    report = {"scope": "owned relay only; idle connections; no routes/firewall/global TCP settings changed",
              "applied": False, "rolledBack": False}
    try:
        run(*args, report)
    except BlockingIOError:
        report["error"] = "An installer or relay session is active. Retry when idle."
    except DeploymentError as error:
        report["error"] = str(error)
    except Exception as error:
        report["error"] = "Relay check/update failed: " + type(error).__name__
    print(json.dumps(report), flush=True)
    return int("error" in report)
'''


def remote_program(expected_sha, tls_pin, candidate, policy):
    # Reuse the shipped installer's file, version and pinned TLS checks. Never
    # import or execute source retrieved from the remote installation.
    installer = (SCRIPTS / "install_remotedesk_relay.sh").read_text(encoding="utf-8")
    _, begin, body = installer.partition("\nTOKEN_INPUT\n")
    helpers, end, _ = body.partition("\ndef unit_bytes():")
    if not begin or not end:
        raise RuntimeError("Relay installer helpers unavailable.")
    args = (expected_sha.lower(), tls_pin.lower(), candidate, policy)
    return (helpers + TRANSACTION + "\nraise SystemExit(remote_main(*" + repr(args) + "))\n").encode()


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--host", required=True)
    parser.add_argument("--expected-sha256", required=True)
    parser.add_argument("--tls-pin", required=True)
    parser.add_argument("--output", required=True)
    parser.add_argument("--apply", action="store_true")
    parser.add_argument("--congestion-control", choices=("system", "cubic", "bbr"),
                        help="Select a relay-only socket policy; bbr loads its already-installed kernel module")
    args = parser.parse_args()
    import paramiko

    output = Path(args.output).resolve()
    output.mkdir(parents=True, exist_ok=False)
    candidate = (SCRIPTS / "remotedesk_relay_server.py").read_bytes() if args.apply else None
    program = remote_program(args.expected_sha256, args.tls_pin, candidate, args.congestion_control)
    with paramiko.SSHClient() as client:
        client.load_host_keys(str(Path.home() / ".ssh/known_hosts"))
        client.set_missing_host_key_policy(paramiko.RejectPolicy())
        client.connect(args.host, username="root", password=getpass.getpass("Relay SSH password (hidden): "),
                       look_for_keys=False, allow_agent=False, timeout=10, auth_timeout=15)
        stdin, stdout, _ = client.exec_command("python3 -I -", timeout=300)
        stdin.write(program)
        stdin.flush()
        stdin.channel.shutdown_write()
        data = stdout.read(8192)
        status = stdout.channel.recv_exit_status()
    if not data:
        raise RuntimeError("No update result. Verify relay health before retrying.")
    report = json.loads(data)
    (output / "update.json").write_text(json.dumps(report, indent=2), encoding="utf-8")
    print(json.dumps(report), flush=True)
    return status


if __name__ == "__main__":
    sys.exit(main())
