# Watch Together 4.7.1 · Windows x64 complete

Milestones 1–4 are complete. Next is macOS. Preserve Track A, Subbs and the verified replacement workflow. Read ARCHITECTURE.md through the Milestone 4 update.

## Release
- Built with ./packaging/Build-Windows.ps1 -Version 4.7.1 -SkipRestore -SkipSubbsBuild.
- artifacts/WatchTogether-4.7.1-win-x64.zip and matching .sha256 are verified. SHA-256 961f327c2d285d0f12ac4771b49cc022d4769c0051e573c05c349561415c90eb.
- Desktop version and archived peer scripts verified. Archived bin/subbs-core.exe matches 4.6.0 byte for byte. Release outputs cannot be overwritten.

## 4.7.1 polish
- Follow-up build artifacts/WatchTogether-4.7.1-external-win-x64.zip keeps version 4.7.1. TrackEditor detects matching subtitles and Audio/Dubs companions plus attached player subtitles. External rows are checked without taking over Default. The editor smoke test verified matching, deduplication and badges.
- Tools/TrackEditor now uses a compact track table, drop hint, selected-track inspector and single action footer. Use ? for compatibility details. Keep original preserves MKV, MP4, M4V and MOV. AVI, TS and WebM default to MKV because the helper only writes those four formats.
- BatchEmbed separates matched and unmatched episodes. ToolStyles.axaml and ToolWork.cs share styles and active mux progress. Networking, Rust and replacement internals are unchanged.
- Assets/app-icon.svg, WatchTogether.ico and unmasked app-icon-1024.png are under src/WatchTogether.Desktop. Regenerate with node packaging/Build-Icon.cjs. Use the square PNG for macOS.
- Verified all seven PNG frames in the EXE, Windows shell and small/large window icon colors, plus Explorer and editor/preferences title bars visually. Taskbar and Alt-Tab were checked through the native icon slots only.
- UI smoke passed with Turkish subtitle detection, editing, compatibility preview and icons. Mux checks and the full desktop suite passed (artifacts/m471-final.log). The first playback run timed out on a VLC snapshot. The rerun passed without playback code changes.

## Implementation
- MainWindow.axaml, TransportBar, MainWindow.Overlay.cs, OverlayMotion and MainWindow.Drawer.cs handle the room pill, landing action, tab pills, tunneled Space, interruptible fades and bottom drawer in the VideoView overlay.
- Preferences v1 adds display name (OS username by default), capacity 8 including host (max 16), 3 simultaneous uploads and everyone-can-control by default.
- native/peer/peer.cjs handles authenticated connections, queued approvals, session kick blocks and roster fanout. RoomPeer, RoomRoster, TimelineSync and MainWindow.Room.cs keep independent clocks and sequence gates, host revisions and targeted late-join snapshots. Use 4.7.1 on every device.
- scheduler.cjs meters a shared upload budget. bulk.cjs and season.cjs share a manifest and prepare one episode at a time. Guests must accept or decline for the season to progress. Re-offer disconnected group or temporary uploads to reuse verified chunks.
- MainWindow.Replacement.cs drains conflicting group uploads and bounds all pause ACKs to 1.5 s total. EpisodeEmbedQueue tracks consumers and recovers orphan files from upload leases at startup. Embedding and local replacement remain opt-in.

## 4.7.0 group verification
- Passed mux console checks, Tools UI, v1 preferences, playback and two-player regression suite including embedded Turkish subtitles, season navigation, fullscreen drawer and Early Start. Standalone MOV, MKV, MP4 and tail-metadata MP4 passed.
- Passed 14 storage/range tests and Node peer, transfer, season and group tests. One host + three guests verified concurrent downloads, Early Start, shared preparation, cancellation and kick/disconnect cleanup.
- Four real desktop players passed late joins during playback, named pause, host-only enforcement, racing seeks, aggregate ACKs and kick. Logs under artifacts/m4-final.log, m4-group.log, m4-network.log and m4-early*.log.
- Tests used local Windows processes and routed Avalonia key events. Separate PCs, WAN, physical keyboard focus across applications, the full 16-person limit and macOS remain unverified.

## macOS
- Port Platform/WindowsFocus.cs, file identity, locking, atomic swap, recycle and received-storage ownership checks. Revisit video overlay focus, tool discovery, helper packaging, LibVLC and native Iroh staging on Apple Silicon.
