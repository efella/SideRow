# Builds the app that run.py controls on Windows, in artifacts/RemoteTest.
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path "$PSScriptRoot/../..").Path
& "$root/packaging/Build-PeerCore.ps1" -TestHooks
dotnet restore "$root/SideRow.slnx" -r win-x64 -p:SelfContained=true --locked-mode
if ($LASTEXITCODE) { throw 'Restore failed' }
dotnet publish "$root/src/SideRow.Desktop" -c Release -r win-x64 --self-contained true --no-restore `
    -p:RemoteTest=true -p:PeerTestHooks=true -o "$root/artifacts/RemoteTest"
if ($LASTEXITCODE) { throw 'Build failed' }
