# Checks that shellbridge.exe never loads a DLL from its own folder (DLL planting: people run it
# from Downloads, usually elevated). Runs the exe un-elevated with a session started, twice:
# first in a clean folder to see which System32 DLLs it loads, then with copies of those, and of
# every system DLL the exe names, planted next to it. Fails if any module then loads from its folder.
#
#   ./check-dll-loading.ps1 [-Exe publish\shellbridge.exe] [-Relay wss://relay.example.com/agent]
#
# A wss:// relay also exercises TLS (the agent key does not matter: the upgrade is refused after the handshake).
param(
    [string]$Exe = (Join-Path $PSScriptRoot 'publish\shellbridge.exe'),
    [string]$Relay = 'ws://127.0.0.1:9/agent'
)
$ErrorActionPreference = 'Stop'
$root = Join-Path ([IO.Path]::GetTempPath()) 'shellbridge-dll-check'
Remove-Item $root -Recurse -Force -ErrorAction SilentlyContinue
$clean = New-Item -ItemType Directory -Force (Join-Path $root 'clean')
$planted = New-Item -ItemType Directory -Force (Join-Path $root 'planted')
Copy-Item $Exe $clean
Copy-Item $Exe $planted

function Get-AgentModules([string]$dir) {
    $env:__COMPAT_LAYER = 'RunAsInvoker'
    try {
        # --tray: the notification area icon too (shell32), as an always-on agent has it.
        $p = Start-Process (Join-Path $dir 'shellbridge.exe') -ArgumentList '--relay', $Relay, '--key', 'x', '--start', '--tray' -PassThru
    } finally {
        Remove-Item Env:__COMPAT_LAYER
    }
    # Collect repeatedly: a planted DLL can crash the process.
    $mods = @{}
    $deadline = (Get-Date).AddSeconds(8)
    while ((Get-Date) -lt $deadline -and -not $p.HasExited) {
        try { (Get-Process -Id $p.Id -ErrorAction Stop).Modules | ForEach-Object { $mods[$_.FileName] = 1 } } catch { }
        Start-Sleep -Milliseconds 250
    }
    if ($p.HasExited) { Write-Host "  the agent exited early (code $($p.ExitCode))" } else { Stop-Process -Id $p.Id -Force }
    $mods.Keys
}

$sys = [Environment]::SystemDirectory.ToLower()
$loaded = Get-AgentModules $clean | Where-Object { $_.ToLower().StartsWith("$sys\") -and $_.ToLower().EndsWith('.dll') }
foreach ($f in $loaded) { Copy-Item $f $planted -Force }
$bytes = [IO.File]::ReadAllBytes($Exe)
$text = [Text.Encoding]::ASCII.GetString($bytes) + [Text.Encoding]::Unicode.GetString($bytes)
foreach ($n in [regex]::Matches($text, '[A-Za-z0-9_\-]{2,40}\.dll', 'IgnoreCase') | ForEach-Object { $_.Value.ToLower() } | Sort-Object -Unique) {
    $src = Join-Path $sys $n
    if (Test-Path $src) { Copy-Item $src $planted -Force }
}
"System32 DLLs loaded: $($loaded.Count); planted next to the exe: $((Get-ChildItem $planted -Filter *.dll).Count)"

$prefix = $planted.FullName.ToLower() + '\'
$bad = Get-AgentModules $planted | Where-Object { $_.ToLower().StartsWith($prefix) -and $_.ToLower().EndsWith('.dll') }
Remove-Item $root -Recurse -Force -ErrorAction SilentlyContinue
if ($bad) {
    'Loaded from the exe''s folder:'
    $bad | ForEach-Object { '  ' + (Split-Path $_ -Leaf) }
    exit 1
}
'OK: nothing loaded from the exe''s folder'
