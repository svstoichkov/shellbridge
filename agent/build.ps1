# Builds shellbridge.exe (native AOT, win-x64) with your relay's address and agent key
# built in, so the person at the PC only has to run it.
#
#   ./build.ps1 -Relay wss://relay.example.com/agent -AgentKey <key> [-UpdateKey <public key>]
#
# -UpdateKey (printed by ./sign.ps1 -PublicKey) turns on automatic updates: the exe then installs a
# newer version the relay offers, if that file is signed with the matching private key (sign.ps1 -Exe).
# Needs the .NET 10 SDK and Visual Studio's "Desktop development with C++" tools.
param(
    [Parameter(Mandatory)] [string]$Relay,
    [Parameter(Mandatory)] [string]$AgentKey,
    [string]$UpdateKey = '',
    [string]$Output = ''
)
$ErrorActionPreference = 'Stop'
if (-not $Output) { $Output = Join-Path $PSScriptRoot 'publish' }

if ($Relay -notmatch '^wss?://') { throw "Relay must be a ws:// or wss:// URL, e.g. wss://relay.example.com/agent" }
if ($AgentKey -match '[;,\s]') { throw "AgentKey must not contain spaces, commas or semicolons" }
if ($UpdateKey -and $UpdateKey -notmatch '^[A-Za-z0-9+/]+={0,2}$') { throw "UpdateKey must be the base64 public key that sign.ps1 -PublicKey prints" }

# The AOT link step looks for vswhere.exe on PATH.
$installer = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer"
if ((Test-Path $installer) -and -not (Get-Command vswhere.exe -ErrorAction SilentlyContinue)) {
    $env:PATH = "$installer;$env:PATH"
}

# The native libraries linked into the exe (libdatachannel, for the direct live view): built once.
if (-not (Test-Path "$PSScriptRoot\native\vcpkg_installed\x64-windows-static\lib\datachannel.lib")) {
    & "$PSScriptRoot\native\build.ps1"
}

dotnet publish "$PSScriptRoot\Shellbridge.Agent.csproj" -c Release -o $Output "-p:ShellbridgeRelay=$Relay" "-p:ShellbridgeAgentKey=$AgentKey" "-p:ShellbridgeUpdateKey=$UpdateKey"
if ($LASTEXITCODE) { throw 'dotnet publish failed' }
$exe = Join-Path $Output 'shellbridge.exe'
'{0:N1} MB  {1}' -f ((Get-Item $exe).Length / 1MB), $exe
