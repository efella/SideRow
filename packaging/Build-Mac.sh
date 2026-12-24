#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/.."
export PATH="$HOME/.cargo/bin:$PATH"
die() { echo "$*" >&2; exit 1; }

version=1.0.0
skip=false
while (( $# )); do
  case "$1" in
    --version) version=${2:?Missing version}; shift 2 ;;
    --skip-subbs-build) skip=true; shift ;;
    *) die "Usage: $0 [--version X.Y.Z[-mac.N]] [--skip-subbs-build]" ;;
  esac
done
[[ $version =~ ^([0-9]+\.[0-9]+\.[0-9]+)(-mac\.([1-9][0-9]*))?$ ]] || die "Invalid version: $version"
short=${BASH_REMATCH[1]}
# Apple uses a numeric marketing version and permits a development suffix on builds.
build="$short${BASH_REMATCH[3]:+d${BASH_REMATCH[3]}}"
[[ $(uname -m) == arm64 && $(uname) == Darwin ]] || die "Requires Apple Silicon macOS"
[[ $(node -p 'process.arch + "-" + process.versions.node.split(".")[0]') == arm64-24 ]] || die "Requires ARM64 Node 24"
identity=${MAC_SIGN_IDENTITY:--}
profile=${MAC_NOTARY_PROFILE:-}
[[ -z $profile || $identity != - ]] || die "Notarization requires MAC_SIGN_IDENTITY"

mkdir -p artifacts
out="${MAC_OUTPUT_DIR:-$PWD/artifacts}"
mkdir -p "$out"
out="$(cd "$out" && pwd)"
tmp="$(mktemp -d "$out/.mac.XXXXXXXX")"
cleanup() {
  if [[ -e "$tmp/mount/VLC.app" ]]; then
    hdiutil detach "$tmp/mount" >/dev/null || return
  fi
  rm -rf "$tmp"
}
trap cleanup EXIT

if ! $skip; then ./packaging/build-subbs-core.sh; fi
[[ -x bin/subbs-core ]] || die "Missing executable bin/subbs-core"
app="$tmp/SideRow.app"
bin="$app/Contents/MacOS"
res="$app/Contents/Resources"
dotnet publish src/SideRow.Desktop -r osx-arm64 -c Release --self-contained true \
  -p:Version="$version" -p:NuGetLockFilePath="$tmp/packages.lock.json" -o "$bin"
mkdir -p "$bin/bin" "$bin/vlc" "$res"
install -m 755 bin/subbs-core "$bin/bin/subbs-core"
rm -f "$bin/bin/subbs-core.exe"
npm ci --prefix native/peer --ignore-scripts
node packaging/stage-peer.cjs "$bin"
if [[ $(lipo -archs "$bin/peer/node") != arm64 ]]; then
  lipo "$bin/peer/node" -thin arm64 -output "$tmp/node"
  install -m 755 "$tmp/node" "$bin/peer/node"
fi

dmg=vlc-3.0.24-arm64.dmg
sha=64a89d93cdd30b0e97131743e246373db82d6826ea882d265d46d74b136da2b7
if [[ ! -f "$out/$dmg" ]]; then
  curl -fsSL --retry 3 "https://download.videolan.org/pub/videolan/vlc/3.0.24/macosx/$dmg" -o "$tmp/$dmg"
  echo "$sha  $tmp/$dmg" | shasum -a 256 -c -
  mv "$tmp/$dmg" "$out/$dmg"
fi
echo "$sha  $out/$dmg" | shasum -a 256 -c -
hdiutil attach -readonly -nobrowse -mountpoint "$tmp/mount" "$out/$dmg"
vlc="$tmp/mount/VLC.app/Contents"
for dir in lib plugins; do ditto "$vlc/MacOS/$dir" "$bin/vlc/$dir"; done
ditto "$vlc/Resources" "$res"
hdiutil detach "$tmp/mount"
cp -R LICENSE THIRD_PARTY_LICENSES.md packaging/licenses "$res/"
cp subbs-core/LICENSE "$res/licenses/Subbs-LICENSE.txt"
cp subbs-core/UPSTREAM.md "$res/licenses/Subbs-UPSTREAM.md"
for notice in LICENSE THIRD_PARTY_LICENSES.md; do
  [[ -s "$res/$notice" ]] || die "Missing or empty $notice"
done
icons="$tmp/SideRow.iconset"
mkdir "$icons"
for size in 16 32 128 256 512; do
  for scale in 1 2; do
    pixels=$((size * scale))
    suffix=""
    if (( scale == 2 )); then suffix=@2x; fi
    sips -z "$pixels" "$pixels" src/SideRow.Desktop/Assets/app-icon-1024.png \
      --out "$icons/icon_${size}x${size}${suffix}.png" >/dev/null
  done
