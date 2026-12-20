# Watch Together 4.8.0 · Milestone 5B

Windows x64 and Apple Silicon share 4.8.0. See ARCHITECTURE.md for room and replacement invariants.

## Build and release
- Use .NET 10, Node 24 and stable Rust. Apple Silicon also needs Xcode command line tools and aarch64-apple-darwin.
- Run `./packaging/Build-Mac.sh --version 4.8.0` or `./packaging/Build-Windows.ps1 -Version 4.8.0` on the corresponding OS.
- artifacts/ contains Watch Together.app, macOS DMG and ZIP, or the Windows portable ZIP, with SHA-256 files.
- Mac bundles include Subbs, VLC 3.0.24, Node and Darwin ARM64 Iroh. Keep native setenv before VLC initialization.
- Default Mac signing is ad hoc. Public distribution needs Developer ID and notarization via MAC_SIGN_IDENTITY and MAC_NOTARY_PROFILE.
- release.yml runs Rust, Node and live MuxChecks on both OSes. Version-matched tags produce a draft after both builds and checksum verification.

## Desktop
- MainWindow.Mac.cs exports the main menus and synchronizes native fullscreen and the owned VLC overlay. Keep application menu edits on the live menu.
- DesktopKeys uses Command on macOS and Control elsewhere. Windows retains its custom caption and in-window menu.
- Mac shortcuts include ⌘O, ⇧⌘O, ⌘K, ⌘, and ⌘-wheel. Use ⇧⌘M for Track & Mux Editor and ⇧⌘H for minimal interface.
- F and ⌃⌘F toggle fullscreen. Esc closes the drawer or inspector first. Shift-E opens Episodes during series playback.
- PlaybackSmoke needs generated sample and format fixtures plus staged VLC. Pass the app path after the movie to MuxUiChecks for bundle and icon checks.

## Preserve from 5A
- Keep native file identity, exclusive leases, Foundation Trash and same-volume backup and rollback. Replacement remains opt-in.
- Drain uploads, bound pause ACKs to 1.5 s, release VLC before swaps and rollback, and validate media before cleanup.
- Keep recovery journals, duplicate suppression and received-file ownership checks. Startup only probes FFmpeg. Installation remains user-initiated.

## Local verification
- Rust 21 tests, Node storage/ranges, peer, transfer, season and one host with three guests passed.
- Live MuxChecks with Trash, cancellation, replacement and recovery passed. Windows x64 Release cross-build had zero warnings and errors.
- Desktop playback, fullscreen, drawer, Space, editor preview, dialog layout and ten ICNS sizes tested on Apple Silicon.
- Still qualify Windows playback and packaging on Windows, cross-OS rooms and transfer, and the hosted Actions run.
- Packaged 4.8.0 verified with a generated series, Settings, Quit, editor, video click then Space, green button, F, ⌃⌘F and drawer Esc.
- The macOS bugfix pass keeps the transport, drawer and OSD in VideoView’s child window. CocoaOverlay uses FullScreenAuxiliary, NSWindowAbove and the actual NSView screen frame. Keep the post-animation realignment and native mouse fallback.
- The 16:25:23 crash report shows SIGSEGV in libvlc.5.dylib +0x8190 during event dispatch. The stack does not identify which event. The Mac metadata worker now awaits ParsedChanged and detaches off the callback thread before disposal.
- Library requests debounce and drain pending metadata. Release the retained playback media after Stop and clearing player.Media, including replacement and shutdown.
- Combined smoke passed native Space, occlusion, bounds, drawer, idle hide and pointer wake checks plus 20 rapid selections and 16 decoder switches. Keep stress coverage for the intermittent native fault.
- Verify the Dock and Cmd-Tab artwork visually and check cursor auto-hide and switching between unrelated Spaces on hardware.
