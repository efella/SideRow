#!/bin/bash
# Builds the app that run.py controls on a Mac and puts it in ~/siderow-xm/SideRow.app.
# It starts from the packaged app of packaging/Build-Mac.sh, so that one has to exist first.
set -euo pipefail

cd "$(dirname "$0")/../.."
[[ -d artifacts/SideRow.app ]] || { echo "Run packaging/Build-Mac.sh first" >&2; exit 1; }
packaging/build-peer-core.sh --test-hooks
tmp="$(mktemp -d)"
trap 'rm -rf "$tmp"' EXIT
ditto artifacts/SideRow.app "$tmp/SideRow.app"
dotnet publish src/SideRow.Desktop -r osx-arm64 -c Release --self-contained true \
  -p:RemoteTest=true -p:PeerTestHooks=true -p:NuGetLockFilePath="$tmp/packages.lock.json" \
  -o "$tmp/SideRow.app/Contents/MacOS"
codesign --force --deep --sign - --timestamp=none "$tmp/SideRow.app"
mkdir -p ~/siderow-xm
rm -rf ~/siderow-xm/SideRow.app
mv "$tmp/SideRow.app" ~/siderow-xm/SideRow.app
echo "Built ~/siderow-xm/SideRow.app"