done
iconutil -c icns "$icons" -o "$res/SideRow.icns"
iconutil -c iconset "$res/SideRow.icns" -o "$tmp/verified.iconset"
for icon in "$icons"/*.png; do
  decoded="$tmp/verified.iconset/${icon##*/}"
  [[ -s $decoded ]] || die "Missing ICNS representation: ${icon##*/}"
  [[ $(sips -g pixelWidth -g pixelHeight "$decoded" | tail -2) == "$(sips -g pixelWidth -g pixelHeight "$icon" | tail -2)" ]] \
    || die "Incorrect ICNS dimensions: ${icon##*/}"
done
cat > "$app/Contents/Info.plist" <<PLIST
<?xml version="1.0" encoding="UTF-8"?>
<plist version="1.0"><dict>
<key>CFBundleExecutable</key><string>SideRow.Desktop</string>
<key>CFBundleIdentifier</key><string>com.efella.siderow</string>
<key>CFBundleName</key><string>SideRow</string>
<key>CFBundleIconFile</key><string>SideRow.icns</string>
<key>CFBundleVersion</key><string>$build</string>
<key>CFBundleShortVersionString</key><string>$short</string>
<key>CFBundleGetInfoString</key><string>SideRow $version</string>
<key>CFBundlePackageType</key><string>APPL</string>
<key>NSHighResolutionCapable</key><true/>
</dict></plist>
PLIST
plutil -lint "$app/Contents/Info.plist"

# codesign rejects any directory with '.' in its name under Contents/MacOS as an
# unsigned nested bundle; stage-peer.cjs prunes these, so this must stay empty.
dotted="$(find "$bin/peer" -mindepth 1 -type d -name '*.*' -print)"
[[ -z $dotted ]] || die "Dot-named directories under $bin/peer would break codesign:
$dotted"

sign=(codesign --force --sign "$identity")
if [[ $identity == - ]]; then
  sign+=(--timestamp=none)
else
  sign+=(--timestamp --options runtime)
fi
for file in "$bin/SideRow.Desktop" "$bin/bin/subbs-core" "$bin/peer/node" \
    "$bin/peer/node_modules/@number0/iroh-darwin-arm64/iroh.darwin-arm64.node" \
    "$bin/vlc/lib/libvlc.dylib" "$bin/vlc/lib/libvlccore.dylib" "$bin/vlc/plugins/"*.dylib; do
  lipo "$file" -verify_arch arm64 || die "Missing ARM64: $file"
done
# Enumerate by magic, including extensionless binaries. Sign leaves before the app.
find "$app" -type f -print0 > "$tmp/files"
while IFS= read -r -d '' file; do
  case "$(file -b "$file")" in
    Mach-O*)
      lipo "$file" -verify_arch arm64 || die "Missing ARM64: $file"
      # Signing the app also signs its main executable.
      if [[ $file != "$bin/SideRow.Desktop" ]]; then
        # Older codesign can reject the embedded timestamp on a .NET runtime
        # library even when replacing it with an untimestamped signature.
        if ! "${sign[@]}" "$file"; then
          codesign --remove-signature "$file"
          "${sign[@]}" "$file"
        fi
      fi
      ;;
  esac
done < "$tmp/files"
"${sign[@]}" --deep "$app"
codesign --verify --deep --strict "$app"
"$bin/peer/node" -e 'require(process.argv[1])' "$bin/peer/node_modules/@number0/iroh"
notarize() {
  xcrun notarytool submit "$1" --keychain-profile "$profile" --wait
  xcrun stapler staple "$2"
}
if [[ -n $profile ]]; then
  ditto -c -k --keepParent "$app" "$tmp/submit.zip"
  notarize "$tmp/submit.zip" "$app"
fi
name="SideRow-$version-macos-arm64"
ditto -c -k --keepParent "$app" "$tmp/$name.zip"
mkdir "$tmp/image"
mv "$app" "$tmp/image/"
ln -s /Applications "$tmp/image/Applications"
# Use the same icon positions in headless CI as in local builds.
cp packaging/FinderLayout.dsstore "$tmp/image/.DS_Store"
hdiutil create -volname "SideRow $version" -srcfolder "$tmp/image" -format UDZO "$tmp/$name.dmg"
hdiutil verify "$tmp/$name.dmg"
if [[ $identity != - ]]; then codesign --force --sign "$identity" --timestamp "$tmp/$name.dmg"; fi
if [[ -n $profile ]]; then notarize "$tmp/$name.dmg" "$tmp/$name.dmg"; fi
for ext in zip dmg; do
  (cd "$tmp"; shasum -a 256 "$name.$ext" > "$name.$ext.sha256")
  mv "$tmp/$name.$ext" "$tmp/$name.$ext.sha256" "$out/"
done

# Replace the previous build as a unit so stale libraries cannot survive.
if [[ -e "$out/SideRow.app" ]]; then mv "$out/SideRow.app" "$tmp/previous.app"; fi
mv "$tmp/image/SideRow.app" "$out/SideRow.app"
echo "Built $out/$name.{zip,dmg}"
