# Builds the native libraries linked into shellbridge.exe (prototype: libdatachannel, for the direct live view) as
# static libraries with the static C runtime (triplet x64-windows-static), into agent/native/vcpkg_installed, with the
# vcpkg that comes with Visual Studio ("Desktop development with C++"). The versions are pinned by vcpkg.json's
# builtin-baseline. Run it once, and again after changing vcpkg.json; agent/build.ps1 needs its output.
$ErrorActionPreference = 'Stop'
$vswhere = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe"
$vs = & $vswhere -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
if (-not $vs) { throw "Visual Studio with the C++ tools was not found" }
$vcpkg = Join-Path $vs 'VC\vcpkg\vcpkg.exe'
if (-not (Test-Path $vcpkg)) { throw "Visual Studio's vcpkg was not found: install the vcpkg package manager component" }
Push-Location $PSScriptRoot
try {
    & $vcpkg install --triplet x64-windows-static
    if ($LASTEXITCODE) { throw 'vcpkg install failed' }
} finally {
    Pop-Location
}
