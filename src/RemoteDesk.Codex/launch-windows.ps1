$ErrorActionPreference = 'Stop'
$client = Get-Command -Name 'codex.exe','codex.cmd' -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
if ($client) {
    & $client.Source -c thread_unload_delay_secs=1 app-server
    exit $LASTEXITCODE
}
$arch = if ($env:PROCESSOR_ARCHITECTURE -eq 'ARM64') { 'windows-aarch64' } else { 'windows-x86_64' }
foreach ($product in '.vscode','.vscode-insiders','.vscode-server') {
    $extensions = Join-Path $env:USERPROFILE "$product\extensions"
    if (-not [IO.Directory]::Exists($extensions)) { continue }
    foreach ($extension in (Get-ChildItem -LiteralPath $extensions -Filter 'openai.chatgpt-*' -Directory | Sort-Object LastWriteTime -Descending)) {
        $binary = Join-Path $extension.FullName "bin\$arch\codex.exe"
        if ([IO.File]::Exists($binary)) {
            & $binary -c thread_unload_delay_secs=1 app-server
            exit $LASTEXITCODE
        }
    }
}
[Console]::Error.WriteLine('RemoteDesk: Codex was not found in this SSH account.')
exit 127
