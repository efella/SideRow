#!/bin/bash
set -euo pipefail

cd "$(dirname "$0")/../subbs-core"
target=aarch64-apple-darwin
cargo build --release --locked --target "$target" --target-dir target
mkdir -p ../bin
install -m 0755 "target/$target/release/subbs-core" ../bin/subbs-core
