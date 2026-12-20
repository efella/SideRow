#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/.."
[[ "$(uname -m)" == arm64 && "$(uname)" == Darwin ]]
mkdir -p artifacts
tmp="$(mktemp -d)"
trap 'hdiutil detach "$tmp/mount" >/dev/null 2>&1 || true' EXIT
dmg=vlc-3.0.24-arm64.dmg
curl --fail --location --retry 3 "https://download.videolan.org/pub/videolan/vlc/3.0.24/macosx/$dmg" -o "$tmp/$dmg"
echo "64a89d93cdd30b0e97131743e246373db82d6826ea882d265d46d74b136da2b7  $tmp/$dmg" | shasum -a 256 -c -
hdiutil attach -readonly -nobrowse -mountpoint "$tmp/mount" "$tmp/$dmg"
app="$tmp/Watch Together.app"
bin="$app/Contents/MacOS"
dotnet publish src/WatchTogether.Desktop -r osx-arm64 -c Release --self-contained true -o "$bin"
npm ci --prefix native/peer --ignore-scripts
node packaging/stage-peer.cjs "$bin"
native="$tmp/mount/VLC.app/Contents/MacOS"
mkdir -p "$bin/vlc"
for dir in lib plugins; do ditto "$native/$dir" "$bin/vlc/$dir"; done
ditto "$tmp/mount/VLC.app/Contents/Resources" "$app/Contents/Resources"
cp -R THIRD_PARTY_NOTICES.md packaging/licenses "$app/Contents/Resources/"
for f in "$bin/WatchTogether.Desktop" "$bin/vlc/lib/libvlc.dylib" "$bin/vlc/lib/libvlccore.dylib" "$bin/vlc/plugins/"*.dylib; do
  lipo -verify_arch arm64 "$f"
done
cat > "$app/Contents/Info.plist" <<'PLIST'
<?xml version="1.0" encoding="UTF-8"?>
<plist version="1.0"><dict>
<key>CFBundleExecutable</key><string>WatchTogether.Desktop</string>
<key>CFBundleIdentifier</key><string>local.watchtogether.desktop</string>
<key>CFBundleName</key><string>Watch Together</string>
<key>CFBundleVersion</key><string>1</string>
<key>CFBundleShortVersionString</key><string>0.1.0</string>
<key>CFBundlePackageType</key><string>APPL</string>
<key>NSHighResolutionCapable</key><true/>
</dict></plist>
PLIST
codesign --force --deep --sign - "$app"
codesign --verify --deep "$app"
ditto -c -k --keepParent "$app" artifacts/WatchTogether-osx-arm64-preview.zip
shasum -a 256 artifacts/WatchTogether-osx-arm64-preview.zip
