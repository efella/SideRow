<div align="center">

<img src="docs/images/logo.png" alt="SideRow logo" width="96" />

# SideRow

**Watch local video files and public video streams in sync with friends on Windows, Apple Silicon macOS, and Linux.**

Playback sync and file transfers run directly between peers over Iroh. Video files stay on your computer, with no account and no central media server.

[![Latest Release](https://img.shields.io/github/v/release/efella/SideRow?color=E59A38&label=Release)](https://github.com/efella/SideRow/releases/latest)
[![Platforms](https://img.shields.io/badge/Platforms-Windows%20x64%20%7C%20macOS%20Apple%20Silicon%20%7C%20Linux%20x64-2D2D32)](https://github.com/efella/SideRow/releases/latest)
[![License](https://img.shields.io/badge/License-MIT-blue.svg)](LICENSE)

[Download](#download) · [Features](#features) · [Screenshots](#screenshots) · [Quick start](#quick-start) · [User guide](GUIDE.md)

<br />

<img src="docs/images/hero-player.png" alt="SideRow video player with playback controls and subtitles" width="100%" />

</div>

---

## Features

- **Local LibVLC playback.** Open movies or TV series folders with chapter navigation, undo seek, per-series track and crop memory, Voice-Call Dialogue Boost (10-band EQ), custom 10-band EQ, Night Mode, FFmpeg auto-crop, Skip intro, subtitle appearance settings, and an always-on-top mini-player.
- **Dual subtitles overlay.** Keep LibVLC rendering the primary subtitle track (preserving ASS/SSA styling and bitmap PGS/VobSub tracks) while showing a synchronized secondary `.srt`/`.vtt`/`.ass`/`.ssa` overlay with independent timing offset (`±100 ms`), position (`Top` or `Above primary`), font scale, background opacity, and automatic RTL line detection.
- **Built-in subtitle search (OpenSubtitles REST API v1) & BYOK translation.** Optionally add your own free OpenSubtitles API key in **Preferences → Subtitles** to search by 64-bit `moviehash` with multi-language queries, automatic hash-to-IMDb/title fallback for missing languages, quota tracking, and 1-click P2P room sharing. Optionally translate any subtitle file using your own DeepL key (`:fx` Free or Pro) or an OpenAI-compatible endpoint (such as local Ollama) with exact timestamp preservation.
- **On-the-fly FFmpeg proxy transcoder.** Generate smaller fast-start MP4 copies (`1080p Fast 6 Mbps`, `720p Light 3 Mbps`, `720p Ultra-Light 1.5 Mbps`) into SideRow's proxy cache for slow uploads without modifying your original file, probing hardware encoders first and falling back cleanly to `libx264`.
- **Peer-to-peer sync over Iroh (`siderow/1`).** Sync up to 8 people by default (configurable up to 16). Play, pause, seek, and speed stay shared while volume, audio tracks, and subtitles stay local. Soft `±3%` drift catch-up nudges playback rate before falling back to a seek.
- **Short 12-char DHT room codes and direct fallback.** Online rooms publish an encrypted, hourly-rotated BEP 44 Mainline DHT rendezvous record keyed by a 12-character Crockford Base32 room code (`XXXX-XXXX-XXXX`). Full and compact `SR1-` direct invite codes remain available as a fallback on networks that block UDP DHT, and the Join box auto-detects both formats.
- **Sync playback only (no file sharing).** Keep play, pause, seek, speed, chat, and ready checks aligned while each viewer plays their own local file or private URL with no automatic transfers or URL overwrites.
- **File matching, offset, and frame comparison.** Exact and compatible file checks catch mismatched cuts. Guests can compare a 160 px frame JPEG with the host and adjust per-user sync offset in 0.1 s steps.
- **Direct file and subtitle transfer (`siderow/files/1`).** Send a movie, selected episodes, or a whole season directly to room peers over an encrypted QUIC connection with optional relay fallback (off by default unless both sides allow it), a live token-bucket upload cap (`Unlimited`, `Voice-call safe (25 Mbps)`, `Medium (10 Mbps)`, `Low (5 Mbps)`, or custom `1`–`1000` Mbps), and crash-safe resume from verified 4 MiB chunks.
- **Early Start playback.** Receivers can start watching before a download finishes once contiguous verified bytes from the start pass the chosen threshold (default 25%).
- **Optional URL and stream playback.** Open direct `.mp4`/`.m3u8` URLs or public video links (`Ctrl+U` / `⌘U`). SideRow never bundles `yt-dlp`; when needed, it prompts a one-click download from GitHub Releases verified against `SHA2-256SUMS` into your user tools directory. Rooms share the canonical URL so every peer resolves its own stream and stays in sync without file transfers.
- **Room controls, security, chat, playlist, and telemetry.** Host-enforced per-peer 3-strike ban, global anti-Sybil circuit breaker (8 failed unknown handshakes in 60 s triggers a 120 s join cooldown), 1-click **Lock room**, optional **Approve before joining** waiting room (off by default), **Rotate code** (keeps connected peers undisturbed), host-only playback lock, session kick blocking, ready checks, room chat with quick pings, floating emoji reactions, mixed-media room playlists, `Shift+I` sync telemetry HUD, and direct subtitle sharing (`.srt`, `.ass`, `.ssa`, `.vtt` up to 25 MiB).
- **20-language UI.** Ships with English, Turkish, German, French, Spanish, Portuguese, Russian, Indonesian, Filipino, Simplified Chinese, Japanese, Korean, Vietnamese, Hindi, Bengali, Marathi, Telugu, Arabic (RTL), Urdu (RTL), and Swahili.
- **Bundled `subbs-core` Track & Mux Editor.** Add audio or subtitle tracks, edit chapters and metadata, adjust delays, or batch-embed subtitles across a season using stream copy by default and verified backups when replacing files.
- **Discord Rich Presence and `SR1-` invites.** Optional local Discord IPC integration hides titles by default. Hosts can publish compact binary `SR1-` invites (up to 128 chars) that auto-renew before the 10-minute expiry. Full JSON `SR1-` invites run up to 2048 chars.
- **Updates.** GitHub Releases builds check for updates at most once every 12 hours (toggleable in **Preferences → Playback & Subtitles**) and verify downloads against `SHA256SUMS`. Microsoft Store builds skip GitHub update checks and show that updates are managed by Microsoft Store.

---

## Screenshots

<table>
  <tr>
    <td width="50%" align="center">
      <img src="docs/images/library.png" alt="SideRow series view with thumbnails, watched badges, and progress bar" width="100%" />
      <br />
      <sub>Media library and series view with thumbnails, watched badges, progress bars, and season tabs.</sub>
    </td>
    <td width="50%" align="center">
      <img src="docs/images/room-sync.png" alt="SideRow room panel showing synced participants and transfer controls" width="100%" />
      <br />
      <sub>Room and transfer panel showing file match checks, participant controls, and episode sending.</sub>
    </td>
  </tr>
  <tr>
    <td colspan="2" align="center">
      <img src="docs/images/tools.png" alt="SideRow Track and Mux Editor with external subtitle track inspector" width="72%" />
      <br />
      <sub>Track &amp; Mux Editor for lossless subtitle and audio editing, language tags, delay offsets, and batch season embedding.</sub>
    </td>
  </tr>
</table>

---

## Download

Get SideRow `v1.0.0` from [GitHub Releases](https://github.com/efella/SideRow/releases/latest) or the Microsoft Store (MSIX package). Everyone in a room should run the same version.

| Platform | Channel | File |
| --- | --- | --- |
| Windows (x64) | GitHub Releases (installer) | [SideRow-1.0.0-win-x64-Setup.exe](https://github.com/efella/SideRow/releases/download/v1.0.0/SideRow-1.0.0-win-x64-Setup.exe) |
| Windows (x64) | GitHub Releases (portable ZIP) | [SideRow-1.0.0-win-x64.zip](https://github.com/efella/SideRow/releases/download/v1.0.0/SideRow-1.0.0-win-x64.zip) |
| Windows (x64) | Microsoft Store | MSIX package (updates managed by Microsoft Store) |
| macOS (Apple Silicon) | GitHub Releases (DMG) | [SideRow-1.0.0-macos-arm64.dmg](https://github.com/efella/SideRow/releases/download/v1.0.0/SideRow-1.0.0-macos-arm64.dmg) |
| macOS (Apple Silicon) | GitHub Releases (ZIP) | [SideRow-1.0.0-macos-arm64.zip](https://github.com/efella/SideRow/releases/download/v1.0.0/SideRow-1.0.0-macos-arm64.zip) |
| Linux (x64) | GitHub Releases (AppImage) | [SideRow-1.0.0-linux-x64.AppImage](https://github.com/efella/SideRow/releases/download/v1.0.0/SideRow-1.0.0-linux-x64.AppImage) |

Package managers (published when release automation tokens are configured):

```powershell
# Windows (winget)
winget install efella.SideRow
```

```sh
# macOS (Homebrew tap)
brew install --cask efella/tap/siderow
```

```sh
# Linux (AppImage; requires system libvlc / vlc)
chmod +x SideRow-1.0.0-linux-x64.AppImage
./SideRow-1.0.0-linux-x64.AppImage
```

Both Windows GitHub downloads include the Microsoft Visual C++ runtime required by Iroh and `subbs-core`. For the Windows portable ZIP, extract the full archive before running `SideRow.Desktop.exe`.

### Quick start

1. Drop a video file or series folder onto the window, or click **+ Add folder** to add it to your library.
2. Click **SideRow → Create room**, share the `SR1-` invite code privately, and approve each guest after comparing joining IDs.
3. Press `Space` once everyone has the video open. If someone lacks a copy, send it from the **Transfer** panel.

See [GUIDE.md](GUIDE.md) for transfer recovery, Early Start, frame comparison, subtitle timing, and series queues.

### Keyboard shortcuts

| Action | Windows | macOS |
| --- | --- | --- |
| Open movie / folder / URL | `Ctrl+O` / `Ctrl+Shift+O` / `Ctrl+U` | `⌘O` / `⇧⌘O` / `⌘U` |
| Play or pause | `Space` | `Space` |
| Seek 10 seconds | `←` / `→` | `←` / `→` |
| Undo last seek | `Ctrl+Z` | `⌘Z` |
| Previous / next chapter | `[` / `]` | `[` / `]` |
| Room chat (in a room) | `Enter` | `Enter` |
| Mini-player | `Shift+T` | `⇧T` |
| Add subtitles | `Ctrl+L` | `⌘L` |
| Track & Mux Editor | `Ctrl+M` | `⇧⌘M` |
| Fullscreen | `F` or `F11` | `F` or `⌃⌘F` |
| Command palette | `Ctrl+K` | `⌘K` |
| Preferences | `Ctrl+,` | `⌘,` |

---

<details>
<summary><strong>Verify downloads with SHA256SUMS</strong></summary>

<br />

GitHub Release artifacts are currently unsigned. Compare the downloaded file's SHA-256 digest against [`SHA256SUMS`](https://github.com/efella/SideRow/releases/download/v1.0.0/SHA256SUMS) on the [v1.0.0 release page](https://github.com/efella/SideRow/releases/tag/v1.0.0) before running it.

```powershell
# Windows PowerShell
Get-FileHash -Algorithm SHA256 .\SideRow-1.0.0-win-x64-Setup.exe
```

```sh
# macOS Terminal
shasum -a 256 SideRow-1.0.0-macos-arm64.dmg
```

See [SECURITY.md](SECURITY.md) for vulnerability reporting and invite handling.

</details>

<details>
<summary><strong>First-launch notes (Windows and macOS)</strong></summary>

<br />

On macOS, drag **SideRow.app** (`com.efella.siderow`) to **Applications**. If Gatekeeper flags the unsigned app, click **Done** (not *Move to Trash*), then go to **System Settings → Privacy & Security → Open Anyway**, or clear quarantine from Terminal:

```sh
xattr -cr "/Applications/SideRow.app"
```

macOS may ask for folder access the first time SideRow reads **Movies**, **Downloads**, or an external drive.

On Windows GitHub builds, click **More info → Run anyway** on the SmartScreen prompt.

If you use a VPN with split tunneling on Windows, exclude both `SideRow.Desktop.exe` and `peer\node.exe` so direct peer connections bypass the VPN. To keep traffic inside the VPN instead, forward a UDP port and set it under **Preferences → Network → Host UDP port**.

</details>

<a id="building-from-source"></a>
<details>
<summary><strong>Optional FFmpeg setup and building from source</strong></summary>

<br />

FFmpeg and ffprobe are only needed for library thumbnails, black-bar auto-crop, the **Track & Mux Editor**, and subtitle embedding. Nothing downloads at startup. Open **Preferences → Tools** to download a verified build or point SideRow to an existing FFmpeg folder.

Building from source requires the .NET 10 SDK, Node.js 24, and stable Rust.

```powershell
# Windows x64 restore, build, and tests
npm ci --prefix native/peer --ignore-scripts
dotnet restore SideRow.slnx -r win-x64 -p:SelfContained=true --locked-mode
dotnet build src/SideRow.Desktop -c Release -r win-x64 -p:SelfContained=true --no-restore
cargo test --locked --manifest-path subbs-core/Cargo.toml
node --test tests/storage.test.cjs tests/ranges.test.cjs tests/relay.test.cjs tests/network.test.cjs
dotnet publish src/SideRow.Desktop -c Release -r win-x64 --self-contained true --no-restore -p:SmokeTest=true -o "$env:TEMP\siderow-smoke"
```

```powershell
# Windows x64 package (requires MSVC x64 CRT redistributables + Inno Setup 6)
./packaging/Build-Windows.ps1 -Version 1.0.0 -RequireInstaller
```

```sh
# macOS Apple Silicon package (requires Xcode Command Line Tools + arm64 .NET & Node.js 24)
rustup target add aarch64-apple-darwin
./packaging/Build-Mac.sh --version 1.0.0
```

```sh
# Linux x64 AppImage (requires system libvlc, Node.js 24, Rust, and appimagetool)
rustup target add x86_64-unknown-linux-gnu
./packaging/Build-Linux.sh --version 1.0.0
```

Packages and checksums are written to `artifacts/`.

| Directory | Purpose |
| --- | --- |
| [src/SideRow.Desktop](src/SideRow.Desktop) | Avalonia UI, LibVLC playback, library, and room controls |
| [native/peer](native/peer) | Node.js peer process, Iroh networking, and transfers |
| [subbs-core](subbs-core) | Rust media inspection and muxing helper |
| [packaging](packaging) | Platform builds, installer definitions, and notices |
| [tests](tests) | Transport, playback, editor, and room checks |

See [ARCHITECTURE.md](ARCHITECTURE.md), [CONTRIBUTING.md](CONTRIBUTING.md), [tests/README.md](tests/README.md), and the [release workflow](.github/workflows/release.yml).

</details>

---

## Documentation and license

- [User guide (`GUIDE.md`)](GUIDE.md): transfers, Early Start, frame comparison, subtitle timing, and shared queues
- [Changelog (`CHANGELOG.md`)](CHANGELOG.md): release notes for `v1.0.0`
- [Security policy (`SECURITY.md`)](SECURITY.md): private reporting, protocol notes, and download verification
- [Privacy policy (`PRIVACY.md`)](PRIVACY.md): P2P IP exposure, local storage paths, Discord IPC, and update checks
- [Accessibility (`ACCESSIBILITY.md`)](ACCESSIBILITY.md): keyboard controls, known limitations, and reporting barriers
- [Third-party licenses (`THIRD_PARTY_LICENSES.md`)](THIRD_PARTY_LICENSES.md): LibVLC, .NET, Iroh, `subbs-core`, and bundled notices

SideRow is released under the [MIT License](LICENSE).
