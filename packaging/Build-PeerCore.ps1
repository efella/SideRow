[CmdletBinding()]
param([switch]$TestHooks)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$cargo = Get-Command cargo.exe -ErrorAction SilentlyContinue
if (!$cargo) { $cargo = Get-Command "$HOME/.cargo/bin/cargo.exe" }
# Test hooks can cut connections on command, so they get a folder of their own and never ship.
$options = if ($TestHooks) { @('--features', 'test-hooks', '--target-dir', 'target/hooks') } else { @('--target-dir', 'target') }
$output = if ($TestHooks) { 'target/hooks' } else { 'target' }
# Run from the crate folder: that is where Cargo looks for .cargo/config.toml.
Push-Location (Join-Path $root 'native/peer-core')
try {
    & $cargo.Source build --lib --release --locked --target x86_64-pc-windows-msvc @options
    if ($LASTEXITCODE) { throw 'Peer library build failed.' }
    $destination = if ($TestHooks) { '../../bin/test-hooks' } else { '../../bin' }
    New-Item -ItemType Directory -Force $destination | Out-Null
    Copy-Item "$output/x86_64-pc-windows-msvc/release/siderow_peer.dll" $destination
} finally { Pop-Location }
