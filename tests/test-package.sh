#!/usr/bin/env bash
# Checks that a finished package runs without the tools it was built with.
#   macOS: tests/test-package.sh artifacts/SideRow.app
#   Linux: tests/test-package.sh artifacts/SideRow-VERSION-linux-x64.AppImage
# On Linux, VLC has to be installed, as the README says. Run it in a clean container.
set -euo pipefail

die() { echo "$*" >&2; exit 1; }

[[ $# -eq 1 && -e $1 ]] || die "Usage: $0 PACKAGE"
package="$(cd "$(dirname "$1")" && pwd)/$(basename "$1")"
tmp="$(mktemp -d)"
pid=""
finish() {
  if [[ -n $pid ]]; then kill "$pid" 2>/dev/null || true; fi
  sleep 1
  rm -rf "$tmp"
}
trap finish EXIT
mkdir "$tmp/home"

if [[ $(uname) == Darwin ]]; then
  root="$package/Contents"
  app="$root/MacOS/SideRow.Desktop"
  room="$root/MacOS/libsiderow_peer.dylib"
  start=(env -i "HOME=$tmp/home" "TMPDIR=$tmp/" PATH=/usr/bin:/bin CI=true)
else
  (cd "$tmp" && "$package" --appimage-extract >/dev/null)
  root="$tmp/squashfs-root"
  app="$root/usr/bin/SideRow.Desktop"
  room="$root/usr/bin/libsiderow_peer.so"
  start=(env -i "HOME=$tmp/home" "DISPLAY=${DISPLAY:?Run this under xvfb-run}" "XAUTHORITY=${XAUTHORITY:-}" PATH=/usr/bin:/bin CI=true)
fi

# Rooms run inside SideRow. Version 1.0 started a bundled Node.js for them.
[[ -z $(find "$root" -name node -o -name '*.cjs' -o -name '*.node') ]] || die "Node.js files found in the package"

# Every library a file asks for has to be in the package or come with the system.
missing=0
while IFS= read -r -d '' file; do
  if [[ $(uname) == Darwin ]]; then
    [[ $(file -b "$file") == Mach-O* ]] || continue
    # A library lists its own name too.
    own="$(otool -D "$file" | tail -1)"
    lost="$(otool -L "$file" | awk '/^\t/ { print $1 }' | grep -vE '^(/usr/lib/|/System/|@)' | grep -vxF "$own" || true)"
  else
    [[ $(head -c 4 "$file" | tr -d '\0') == $'\177ELF' ]] || continue
    # .NET loads this one only while a tracing tool is attached.
    [[ $file != */libcoreclrtraceptprovider.so ]] || continue
    # A weak version is optional: the file checks for it and works without.
    lost="$(ldd "$file" 2>&1 | grep 'not found' | grep -v 'weak version' || true)"
  fi
  if [[ -n $lost ]]; then
    echo "${file#"$root"/} needs: $lost" >&2
    missing=1
  fi
done < <(find "$root" -type f \( -perm -u+x -o -name '*.so*' -o -name '*.dylib' \) -print0)
[[ $missing == 0 ]] || die "Libraries are missing"

# Starts, stays open, and uses its own room library.
"${start[@]}" "$app" >"$tmp/log" 2>&1 &
pid=$!
sleep 15
kill -0 "$pid" 2>/dev/null || { cat "$tmp/log" >&2; die "SideRow closed by itself"; }
[[ -z $(pgrep -P "$pid" || true) ]] || die "SideRow started another process: $(pgrep -lP "$pid")"
if [[ $(uname) == Darwin ]]; then
  loaded="$(lsof -p "$pid" -Fn | sed -n 's/^n//p')"
  [[ $loaded != *"/opt/homebrew/"* && $loaded != *"/usr/local/"* ]] || die "Uses a library from Homebrew"
else
  loaded="$(awk '{ print $6 }' "/proc/$pid/maps")"
fi
[[ $loaded == *libvlc* ]] || die "VLC is not loaded"
[[ -s $room ]] || die "The room library is missing"
echo "PASS $(basename "$package"): starts with an empty profile, all libraries found, one process"
