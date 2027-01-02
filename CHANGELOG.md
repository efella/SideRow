# Changelog

All notable changes to SideRow are documented in this file.

## [Unreleased]

- SideRow asks before it joins a room from a Discord invite. Before, it joined at once if you weren't in a room. The question says that people in the room can see your IP address, and that you'll leave your current room if you are in one.
- When someone else in a room opens a web address, SideRow asks you before your computer connects to the site. It asks once per site until you leave the room. If you say no, you stay in the room without the video and the others can play without you. A host on 1.1 keeps waiting for you.
- The default Discord status no longer shows season and episode numbers. **Full** still shows them.
- Your Discord status stops showing the room as soon as you leave or close it.
- Early Start finds the video's index in MP4, MOV, MKV and WebM files and downloads it right after the first part. Before, it downloaded the last part of the file, which doesn't always have the index.
- While guests download with Early Start, the host's timeline shows which parts everyone already has. Guests on 1.1 don't report this, so there is no mark while one of them is downloading.
- **Delete partial download** removes a download that is running, paused or cancelled. **Preferences → Storage** lists unfinished downloads that haven't been used for a week.
- When the file being sent is moved, deleted or changed, or its drive is disconnected, both people see the file name and the reason. SideRow tries to open the file once more before it stops.
- SideRow tells you before a download starts if the file is too large for a FAT32 drive.
- On Windows, a large download no longer stalls while Windows fills the file with zeros.
- **Fix timing automatically** can compare a subtitle with the speech in the video when there is no other subtitle. This needs FFmpeg and a video of at least 6 minutes. SideRow listens to five parts of the video and changes the timing only when at least three of them agree.
- Automatic timing says what went wrong: the subtitle or the video can't be read, FFmpeg is missing or doesn't start, there is nothing to compare with, or nothing matches well enough. The cause is written to `logs/siderow.log`. Before, most problems had the same message, and a comparison that took over three minutes stayed on "Comparing…".
- Automatic timing has a **Cancel** button. It also stops when the movie changes or you leave the room.
- A downloaded subtitle is still added when its timing can't be fixed, and SideRow says why.
- The IMDb download waits while a movie plays or a file is being sent, and continues on its own about 10 seconds later. **Cancel** works while it waits.
- **Check for newer data once a week** in **Preferences → Library** asks IMDb whether its data changed. It is off until you turn it on, and it downloads nothing.
- Problems with the Discord connection are written to `logs/siderow.log` in SideRow's data folder. Before, they were dropped.

## [1.1.0] - 2026-12-29

### Rooms

- Rooms and transfers now run inside SideRow. The separate Node.js process is gone, and SideRow no longer ships Node.js.
- Fixed joining with the 12-character room code. In 1.0.0 it always failed for guests.
- Fixed guests being blocked from the room when their connection dropped after the host used **Rotate code**. They now reconnect on their own.
- Fixed **Kick** doing nothing when the guest's connection had just dropped. They are now blocked and can't reconnect.
- Fixed a paused transfer staying paused when someone pressed **Resume** while the connection was coming back.
- When a connection drops for less than 5 seconds, playback continues and both players stay in step. After 5 seconds SideRow pauses and shows a warning.
- The **Direct** and **Relay** badge now follows the connection. It used to stay on **Relay** after a direct connection was found.
- When the host opens a movie with a saved position, they can choose **Resume from** that time **for everyone** or **Start from 00:00**. Before, opening it in a room always started from the beginning.
- The next episode opens for guests who opened the first one with **Open File** and have no library folder. SideRow looks in that file's folder and in the season folders next to it.
- You can set a display name when you create or join a room, or in **Preferences**. SideRow uses your computer's user name until you change it. If the host is on 1.0.0, a changed name shows the next time you join.
- The participants list shows each person's connection, delay and video status on separate lines.
- The **Transfer** section folds to one line when everyone has the file. It opens on its own when someone needs the file or a transfer is running.
- The reaction icons are now in color and look the same on Windows, macOS and Linux.

### Library

- The Library has a search box for titles and file names, and separate filters for watch status, year and genre. You can sort by recently watched, recently added, title, year or rating.
- A series you are in the middle of stays in **Continue Watching**. After you finish an episode, the next one appears there as **Up next**, also when it is in the next season.
- You can add IMDb ratings and genres in **Preferences → Library**. SideRow downloads IMDb's public data (about 230 MiB, or 285 MiB with episode ratings) and keeps an index of about 50 MiB on your computer. No account or key is needed. SideRow only downloads it when you ask, and you can update or delete it there.
- You can import the export ZIP from your Letterboxd account to filter by your watchlist and sort by your own ratings. The file stays on your computer.
- Movies that were found on IMDb have links to their IMDb and Letterboxd pages. Series have the IMDb link only.

