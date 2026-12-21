# Contributing to Watch Together

The .NET 10 desktop app uses Avalonia and LibVLC. The Node.js sidecar in `native/peer` loads Iroh, the embedded Rust networking layer. The Track & Mux Editor uses Rust's `subbs-core` helper and FFmpeg/ffprobe. See the [architecture](ARCHITECTURE.md) and [code of conduct](CODE_OF_CONDUCT.md).

## Set up a local build

Install Git, the .NET 10 SDK, Node.js 24 and stable Rust. For playback fixtures and mux checks, put FFmpeg with libx264 and ffprobe on PATH.

- **Windows x64** — Use PowerShell, MSVC x64 build tools, the x64 CRT redistributable files and Rust's MSVC toolchain. Installer builds also need Inno Setup 6.
- **Apple Silicon** — Install Xcode Command Line Tools, arm64 .NET and Node.js, then run `rustup target add aarch64-apple-darwin`.

```sh
git clone https://github.com/efella/WatchTogether.git
cd WatchTogether
git switch -c fix/subtitle-timing
npm ci --prefix native/peer --ignore-scripts
```

Use a short branch name such as `fix/subtitle-timing` or `feat/queue-search`. Run the following commands from the repository root for your platform.

### Windows x64

```powershell
dotnet restore WatchTogether.slnx -r win-x64 -p:SelfContained=true --locked-mode
dotnet build src/WatchTogether.Desktop -c Release -r win-x64 -p:SelfContained=true --no-restore
```

### macOS arm64

```sh
dotnet restore WatchTogether.slnx -r osx-arm64 -p:SelfContained=true --locked-mode
dotnet build src/WatchTogether.Desktop -c Release -r osx-arm64 -p:SelfContained=true --no-restore
```

The runtime identifier selects `packages.win-x64.lock.json` or `packages.osx-arm64.lock.json` in `src/WatchTogether.Desktop`. If restore fails, check the SDK and runtime first. Keep locked mode enabled. Only change lock files for intentional dependency updates, and verify both targets. For a runnable bundle with the peer, Subbs and LibVLC, follow the [packaging instructions](README.md#building-from-source).

## Test on either platform

```sh
cargo test --locked --manifest-path subbs-core/Cargo.toml
node --test tests/storage.test.cjs tests/ranges.test.cjs tests/relay.test.cjs
node tests/peer.cjs
```

For transfers, also run `node tests/transfer.cjs`. For desktop changes, follow the [Windows smoke tests](tests/README.md) or the [release workflow](.github/workflows/release.yml) for macOS fixture generation and VLC staging. Check the affected controls in a packaged build. For room changes, try both host and guest.

## Open a pull request

Use focused commits with an imperative subject such as `fix: preserve subtitle timing after seeking`. Push your branch to your fork or a writable remote and target `main`. Link the issue, describe what changed, and list platforms tested and skipped checks. Aim for zero Release warnings and errors. Review the diff for unrelated lock files, packaging changes, personal paths and live invites. Explain any necessary changes to packaging scripts.
