#!/bin/bash
set -euo pipefail

# Run from the crate folder: that is where Cargo looks for .cargo/config.toml.
cd "$(dirname "$0")/../native/peer-core"
case "$(uname -s)-$(uname -m)" in
  Darwin-arm64) target=aarch64-apple-darwin; library=libsiderow_peer.dylib ;;
  Linux-x86_64) target=x86_64-unknown-linux-gnu; library=libsiderow_peer.so ;;
  *) echo "Unsupported platform: $(uname -s) $(uname -m)" >&2; exit 1 ;;
esac
# Test hooks can cut connections on command, so they get a folder of their own and never ship.
if [[ ${1:-} == --test-hooks ]]; then
  output=target/hooks
  destination=../../bin/test-hooks
  cargo build --lib --release --locked --target "$target" --target-dir "$output" --features test-hooks
else
  output=target
  destination=../../bin
  cargo build --lib --release --locked --target "$target" --target-dir "$output"
fi
mkdir -p "$destination"
install -m 0755 "$output/$target/release/$library" "$destination/$library"
