run_codex() {
    # The SSH channel owns only the proxy. The account's daemon owns its turns.
    if "$1" app-server daemon start >/dev/null 2>&1; then exec "$1" app-server proxy; fi
    cr=$(printf '\r')
    while IFS= read -r line; do
        if [ "$line" = "$cr" ]; then
            printf 'RD-CODEX-STDIO/1\r\n'
            exec "$1" -c thread_unload_delay_secs=1 app-server
        fi
    done
    exit 78
}
if command -v codex >/dev/null 2>&1; then run_codex codex; fi
if [ -x "$HOME/.local/bin/codex" ]; then run_codex "$HOME/.local/bin/codex"; fi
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
