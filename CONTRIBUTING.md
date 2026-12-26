# Contributing to SideRow

SideRow is a .NET 10 desktop app using Avalonia and LibVLC. The Node.js sidecar in `native/peer` runs Iroh for networking and file transfers. The Track & Mux Editor uses the Rust `subbs-core` helper and optional FFmpeg/ffprobe binaries. See [ARCHITECTURE.md](ARCHITECTURE.md) and [CODE_OF_CONDUCT.md](CODE_OF_CONDUCT.md).

## Prerequisites

- Git
- .NET 10 SDK
- Node.js 24
- Stable Rust toolchain
- FFmpeg (with `libx264`) and `ffprobe` on `PATH` for playback fixtures and muxing checks

Platform-specific tools:

- **Windows x64:** PowerShell, MSVC x64 build tools, the x64 CRT redistributable files, and Rust's MSVC target. Add Inno Setup 6 to build the installer.
- **macOS arm64:** Xcode Command Line Tools, arm64 .NET 10 SDK, arm64 Node.js 24, and `rustup target add aarch64-apple-darwin`.
- **Linux x64:** VLC and its development files (for example `sudo apt install vlc libvlc-dev`) and `rustup target add x86_64-unknown-linux-gnu`. Add `appimagetool` on `PATH`, or set `APPIMAGETOOL`, to build the AppImage.

## Local build

Clone the repository, create a short topic branch (for example `fix/subtitle-timing` or `feat/queue-search`), and install peer dependencies without lifecycle scripts:

```sh
git clone https://github.com/efella/SideRow.git
cd SideRow
git switch -c fix/subtitle-timing
npm ci --prefix native/peer --ignore-scripts
```

### Windows x64

```powershell
dotnet restore SideRow.slnx -r win-x64 -p:SelfContained=true --locked-mode
dotnet build src/SideRow.Desktop -c Release -r win-x64 -p:SelfContained=true --no-restore
```

### macOS arm64

```sh
dotnet restore SideRow.slnx -r osx-arm64 -p:SelfContained=true --locked-mode
dotnet build src/SideRow.Desktop -c Release -r osx-arm64 -p:SelfContained=true --no-restore
```

### Linux x64

```sh
dotnet restore SideRow.slnx -r linux-x64 -p:SelfContained=true --locked-mode
dotnet build src/SideRow.Desktop -c Release -r linux-x64 -p:SelfContained=true --no-restore
```

The runtime identifier selects `packages.win-x64.lock.json`, `packages.osx-arm64.lock.json`, or `packages.linux-x64.lock.json` in `src/SideRow.Desktop`. Keep `--locked-mode` enabled. Only update lock files for intentional dependency changes, and verify all three runtime identifiers. For full packaged bundles including the peer sidecar and `subbs-core`, see [Building from source](https://github.com/efella/SideRow/wiki/Building-from-Source#package) in the wiki.

## Testing

Run the Rust and Node checks on any platform:

```sh
cargo test --locked --manifest-path subbs-core/Cargo.toml
node --test tests/storage.test.cjs tests/ranges.test.cjs tests/relay.test.cjs tests/network.test.cjs tests/playlist-reactions.test.cjs tests/url-sync.test.cjs tests/rotate-code.test.cjs
node --test native/peer/tests/short-code.test.cjs
node tests/peer.cjs
node tests/transfer.cjs
```

Publish desktop smoke builds to a temporary directory outside the repository so build artifacts do not remain in the working tree:

```powershell
# Windows x64
$out = Join-Path $env:TEMP "siderow-smoke"
dotnet publish src/SideRow.Desktop -c Release -r win-x64 --self-contained true --no-restore -p:SmokeTest=true -o $out
Start-Process (Join-Path $out "SideRow.Desktop.exe") -Wait
Remove-Item $out -Recurse -Force
```

```sh
# macOS arm64
out="$(mktemp -d)"
dotnet publish src/SideRow.Desktop -c Release -r osx-arm64 --self-contained true --no-restore -p:SmokeTest=true -o "$out"
rm -rf "$out"
```

See [tests/README.md](tests/README.md) for fixture generation, room tests, group tests, and Early Start tests. When changing room or transfer logic, test both host and guest roles in a packaged build.

## Pull requests

- Write focused commits with imperative subjects (for example `fix: preserve subtitle timing after seeking`).
- Target `main` and link the related issue.
- List the platforms tested and any skipped checks.
- Aim for zero Release warnings and errors.
- Check `git diff` before opening the PR to remove accidental lock-file diffs, build outputs, personal paths, or live room codes and `SR1-` invites.
- Explain any changes to `packaging/` or `.github/workflows/`.