### Subtitles

- Added **Fix timing automatically** for subtitles that show too early or too late. SideRow compares the times with another subtitle for the same video, in any language, and corrects a constant shift or a different frame rate. It leaves the subtitle alone when nothing matches well enough. **Undo** brings the original timing back, and the file itself is never changed.
- A new setting does the same for subtitles you download from OpenSubtitles. It is off until you turn it on.

### Videos from a link

- YouTube and similar sites now play in up to 1080p by default. Before, YouTube stopped at 360p. You can choose another limit in **Preferences → Tools**.
- In a room, everyone opens the same page on their own computer. When someone's video has to load, the room waits and goes on by itself.
- You can update yt-dlp in **Preferences → Tools**. Many YouTube videos also need a JavaScript runtime. SideRow uses Deno, Node.js 22 or QuickJS if you have one, and can download QuickJS.
- When the site stops serving a video in the middle, SideRow gets a new address and continues from the same time.
- When a link does not open, the message says what the problem is and offers the download or update that fixes it.

### Player and settings

- **Preferences** has a sidebar with nine pages. The two subtitle tabs are now one page.
- **Media Info** shows the video, audio and subtitle tracks with readable names. You can show the file in its folder and copy its quick fingerprint.
- Fixed the equalizer handles being cut off at the right edge. The equalizer and picture sliders have a new look.
- Brought back the button that returns to the library. In a room, SideRow asks first, and you stay connected.
- Fixed a freeze on macOS when another video was opened right after one had started.
- Fixed a rare case on macOS where SideRow stayed in the Dock after its window had closed.
- Added tooltips to buttons that were hard to guess, and **?** links that open the docs.

### Languages

- The new text is available in all 20 languages. Many older labels that were always in English, such as **Send movie** and **Participants**, are now translated too. So are the Discord status and the messages about downloading FFmpeg, yt-dlp and QuickJS.
- Fixed the Arabic and Urdu layout. The video covered the side panel, the controls over the video did not show, and the rewind and forward icons were swapped.

### Linux

- SideRow now starts with the normal VLC package. It used to need the development files (`libvlc-dev` or `vlc-devel`) as well.

### Compatibility

- 1.1.0 and 1.0.0 can be in the same room and send each other files. A guest on 1.0.0 has to join with the direct `SR1-` code.

### For developers

- Building SideRow no longer needs Node.js. The room engine is a Rust library in `native/peer-core`.
- Added `dotnet test tests/unit`, which includes a check that all 20 languages have the same keys and placeholders.
- Added `tests/cross-machine`, which drives SideRow on a Windows PC and a Mac through the room scenarios.

## [1.0.0]

Initial SideRow release for Windows x64 (`SideRow.Desktop.exe`), Apple Silicon macOS (`SideRow.app`, `com.efella.siderow`), and Linux x64 (`AppImage`).

### Playback and library

- Local video playback powered by LibVLC with chapter navigation, Skip intro button, undo seek (`Ctrl+Z` / `⌘Z`), always-on-top mini-player (`Shift+T`), subtitle appearance styling, legacy encoding overrides, Dialogue Boost, custom 10-band EQ, Night Mode, and optional FFmpeg black-bar auto-crop.
- Media library for movies and TV series with thumbnails, watched badges, progress bars, Continue Watching, automatic next-episode playback, managed download discovery (`SideRow/` and `.siderow-library.json`), and per-series track and crop memory (`series-tracks.json`).
- Snapshots saved to `Pictures/SideRow`.

### Rooms and sync (`siderow/1`)

- Peer-to-peer playback sync over Iroh for up to 8 people by default (configurable up to 16), with optional host approval for each guest, optional host-only control, and session kick blocking.
- Soft `±3%` drift catch-up before falling back to a seek, manual per-user offset in 0.1 s steps, and 160 px JPEG frame comparison.
- Room chat with quick pings (`Wait`, `Ready`, `Haha`, `Nice`), host-initiated ready checks (35 s timeout), and direct subtitle sharing (`.srt`, `.ass`, `.ssa`, `.vtt` up to 25 MiB).
- `SR1-` invite codes: full JSON up to 2048 chars and compact binary up to 128 chars for Discord `secrets.join`.
- Optional Discord Rich Presence over local IPC (title hidden by default) with auto-renewing host invites.

