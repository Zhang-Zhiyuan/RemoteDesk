temporary_server() {
    # Extension and npm builds may provide the official Unix transport but
    # lack the standalone package required by "daemon start".
    [ "$(uname -s)" = Linux ] && [ "$(id -u)" != 0 ] || return 1
    command -v flock >/dev/null && command -v python3 >/dev/null || return 1
    home=${CODEX_HOME:-"$HOME/.codex"}
    [ -d "$home" ] || return 1
    dir=$home/remotedesk
    sock=$dir/panel.sock
    [ "${#sock}" -lt 108 ] || return 1
    mkdir -m 700 -- "$dir" 2>/dev/null || :
    [ -d "$dir" ] && [ ! -L "$dir" ] && [ -w "$dir" ] && [ "$(stat -c %u:%a -- "$dir")" = "$(id -u):700" ] || return 1
    "$1" app-server proxy --help 2>/dev/null | grep -q -- '--sock' || return 1

    # Each proxy holds a shared viewer lock. Only one server may own this
    # account's socket, including while a controller is reconnecting.
    exec 8<"$dir"
    flock -s -w 3 8 || return 1
    [ ! -L "$dir/owner.lock" ] && { [ ! -e "$dir/owner.lock" ] || [ -f "$dir/owner.lock" ]; } || return 1
    exec 9>>"$dir/owner.lock"
    if flock -n 9; then
        if [ -S "$sock" ]; then rm -f -- "$sock" || return 1; fi
        # This helper owns only its child, never the account's managed daemon.
        # Its lock is independent of the proxy's shared lock on descriptor 8.
        python3 -I - "$1" "$sock" 8<"$dir" >/dev/null 2>&1 <<'PY' &
import base64, fcntl, json, os, socket, subprocess, sys

exe, path = sys.argv[1:]

def has_work():
    # Ask only for the presence of a loaded thread on this private Unix
    # socket. No history, messages or approvals are read or resumed.
    with socket.socket(socket.AF_UNIX) as sock:
        sock.settimeout(2)
        sock.connect(path)
        key = base64.b64encode(os.urandom(16))
        sock.sendall(b"GET / HTTP/1.1\r\nHost: localhost\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n"
                     b"Sec-WebSocket-Key: " + key + b"\r\nSec-WebSocket-Version: 13\r\n\r\n")
        with sock.makefile("rb") as stream:
            if not stream.readline(4096).startswith(b"HTTP/1.1 101 "):
                raise ValueError()
            for _ in range(32):
                if stream.readline(4096) == b"\r\n":
                    break
            else:
                raise ValueError()
            def send(msg):
                data = json.dumps(msg, separators=(",", ":")).encode()
                if len(data) > 125:
                    raise ValueError()
                mask = os.urandom(4)
                sock.sendall(bytes([129, 128 + len(data)]) + mask +
                             bytes(b ^ mask[i % 4] for i, b in enumerate(data)))
            def reply(num):
                for _ in range(32):
                    op, size = stream.read(2)
                    if op != 129 or size > 126:
                        raise ValueError()
                    if size == 126:
                        size = int.from_bytes(stream.read(2), "big")
                    msg = json.loads(stream.read(size))
                    if msg.get("id") == num:
                        return msg["result"]
                raise ValueError()
            send({"id":1,"method":"initialize","params":{"clientInfo":{"name":"remotedesk_idle","version":"1"}}})
            reply(1)
            send({"method":"initialized","params":{}})
            send({"id":2,"method":"thread/loaded/list","params":{"limit":1}})
            return bool(reply(2)["data"])

with subprocess.Popen([exe, "-c", "thread_unload_delay_secs=1", "app-server",
                       "--listen", "unix://" + path], stdin=subprocess.DEVNULL) as child:
    failures = 0
    try:
        while child.poll() is None:
            fcntl.flock(8, fcntl.LOCK_EX)
            fcntl.flock(8, fcntl.LOCK_UN)
            try:
                child.wait(timeout=20)
                break
            except subprocess.TimeoutExpired:
                pass
            try:
                fcntl.flock(8, fcntl.LOCK_EX | fcntl.LOCK_NB)
            except BlockingIOError:
                continue
            # A server draining after SIGTERM rejects new turns and drops
            # reattached viewers as soon as the pending reply completes.
            try:
                if not has_work():
                    break
                failures = 0
            except (OSError, ValueError, TypeError, AttributeError, KeyError):
                failures += 1
                if failures >= 3:
                    break
            fcntl.flock(8, fcntl.LOCK_UN)
    finally:
        # A single SIGTERM requests a graceful drain even on older builds
        # without thread/loaded/list. Never force-stop a running turn.
        if child.poll() is None:
            child.terminate()
        try:
            child.wait(timeout=1)
        except subprocess.TimeoutExpired:
            fcntl.flock(8, fcntl.LOCK_UN)
            child.wait()
        # Hand off ownership before admitting new viewers to avoid a race
        # between the old listener exiting and the next proxy starting.
        fcntl.flock(9, fcntl.LOCK_UN)
        fcntl.flock(8, fcntl.LOCK_UN)
PY
    fi
    exec 9>&-
    i=0
    while [ ! -S "$sock" ] && [ "$i" -lt 100 ]; do
        sleep .05
        i=$((i+1))
    done
    [ -S "$sock" ] || return 1
    exec "$1" app-server proxy --sock "$sock"
}
run_codex() {
    # The SSH channel owns only the proxy. The account's daemon owns its turns.
    if "$1" app-server daemon version >/dev/null 2>&1 || "$1" app-server daemon start >/dev/null 2>&1; then
        exec "$1" app-server proxy
    fi
    temporary_server "$1"
    exec 8<&- 9>&-
    cr=$(printf '\r')
    while IFS= read -r line; do
        if [ "$line" = "$cr" ]; then
            printf 'RD-CODEX-STDIO/1\r\n'
            exec "$1" -c thread_unload_delay_secs=1 app-server
        fi
    done
    exit 78
}
# A non-interactive SSH shell may omit ~/.local/bin and select an older
# system CLI that cannot run the account's configured model.
user_cli=$HOME/.local/bin/codex
if command -v codex >/dev/null 2>&1; then
    if [ -x "$user_cli" ] && [ ! "$user_cli" -ef "$(command -v codex)" ]; then
        version() { "$1" --version 2>/dev/null | sed -n 's/^codex-cli \([0-9]*\.[0-9]*\.[0-9]*\).*/\1/p'; }
        installed=$(version codex)
        local_version=$(version "$user_cli")
        if [ -n "$installed" ] && [ -n "$local_version" ] && [ "$installed" != "$local_version" ] &&
            [ "$(printf '%s\n' "$installed" "$local_version" | sort -V | tail -1)" = "$local_version" ]; then
            run_codex "$user_cli"
        fi
    fi
    run_codex codex
fi
if [ -x "$user_cli" ]; then run_codex "$user_cli"; fi
case "$(uname -m)" in
    x86_64) arch=linux-x86_64 ;;
    aarch64|arm64) arch=linux-aarch64 ;;
    *) arch=unknown ;;
esac
for root in "$HOME/.vscode-server/extensions" "$HOME/.vscode/extensions" "$HOME/.vscode-insiders/extensions"; do
    client=$(printf '%s\n' "$root"/openai.chatgpt-*/bin/"$arch"/codex | sort -Vr | head -n 1)
    if [ -x "$client" ]; then run_codex "$client"; fi
done
echo "RemoteDesk: Codex was not found in this SSH account." >&2
exit 127
