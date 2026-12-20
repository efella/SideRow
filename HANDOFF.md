# Watch Together 4.8.0-mac.1 · Milestone 5A

Apple Silicon preview. Windows stays at 4.7.1. Read ARCHITECTURE.md through Milestone 4 for the room and replacement invariants.

## Rebuild
- Use Apple Silicon macOS, Xcode command line tools, .NET 10 ARM64, Node 24 ARM64 and Rust with aarch64-apple-darwin.
- Run `./packaging/Build-Mac.sh --version 4.8.0-mac.1`. Add `--skip-subbs-build` to reuse bin/subbs-core.
- Outputs under artifacts/ include Watch Together.app and WatchTogether-4.8.0-mac.1-macos-arm64.{dmg,zip} with SHA-256 files.
- Bundle includes self-contained .NET, Subbs, VLC 3.0.24, Node 24 and the native Darwin ARM64 Iroh binding.
- Default signing is ad hoc. MAC_SIGN_IDENTITY and MAC_NOTARY_PROFILE are future release hooks. Public distribution still needs Developer ID and notarization.

## Core
- Platform/ToolPlatform.cs selects app data, binary names and architecture checks. macOS stores state under ~/Library/Application Support/WatchTogether.
- Startup only probes. Search order is override, active managed GUID, bundled bin, Homebrew, /usr/local/bin, MacPorts, ~/.local/bin, PATH.
- User-initiated setup pins both Martin Riedl archives to one release, checks SHA-256, stages privately and validates ARM64, versions and capabilities before activation.
- GPL and LGPL tools work on Mac. Burn-in needs libx264 and subtitles. Windows retains the GitHub LGPL installer.
- PlatformFiles dispatches native operations. MacFileOperations uses Darwin identities, exclusive leases, same-volume backup and rename. MacTrash uses Foundation.
- Keep replacement opt-in. Drain uploads, bound pause ACKs to 1.5 s total, release VLC media before swap and rollback, validate new media before cleanup.
- Preserve recovery journals, upload leases, duplicate suppression and received-file ownership checks.

## Verified locally
- App launch, ad hoc signatures, ZIP extraction, DMG mount, Applications link and checksums passed. Keep native setenv before LibVLC initialization so plugins load.
- Rust passed 21 tests. Node peer, transfer, season and 14 storage/range tests passed.
- `dotnet run --project tests/mux/MuxChecks.csproj -- --live --trash` passed with managed FFmpeg 9.1, cancellation, Save As, replacement, crash recovery and Trash.
- Packaged Track & Mux Editor discovered the managed pair, probed H.264, AAC and a Turkish SRT, then saved a copy and replaced the generated MKV.
- Native file checks passed for reservations, symlink rejection, received deletion and rollback. Avalonia editor probe and preview passed with generated video.
- Windows x64 Release cross-build passed. Recheck playback, packaging and room interoperability on Windows hardware.

## Milestone 5B
- Native chrome, NativeMenu, Cmd shortcuts, Cocoa LibVLC overlay, fullscreen and focus.
- Add Apple Silicon CI and run clean-machine playback and Windows ↔ Mac room and transfer tests.
