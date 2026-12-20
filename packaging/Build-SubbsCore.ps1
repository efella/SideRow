[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$cargo = Get-Command cargo.exe -ErrorAction SilentlyContinue
if (!$cargo) { $cargo = Get-Command "$HOME/.cargo/bin/cargo.exe" }
Push-Location (Join-Path $root 'subbs-core')
try {
    & $cargo.Source build --release --locked --target x86_64-pc-windows-msvc --target-dir target
    if ($LASTEXITCODE) { throw 'Subbs core build failed.' }
    New-Item -ItemType Directory -Force ../bin | Out-Null
    Copy-Item target/x86_64-pc-windows-msvc/release/subbs-core.exe ../bin/
} finally { Pop-Location }
