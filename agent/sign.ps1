# Update signing for shellbridge's automatic updates. An agent built with -UpdateKey (build.ps1) installs
# a new version only when the relay's /downloads.json carries a valid signature of that exact file by the
# matching private key. So whoever controls the relay still cannot make the PCs run code of their choosing.
#
#   ./sign.ps1 -KeyFile <path> -PublicKey    creates the key if there is none; prints the public key for build.ps1 -UpdateKey
#   ./sign.ps1 -KeyFile <path> -Exe <path>   writes <exe>.sig; put it next to the exe the relay serves (EXE_PATH)
#
# The key file holds an ECDSA P-256 private key (base64 PKCS#8), readable only by you. Keep it on the
# machine you build on, never on the relay's host. A lost key means a new key and an exe built with it,
# which every PC then has to download by hand once.
#Requires -Version 7
param(
    [Parameter(Mandatory)] [string]$KeyFile,
    [switch]$PublicKey,
    [string]$Exe = ''
)
$ErrorActionPreference = 'Stop'
if (-not $PublicKey -and -not $Exe) { throw 'Pass -PublicKey, -Exe <path>, or both' }

$ecdsa = [System.Security.Cryptography.ECDsa]::Create([System.Security.Cryptography.ECCurve+NamedCurves]::nistP256)
if (Test-Path $KeyFile) {
    $read = 0
    $ecdsa.ImportPkcs8PrivateKey([Convert]::FromBase64String((Get-Content $KeyFile -Raw).Trim()), [ref]$read)
} elseif ($PublicKey) {
    New-Item -ItemType Directory -Force (Split-Path $KeyFile) | Out-Null
    Set-Content -Path $KeyFile -Value ([Convert]::ToBase64String($ecdsa.ExportPkcs8PrivateKey())) -NoNewline
    if ($IsWindows) {
        icacls $KeyFile /inheritance:r /grant:r "$([Security.Principal.WindowsIdentity]::GetCurrent().Name):F" | Out-Null
    } else {
        chmod 600 $KeyFile
    }
    Write-Host "Created a new update signing key in $KeyFile"
} else {
    throw "There is no key at $KeyFile; create one with -PublicKey"
}

if ($PublicKey) { [Convert]::ToBase64String($ecdsa.ExportSubjectPublicKeyInfo()) }
if ($Exe) {
    $file = (Resolve-Path $Exe).Path
    $signature = $ecdsa.SignData([IO.File]::ReadAllBytes($file), [System.Security.Cryptography.HashAlgorithmName]::SHA256)
    Set-Content -Path "$file.sig" -Value ([Convert]::ToBase64String($signature)) -NoNewline
    Write-Host "Signed: $file.sig"
}