### Transfers and Early Start (`siderow/files/1`)

- Direct encrypted QUIC file and subtitle transfers on a separate endpoint from room control, with 4 MiB SHA-256 chunk verification, pause/resume, crash-safe chunk maps, upload rate limits, and optional mutual-consent relay fallback.
- Single-movie, episode-range, and full-season offers with `Send to missing` support and local file reuse detection.
- Opt-in Early Start playback through a token-protected `127.0.0.1` loopback HTTP preview server while downloads continue in the background (default 25% contiguous verified threshold).

### Tools and distribution

- Bundled `subbs-core` Track & Mux Editor for inspecting streams, adding audio or subtitle tracks, editing chapters and delays, batch-embedding season subtitles, and replacing originals with backup recovery.
- Optional in-app FFmpeg/ffprobe download in **Preferences → Tools** (nothing downloaded at startup).
- Distributed via GitHub Releases (`SideRow-1.0.0-win-x64-Setup.exe`, `SideRow-1.0.0-win-x64.zip`, `SideRow-1.0.0-macos-arm64.dmg`, `SideRow-1.0.0-macos-arm64.zip`, `SideRow-1.0.0-linux-x64.AppImage`, with `SHA256SUMS`) and Homebrew. winget and Microsoft Store (MSIX) versions are in review and not available yet.
- Added optional on-demand URL playback (`Ctrl+U` / `⌘U`) for direct `.mp4`/`.m3u8` links and public video pages using SHA-256-verified `yt-dlp` stored in the user tools directory, synced across rooms by canonical URL.
- Added `winget` manifest generation (`packaging/Update-Winget.ps1`), Homebrew cask template (`packaging/homebrew/siderow.rb.template`), and gated release workflow automation.
- Added Linux XDG paths, `xdg-open` reveal, AppImage update support, and actionable diagnostics when system `libvlc` is missing.
- Added mixed-media room playlists, floating emoji reactions, `Shift+I` sync telemetry HUD, macOS in-place `.zip` updater, and 20-language localization (including RTL layout for Arabic and Urdu).
- Added 12-character Crockford Base32 DHT room codes (`XXXX-XXXX-XXXX`) using pure-JS `bittorrent-dht`, hourly `scrypt` + RFC 8410 Ed25519 + AES-256-GCM records, rollover pre-publishing, and expandable `SR1-` direct invite fallback.
- Added host-enforced join security: 3-strike per-peer ban, 8-in-60 s unknown-peer circuit breaker (120 s cooldown), 1-click Lock room, opt-in Approve-before-joining waiting room with zero-leak isolation (capped at 10 pending knocks), and Rotate code without disconnecting active peers.
- Added token-bucket P2P upload bandwidth pacing in `native/peer/bulk.cjs` with live mid-transfer updates (`Unlimited`, `Voice-call safe (25 Mbps)`, `Medium (10 Mbps)`, `Low (5 Mbps)`, custom `1`–`1000` Mbps) and telemetry HUD display.
- Added Voice-Call Dialogue Boost toggle using the 10-band LibVLC `Equalizer` API with safe preamp headroom while preserving and restoring custom EQ settings.
- Added **Sync playback only (no file sharing)** mode so play, pause, seek, speed, chat, and ready checks stay synced when each viewer uses their own file or link.
- Added Dual Subtitles overlay (`.srt`, `.vtt`, `.ass`, `.ssa` parser with tag stripping, overlapping-cue binary search, RTL line detection, independent `±100 ms` offset, position, font scale, and background opacity) while keeping LibVLC rendering the primary track natively.
- Added built-in OpenSubtitles REST API v1 search (strictly opt-in with user-provided key) featuring 64-bit `moviehash` calculation, multi-language queries, automatic hash-to-IMDb/title fallback with different-release badges, daily quota readout, and 1-click P2P room sharing.
- Added optional BYOK subtitle translation (`DeepL` Free `:fx` / Pro and OpenAI-compatible / local Ollama) with 35-cue batching, exact timestamp preservation, mismatch retry/fallback, progress reporting, and cancellation.
- Added on-the-fly FFmpeg Proxy Transcoder ("Slow Upload Rescue") with `1080p Fast (6 Mbps)`, `720p Light (3 Mbps)`, and `720p Ultra-Light (1.5 Mbps)` presets, `-movflags +faststart`, hardware encoder probing with automatic `libx264` fallback, atomic `.part.mp4` cache writes under `CacheRoot/proxies/`, live progress/speed display, and proxy cache cleanup in Preferences.
