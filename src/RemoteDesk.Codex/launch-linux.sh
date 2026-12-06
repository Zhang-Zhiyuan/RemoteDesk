run_codex() { exec "$1" -c thread_unload_delay_secs=1 app-server; }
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
