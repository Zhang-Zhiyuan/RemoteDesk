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
import base64, fcntl, json, os, socket, stat, subprocess, sys, time

if os.getsid(0) != os.getpid():
    # A shell background job still belongs to the SSH process group.
    # Only the proxy, not the owner of active turns, should see its hangup.
    os.setsid()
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

with subprocess.Popen([exe, "app-server", "--listen", "unix://" + path],
                      stdin=subprocess.DEVNULL) as child:
    unknown_since = None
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
                unknown_since = None
            except (OSError, ValueError, TypeError, AttributeError, KeyError):
                # A failed probe is not evidence that a turn stopped. Give
                # older builds without loaded/list a bounded grace period.
                if unknown_since is None:
                    unknown_since = time.monotonic()
                elif time.monotonic() - unknown_since >= 900:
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
        # A listener can exit without unlinking its socket. We still hold
        # owner.lock, so no successor can have published a new socket yet.
        try:
            entry = os.lstat(path)
            if stat.S_ISSOCK(entry.st_mode) and entry.st_uid == os.getuid():
                os.unlink(path)
        except FileNotFoundError:
            pass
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
draining_stdio() {
    # Older extension binaries only have JSON lines on stdin/stdout. Keep
    # their pipes separate from SSH so that an accepted turn can finish.
    python3 -I - "$1" 7<&0 <<'PY'
import json, os, subprocess, sys, threading

viewer = os.fdopen(7, "rb")
for _ in range(64):
    line = viewer.readline(8192)
    if line == b"\r\n":
        break
    if not line or not line.endswith(b"\n"):
        sys.exit(78)
else:
    sys.exit(78)

# The SSH command follows the viewer's lifetime. A separate session owns
# only our child and never signals an IDE, another viewer or a daemon.
read_end, write_end = os.pipe()
pid = os.fork()
if pid:
    os.close(write_end)
    status = os.read(read_end, 1)
    if status:
        sys.exit(status[0])
    sys.exit(78)
os.close(read_end)
os.setsid()
child = subprocess.Popen([sys.argv[1], "-c", "thread_unload_delay_secs=1", "app-server"],
                         stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.DEVNULL)
state = threading.Condition()
pending, active, completed = {}, {}, set()
detached = ended = False

def disconnect():
    global detached
    with state:
        detached = True
        state.notify_all()

def track(line, request):
    # Never replay requests or answer approvals. Observe only round-trip IDs
    # for turns submitted here, not subscriptions to an IDE's running work.
    # Skip allocations for unrelated history and inline images.
    if not request and not pending and b"turn/completed" not in line and b'"id"' not in line[:64]:
        return
    try:
        msg = json.loads(line)
        key, method = msg.get("id"), msg.get("method")
        with state:
            if request:
                if method == "turn/start" and type(key) in (int, str):
                    pending[key] = msg["params"]["threadId"]
            elif method in ("turn/started", "turn/completed"):
                params = msg["params"]
                thread, turn = params["threadId"], params["turn"]["id"]
                if method == "turn/started":
                    # A notification has no request id. An earlier turn on
                    # this thread may finish before our actual start reply.
                    pair = (thread, turn)
                    if pair not in completed and pair not in active.values():
                        for start, target in pending.items():
                            if thread == target and start not in active:
                                active[start] = pair
                                break
                else:
                    for start, pair in list(active.items()):
                        if pair == (thread, turn):
                            del active[start]
                    if thread in pending.values() and len(completed) < 64:
                        completed.add((thread, turn))
            elif method is None and key in pending:
                thread = pending.pop(key)
                active.pop(key, None)
                turn = (msg.get("result") or {}).get("turn") or {}
                pair = (thread, turn.get("id"))
                if turn.get("status") == "inProgress" and pair[1] and pair not in completed:
                    active[key] = pair
            if not pending:
                completed.clear()
            state.notify_all()
    except (ValueError, TypeError, AttributeError, KeyError, RecursionError):
        pass

def upstream():
    try:
        for line in viewer:
            if detached or not line.endswith(b"\n"):
                break
            track(line, True)
            data = memoryview(line)
            while data:
                data = data[os.write(child.stdin.fileno(), data):]
    except OSError:
        pass
    finally:
        disconnect()

def downstream():
    global ended
    try:
        for line in child.stdout:
            track(line, False)
            if not detached:
                try:
                    sys.stdout.buffer.write(line)
                    sys.stdout.buffer.flush()
                except OSError:
                    disconnect()
    finally:
        with state:
            ended = True
            state.notify_all()

def release_viewer(code):
    # Drop *all* SSH descriptors, even when the peer merely closed stdin.
    null = os.open(os.devnull, os.O_RDWR)
    for fd in (0, 1, 2, 7):
        os.dup2(null, fd)
    os.close(null)
    try:
        os.write(write_end, bytes([code if 0 <= code < 256 else 78]))
    except BrokenPipeError:
        pass
    os.close(write_end)

try:
    os.write(1, b"RD-CODEX-STDIO/2\r\n")
    threading.Thread(target=upstream, daemon=True).start()
    threading.Thread(target=downstream, daemon=True).start()
    with state:
        state.wait_for(lambda: detached or ended)
        if detached:
            release_viewer(0)
            # EOF can race the acceptance reply. Only confirmed work earns
            # the longer drain window, with a cap for stuck approval prompts.
            state.wait_for(lambda: ended or not pending, timeout=15)
            state.wait_for(lambda: ended or not active, timeout=6 * 3600)
finally:
    try:
        child.stdin.close()
    except OSError:
        pass
    try:
        status = child.wait(timeout=10)
    except subprocess.TimeoutExpired:
        child.terminate()
        status = child.wait()
    if not detached:
        release_viewer(status)
    os._exit(0)
PY
    exit $?
}
run_codex() {
    # A CLI may understand daemon commands without providing a proxy.
    # Probe before starting anything and keep the viewer's greeting untouched.
    if proxy_help=$("$1" app-server proxy --help </dev/null 2>/dev/null); then
        if "$1" app-server daemon version </dev/null >/dev/null 2>&1 ||
            { "$1" app-server daemon start </dev/null >/dev/null 2>&1 &&
              "$1" app-server daemon version </dev/null >/dev/null 2>&1; }; then
            exec "$1" app-server proxy
        fi
        case "$proxy_help" in
            *--sock*) temporary_server "$1"; exec 8<&- 9>&- ;;
        esac
    fi
    if [ "$(uname -s)" = Linux ] && command -v python3 >/dev/null; then
        draining_stdio "$1"
    fi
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
        version() { "$1" --version </dev/null 2>/dev/null | sed -n 's/^codex-cli \([0-9]*\.[0-9]*\.[0-9]*\).*/\1/p'; }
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
