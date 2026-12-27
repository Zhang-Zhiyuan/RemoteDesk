$ErrorActionPreference = 'Stop'

function Find-Codex {
    Get-Command 'codex.exe','codex.cmd' -CommandType Application -ErrorAction SilentlyContinue |
        ForEach-Object { $_.Source }
    $arch = if ($env:PROCESSOR_ARCHITECTURE -eq 'ARM64') { 'windows-aarch64' } else { 'windows-x86_64' }
    foreach ($product in '.vscode','.vscode-insiders','.vscode-server') {
        $dir = Join-Path $env:USERPROFILE "$product\extensions"
        foreach ($ext in (Get-ChildItem -LiteralPath $dir -Filter 'openai.chatgpt-*' -Directory -ErrorAction SilentlyContinue | Sort-Object LastWriteTime -Descending)) {
            $path = Join-Path $ext.FullName "bin\$arch\codex.exe"
            if ([IO.File]::Exists($path)) { $path; break }
        }
    }
    try {
        $app = Get-AppxPackage -Name OpenAI.Codex
        $path = Join-Path $app.InstallLocation 'app\resources\codex.exe'
        if ([IO.File]::Exists($path)) { $path }
    } catch {}
}

function New-StartInfo($exe, $line) {
    if ($exe -like '*.cmd') {
        $psi = [Diagnostics.ProcessStartInfo]::new((Join-Path ([Environment]::SystemDirectory) 'cmd.exe'),
            ('/d /v:off /s /c ""%RD_CODEX_CMD%" {0}"' -f $line))
        $psi.EnvironmentVariables['RD_CODEX_CMD'] = $exe
    } else {
        $psi = [Diagnostics.ProcessStartInfo]::new($exe, $line)
    }
    $psi.UseShellExecute = $false
    return $psi
}

function Test-Cli($exe, $command) {
    # Probes must not read the viewer's WebSocket greeting or leak CLI output.
    $p = $null
    try {
        $psi = New-StartInfo $exe "app-server $command"
        $psi.RedirectStandardInput = $psi.RedirectStandardOutput = $psi.RedirectStandardError = $true
        $p = [Diagnostics.Process]::Start($psi)
        $p.StandardInput.Close()
        foreach ($s in $p.StandardOutput,$p.StandardError) {
            $null = $s.BaseStream.CopyToAsync([IO.Stream]::Null)
        }
        $p.WaitForExit()
        return $p.ExitCode -eq 0
    } catch { return $false }
    finally { if ($p) { $p.Dispose() } }
}

function Use-Cli($exe, $line) {
    # Inherit raw SSH handles. Only the proxy belongs to this connection.
    $proxy = [Diagnostics.Process]::Start((New-StartInfo $exe $line))
    $proxy.WaitForExit()
    exit $proxy.ExitCode
}

# The first CLI in PATH can be older than the VS Code extension. Check all
# installed clients for a running daemon before attempting any new start.
$tools = @()
Find-Codex | ForEach-Object {
    if ($_ -and $tools -notcontains $_) {
        $tools += $_
        if ((Test-Cli $_ 'daemon version') -and (Test-Cli $_ 'proxy --help')) {
            Use-Cli $_ 'app-server proxy'
        }
    }
}
if (!$tools.Count) {
    [Console]::Error.WriteLine('RemoteDesk: Codex was not found in this SSH account.')
    exit 127
}
foreach ($exe in $tools) {
    if ((Test-Cli $exe 'proxy --help') -and (Test-Cli $exe 'daemon start') -and
        (Test-Cli $exe 'daemon version')) {
        Use-Cli $exe 'app-server proxy'
    }
}

# A legacy CLI or a restricted Windows session may not support a daemon.
# Mark private stdio explicitly so clients do not promise disconnect safety.
$stdin = [Console]::OpenStandardInput()
$length = 0
for ($i = 0; $i -lt 8192; $i++) {
    $value = $stdin.ReadByte()
    if ($value -lt 0) { exit 78 }
    if ($value -eq 10) {
        if ($length -eq 1) { break }
        $length = 0
    } else { $length++ }
}
if ($i -ge 8192) { exit 78 }
$out = [Console]::OpenStandardOutput()
$marker = [Text.Encoding]::ASCII.GetBytes("RD-CODEX-STDIO/1`r`n")
$out.Write($marker,0,$marker.Length)
$out.Flush()
Use-Cli $tools[0] '-c thread_unload_delay_secs=1 app-server'
