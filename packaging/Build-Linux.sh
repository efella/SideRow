#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/.."
export PATH="$HOME/.cargo/bin:$PATH"
die() { echo "$*" >&2; exit 1; }

version=1.1.0
skip_subbs=false
skip_restore=false
skip_peer=false
while (( $# )); do
  case "$1" in
    --version) version=${2:?Missing version}; shift 2 ;;
    --skip-subbs-build) skip_subbs=true; shift ;;
    --skip-peer-build) skip_peer=true; shift ;;
    --skip-restore) skip_restore=true; shift ;;
    *) die "Usage: $0 [--version X.Y.Z] [--skip-subbs-build] [--skip-peer-build] [--skip-restore]" ;;
  esac
done
[[ $version =~ ^[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z.-]+)?$ ]] || die "Invalid version: $version"
[[ $(uname -s) == Linux && $(uname -m) == x86_64 ]] || die "Requires Linux x86_64"

out="${LINUX_OUTPUT_DIR:-$PWD/artifacts}"
mkdir -p "$out"
out="$(cd "$out" && pwd)"
tmp="$(mktemp -d "$out/.linux.XXXXXXXX")"
cleanup() { rm -rf "$tmp"; }
trap cleanup EXIT

if ! $skip_subbs; then
  target=x86_64-unknown-linux-gnu
  cargo build --release --locked --target "$target" --manifest-path subbs-core/Cargo.toml --target-dir subbs-core/target
  mkdir -p bin
  install -m 0755 "subbs-core/target/$target/release/subbs-core" bin/subbs-core
fi
[[ -x bin/subbs-core ]] || die "Missing executable bin/subbs-core"
if ! $skip_peer; then ./packaging/build-peer-core.sh; fi
[[ -s bin/libsiderow_peer.so ]] || die "Missing bin/libsiderow_peer.so"

if ! $skip_restore; then
  dotnet restore SideRow.slnx -r linux-x64 -p:SelfContained=true --locked-mode
fi

appdir="$tmp/SideRow.AppDir"
usr="$appdir/usr"
bindir="$usr/bin"
docdir="$usr/share/doc/siderow"
mkdir -p "$bindir/bin" "$docdir/licenses" "$usr/share/applications" "$usr/share/icons/hicolor/1024x1024/apps"

dotnet publish src/SideRow.Desktop -r linux-x64 -c Release --self-contained true --no-restore \
  -p:Version="$version" -o "$bindir"
install -m 0755 bin/subbs-core "$bindir/bin/subbs-core"
rm -f "$bindir/bin/subbs-core.exe"
# Loading it here catches a missing system library before the AppImage is built.
python3 -c 'import ctypes, sys; assert ctypes.CDLL(sys.argv[1]).siderow_peer_abi_version() == 1' "$bindir/libsiderow_peer.so"

cp -R LICENSE THIRD_PARTY_LICENSES.md packaging/licenses "$docdir/"
cp subbs-core/LICENSE "$docdir/licenses/Subbs-LICENSE.txt"
cp subbs-core/UPSTREAM.md "$docdir/licenses/Subbs-UPSTREAM.md"
for notice in LICENSE THIRD_PARTY_LICENSES.md; do
  [[ -s "$docdir/$notice" ]] || die "Missing or empty $notice"
done

cat > "$appdir/SideRow.desktop" <<DESKTOP
[Desktop Entry]
Type=Application
Name=SideRow
GenericName=Video Player
Comment=Watch local videos and streams in sync with direct peer-to-peer rooms
Exec=SideRow.Desktop %U
Icon=siderow
Categories=AudioVideo;Video;Player;
MimeType=video/x-matroska;video/mp4;video/webm;video/quicktime;video/x-msvideo;video/mp2t;x-scheme-handler/siderow;
Terminal=false
StartupWMClass=SideRow.Desktop
DESKTOP
cp "$appdir/SideRow.desktop" "$usr/share/applications/SideRow.desktop"
cp src/SideRow.Desktop/Assets/app-icon-1024.png "$appdir/siderow.png"
cp src/SideRow.Desktop/Assets/app-icon-1024.png "$usr/share/icons/hicolor/1024x1024/apps/siderow.png"

cat > "$appdir/AppRun" <<'APPRUN'
#!/bin/sh
HERE="$(dirname "$(readlink -f "$0")")"
export PATH="$HERE/usr/bin:$PATH"
exec "$HERE/usr/bin/SideRow.Desktop" "$@"
APPRUN
chmod 0755 "$appdir/AppRun"

tool="${APPIMAGETOOL:-}"
if [[ -z $tool ]]; then
  tool="$(command -v appimagetool || true)"
fi
[[ -n $tool && -x $tool ]] || die "appimagetool not found. Install it or set APPIMAGETOOL."

name="SideRow-$version-linux-x64.AppImage"
if [[ -n ${APPIMAGE_EXTRACT_AND_RUN:-} || ! -e /dev/fuse ]]; then
  ARCH=x86_64 APPIMAGE_EXTRACT_AND_RUN=1 "$tool" "$appdir" "$tmp/$name"
else
  ARCH=x86_64 "$tool" "$appdir" "$tmp/$name"
fi
chmod 0755 "$tmp/$name"
(cd "$tmp" && sha256sum "$name" > "$name.sha256")
mv "$tmp/$name" "$tmp/$name.sha256" "$out/"
echo "Built $out/$name"
