<div align="center">

<img src="docs/images/logo.png" alt="WatchTogether logo" width="96" />

# WatchTogether

**Watch local video files in sync with friends on Windows and Apple Silicon macOS.**

Playback sync and file transfers run directly between peers over Iroh. Your videos stay on your computer, and you do not need an account or a central server.

[![Latest Release](https://img.shields.io/github/v/release/efella/WatchTogether?color=E59A38&label=Release)](https://github.com/efella/WatchTogether/releases/latest)
[![Platforms](https://img.shields.io/badge/Platforms-Windows%20x64%20%7C%20macOS%20Apple%20Silicon-2D2D32)](https://github.com/efella/WatchTogether/releases/latest)
[![Total Downloads](https://img.shields.io/github/downloads/efella/WatchTogether/total?color=3FB950&label=Downloads)](https://github.com/efella/WatchTogether/releases)
[![License](https://img.shields.io/badge/License-MIT-blue.svg)](LICENSE)

[Download](#download) · [Features](#features) · [Screenshots](#screenshots) · [Quick start](#quick-start) · [User guide](GUIDE.md)

<br />

<img src="docs/images/hero-player.png" alt="WatchTogether video player with playback HUD and subtitles" width="100%" />

</div>

---

## Features

- Sync playback for up to 8 people by default (configurable up to 16) over peer-to-peer Iroh connections. Play, pause, seek, and playback speed stay shared across the room while volume, audio tracks, and subtitles stay local.
- Chat in-room with an overlay feed and quick pings (`Wait`, `Ready`, `Haha`, `Nice`), run a host ready check before pressing play, share external subtitle files directly to the room, and adjust per-guest sync offset when needed.
- Browse movie and TV series folders in the built-in library with thumbnails, progress bars, watched badges, unified download discovery, and automatic next-episode playback.
- Keep local playback tailored with per-series track and crop memory, optional FFmpeg black-bar auto-crop, Dialogue Boost and persistent custom EQ presets, a Skip intro button, chapter navigation, undo seek, and a floating always-on-top mini-player.
- Show playback status on Discord via Rich Presence (title hidden by default) with optional auto-renewing compact `WT2-` room invites for hosts.
- Send a movie, selected episodes, or a whole season directly to anyone in the room who needs the files. Interrupted transfers resume from verified chunks, and receivers can start watching before the full download finishes.
- Edit tracks with the built-in **Track & Mux Editor** to add audio or subtitles, edit chapters, adjust delays, or batch-embed subtitles across a season. The editor uses lossless stream copy by default and keeps a backup in case a file swap fails.
- Check GitHub Releases for updates at most once every 12 hours (can be turned off in **Preferences → Playback & Subtitles**). Downloads are checked against `SHA256SUMS` before the app launches the update.
- Invites expire after 10 minutes (auto-renewed while hosting with Discord invites enabled), the host approves each guest individually, and relay fallback for file transfers is off by default unless both peers agree to use it.

---

## Screenshots

<table>
  <tr>
    <td width="50%" align="center">
      <img src="docs/images/library.png" alt="Series view with thumbnails, watched badges, and progress bar" width="100%" />
      <br />
      <sub>Media library and series view with thumbnails, watched badges, progress bars, and season tabs.</sub>
    </td>
    <td width="50%" align="center">
      <img src="docs/images/room-sync.png" alt="WatchTogether room panel showing synced participants and transfer controls" width="100%" />
      <br />
      <sub>Room and transfer panel showing file match checks, participant controls, and episode sending.</sub>
    </td>
  </tr>
  <tr>
    <td colspan="2" align="center">
      <img src="docs/images/tools.png" alt="Track and Mux Editor with external subtitle track inspector" width="72%" />
      <br />
      <sub>Track &amp; Mux Editor for lossless subtitle and audio editing, language tags, delay offsets, and batch season embedding.</sub>
    </td>
  </tr>
</table>

---

## Download

Get the latest build (`v5.2.0`) from [GitHub Releases](https://github.com/efella/WatchTogether/releases/latest). Everyone in the room should run the same version.

| Platform | Recommended | Alternative |
| --- | --- | --- |
| Windows (x64) | [WatchTogether-5.2.0-win-x64-Setup.exe](https://github.com/efella/WatchTogether/releases/download/v5.2.0/WatchTogether-5.2.0-win-x64-Setup.exe) (installer) | [Portable ZIP](https://github.com/efella/WatchTogether/releases/download/v5.2.0/WatchTogether-5.2.0-win-x64.zip) |
| macOS (Apple Silicon) | [WatchTogether-5.2.0-macos-arm64.dmg](https://github.com/efella/WatchTogether/releases/download/v5.2.0/WatchTogether-5.2.0-macos-arm64.dmg) (DMG) | [Portable ZIP](https://github.com/efella/WatchTogether/releases/download/v5.2.0/WatchTogether-5.2.0-macos-arm64.zip) |

Both Windows downloads include the Microsoft Visual C++ runtime needed by Iroh and `subbs-core`. If you use the Windows portable ZIP, extract the full archive before running `WatchTogether.Desktop.exe`.

### Quick start

1. Drop a movie file or series folder onto the window, or click **+ Add folder** to add it to your library.
2. Click **WatchTogether → Create room**, send the invite code to your friends privately, and approve each guest after comparing the joining IDs.
3. Press `Space` once everyone has the video open. If someone does not have a copy yet, send it from the **Transfer** panel.

For transfer recovery, frame comparison, subtitle timing, and the full shortcut list, see the [user guide](GUIDE.md).

### Keyboard shortcuts

| Action | Windows | macOS |
| --- | --- | --- |
| Open movie / folder | `Ctrl+O` / `Ctrl+Shift+O` | `⌘O` / `⇧⌘O` |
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

Releases are currently unsigned. Before opening an installer or archive, compare its SHA-256 digest with the matching entry in [`SHA256SUMS`](https://github.com/efella/WatchTogether/releases/download/v5.2.0/SHA256SUMS) on the [v5.2.0 release page](https://github.com/efella/WatchTogether/releases/tag/v5.2.0).

```powershell
# Windows PowerShell
Get-FileHash -Algorithm SHA256 .\WatchTogether-5.2.0-win-x64-Setup.exe
```

```sh
# macOS Terminal
shasum -a 256 WatchTogether-5.2.0-macos-arm64.dmg
```

See [SECURITY.md](SECURITY.md) for vulnerability reporting and invite privacy guidance.

</details>

<details>
<summary><strong>macOS and Windows first-launch notes</strong></summary>

<br />

On macOS, drag **WatchTogether** to **Applications**. When Gatekeeper warns that the app is unsigned, click **Done** (not *Move to Trash*), then open **System Settings → Privacy & Security → Open Anyway**. You can also clear the quarantine flag from Terminal:

```sh
xattr -cr "/Applications/Watch Together.app"
```

The first time you open videos from **Movies**, **Downloads**, or an external drive on macOS, the system may ask for folder access so WatchTogether can read subtitles and scan your library.

On Windows, click **More info → Run anyway** on the one-time SmartScreen prompt.

If you use a VPN with split tunneling on Windows, exclude both `WatchTogether.Desktop.exe` and `peer\node.exe` so direct peer connections can bypass the VPN. If you prefer to keep traffic inside the VPN, forward a UDP port in your VPN client and enter that port under **Preferences → Network → Host UDP port**.

</details>

<a id="building-from-source"></a>
<details>
<summary><strong>Optional FFmpeg / ffprobe setup and building from source</strong></summary>

<br />

WatchTogether only needs FFmpeg and ffprobe for library thumbnails, auto-crop black bars, the **Track & Mux Editor**, and subtitle embedding. Nothing is downloaded at startup. If you want those tools, open **Preferences → Tools** to download a verified build or point the app to an existing FFmpeg folder.

Building from source requires the .NET 10 SDK, Node.js 24, and stable Rust. Run the build script from the repository root; packages and checksums are written to `artifacts/`.

```powershell
# Windows x64 (requires MSVC x64 CRT redistributables + Inno Setup 6)
./packaging/Build-Windows.ps1 -Version 5.2.0 -RequireInstaller
```

```sh
# macOS Apple Silicon (requires Xcode Command Line Tools + arm64 .NET & Node.js 24)
rustup target add aarch64-apple-darwin
./packaging/Build-Mac.sh --version 5.2.0
```

| Directory | Purpose |
| --- | --- |
| [src/WatchTogether.Desktop](src/WatchTogether.Desktop) | Avalonia UI, LibVLC playback, library, and room controls |
| [native/peer](native/peer) | Node.js peer process, Iroh networking, and transfers |
| [subbs-core](subbs-core) | Rust media inspection and muxing helper |
| [packaging](packaging) | Platform builds, installer definitions, and notices |
| [tests](tests) | Transport, playback, editor, and room checks |

See [ARCHITECTURE.md](ARCHITECTURE.md), [tests/README.md](tests/README.md), and the [release workflow](.github/workflows/release.yml) for more detail.

</details>

---

## Documentation and license

- [User guide (`GUIDE.md`)](GUIDE.md): transfers, frame comparison, subtitle timing, batch editing, and shared queues
- [Security policy (`SECURITY.md`)](SECURITY.md): private vulnerability reporting and download verification
- [Third-party licenses (`THIRD_PARTY_LICENSES.md`)](THIRD_PARTY_LICENSES.md): LibVLC, .NET, Iroh, and bundled notices

WatchTogether is released under the [MIT License](LICENSE).
