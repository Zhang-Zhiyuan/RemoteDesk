$ErrorActionPreference = 'Stop'
function Connect-Codex([string]$exe) {
    $ErrorActionPreference = 'Continue'
    $arguments = 'app-server proxy'
    & $exe app-server daemon version 2>$null | Out-Null
    if ($LASTEXITCODE -ne 0) {
        & $exe app-server daemon start 2>$null | Out-Null
        if ($LASTEXITCODE -ne 0) {
            # Consume the viewer's greeting before switching to private stdio.
            $inputStream = [Console]::OpenStandardInput()
            $lineLength = 0
            for ($i = 0; $i -lt 8192; $i++) {
                $value = $inputStream.ReadByte()
                if ($value -lt 0) { exit 78 }
                if ($value -eq 10) {
                    if ($lineLength -eq 1) { break }
                    $lineLength = 0
                } else { $lineLength++ }
            }
            if ($i -ge 8192) { exit 78 }
            $outputStream = [Console]::OpenStandardOutput()
            $marker = [Text.Encoding]::ASCII.GetBytes("RD-CODEX-STDIO/1`r`n")
            $outputStream.Write($marker,0,$marker.Length)
            $outputStream.Flush()
            $arguments = '-c thread_unload_delay_secs=1 app-server'
        }
    }
    # Inherit raw SSH handles to avoid transcoding WebSocket bytes.
    $ErrorActionPreference = 'Stop'
    $start = if ([IO.Path]::GetExtension($exe) -eq '.cmd') {
        [Diagnostics.ProcessStartInfo]::new($env:ComSpec, ('/d /s /c ""{0}" {1}"' -f $exe,$arguments))
    } else {
        [Diagnostics.ProcessStartInfo]::new($exe, $arguments)
    }
    $start.UseShellExecute = $false
    $proxy = [Diagnostics.Process]::Start($start)
    $proxy.WaitForExit()
    exit $proxy.ExitCode
}
$client = Get-Command -Name 'codex.exe','codex.cmd' -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
if ($client) {
    Connect-Codex $client.Source
}
$arch = if ($env:PROCESSOR_ARCHITECTURE -eq 'ARM64') { 'windows-aarch64' } else { 'windows-x86_64' }
foreach ($product in '.vscode','.vscode-insiders','.vscode-server') {
    $extensions = Join-Path $env:USERPROFILE "$product\extensions"
    if (-not [IO.Directory]::Exists($extensions)) { continue }
    foreach ($extension in (Get-ChildItem -LiteralPath $extensions -Filter 'openai.chatgpt-*' -Directory | Sort-Object LastWriteTime -Descending)) {
        $binary = Join-Path $extension.FullName "bin\$arch\codex.exe"
        if ([IO.File]::Exists($binary)) {
            Connect-Codex $binary
        }
    }
}
try { $desktop = Get-AppxPackage -Name OpenAI.Codex -ErrorAction Stop } catch { $desktop = $null }
if ($desktop.InstallLocation) {
    $binary = Join-Path $desktop.InstallLocation 'app\resources\codex.exe'
    if ([IO.File]::Exists($binary)) { Connect-Codex $binary }
}
[Console]::Error.WriteLine('RemoteDesk: Codex was not found in this SSH account.')
exit 127
