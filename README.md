<div align="center">

<img src="docs/images/logo.png" alt="Watch Together logo" width="96" />

# Watch Together

**Watch local videos in sync with friends on Windows and Apple Silicon macOS — no uploads, no accounts, no servers.**

[![Latest Release](https://img.shields.io/github/v/release/efella/WatchTogether?color=E59A38&label=Release)](https://github.com/efella/WatchTogether/releases/latest)
[![Platforms](https://img.shields.io/badge/Platforms-Windows%20x64%20%7C%20macOS%20Apple%20Silicon-2D2D32)](https://github.com/efella/WatchTogether/releases/latest)
[![Total Downloads](https://img.shields.io/github/downloads/efella/WatchTogether/total?color=3FB950&label=Downloads)](https://github.com/efella/WatchTogether/releases)
[![License](https://img.shields.io/badge/License-MIT-blue.svg)](LICENSE)

[Download](#download--quick-start) · [Features](#key-highlights) · [Screenshots](#screenshots) · [Quick Start](#start-watching-in-30-seconds) · [Full Guide](GUIDE.md)

<br />

<img src="docs/images/hero-player.png" alt="Watch Together video player with playback HUD and subtitles" width="100%" />

</div>

---

## Key Highlights

- **Peer-to-peer sync via Iroh.** Host a room for **8 people by default (up to 16)** with shared play, pause, seek, and speed — while keeping volume, audio tracks, and subtitles personal. No accounts or central watch-party servers required.
- **Built-in Media Library & Series view.** Browse movies and seasons in one dark, distraction-free shelf with generated thumbnails, continue-watching bars, watched badges, and automatic next-episode flow.
- **Fast peer-to-peer file & season transfers.** Send a movie, individual episodes, or a whole season directly to friends who need it. Resume interrupted downloads safely, or start watching early while verified chunks arrive.
- **Subtitle & track Tools.** Use the built-in **Track & Mux Editor** to add audio, edit chapters, adjust delays, or batch-embed a season's subtitles — with lossless stream copy, backup, and rollback.
- **Prompted in-app auto-updates.** Checks GitHub Releases at most once every 12 hours (toggleable in **Preferences → Playback & Subtitles**) and verifies downloads against `SHA256SUMS` before launching the installer.
- **Local-first privacy.** Your videos stay on your computer. Invites expire in 10 minutes, hosts approve each guest privately, and relay fallback requires bilateral consent (off by default).

---

## Screenshots

<table>
  <tr>
    <td width="50%" align="center">
      <img src="docs/images/library.png" alt="Series Detail view with thumbnails, watched badges, and progress bar" width="100%" />
      <br />
      <sub><strong>Media Library &amp; Series Detail</strong> — Thumbnails, watched badges, progress bars, and season tabs.</sub>
    </td>
    <td width="50%" align="center">
      <img src="docs/images/room-sync.png" alt="Watch Together room panel showing synced participants and transfer controls" width="100%" />
      <br />
      <sub><strong>Live Room &amp; Transfer</strong> — Exact-match verification, participant controls, and episode sending.</sub>
    </td>
  </tr>
  <tr>
    <td colspan="2" align="center">
      <img src="docs/images/tools.png" alt="Track and Mux Editor with external subtitle track inspector" width="72%" />
      <br />
      <sub><strong>Track &amp; Mux Editor</strong> — Lossless subtitle/audio editing, language flags, delay offsets, and batch season embedding.</sub>
    </td>
  </tr>
</table>

---

## Download & Quick Start

Grab the latest builds from the [**GitHub Releases**](https://github.com/efella/WatchTogether/releases/latest) page (current version: **v5.2.0**). Use the same version on every computer in the room.

| Platform | Recommended | Alternative |
| --- | --- | --- |
| **Windows (x64)** | [WatchTogether-5.2.0-win-x64-Setup.exe](https://github.com/efella/WatchTogether/releases/download/v5.2.0/WatchTogether-5.2.0-win-x64-Setup.exe) *(Installer)* | [Portable ZIP](https://github.com/efella/WatchTogether/releases/download/v5.2.0/WatchTogether-5.2.0-win-x64.zip) |
| **macOS (Apple Silicon)** | [WatchTogether-5.2.0-macos-arm64.dmg](https://github.com/efella/WatchTogether/releases/download/v5.2.0/WatchTogether-5.2.0-macos-arm64.dmg) *(DMG installer)* | [Portable ZIP](https://github.com/efella/WatchTogether/releases/download/v5.2.0/WatchTogether-5.2.0-macos-arm64.zip) |

Both Windows packages include the Visual C++ runtime used by Iroh and `subbs-core`. For portable use on Windows, extract the entire ZIP before running `WatchTogether.Desktop.exe`.

### Start Watching in 30 Seconds

1. **Open your video** — Drop a movie or series folder onto the window (or click **+ Add folder** to populate your Media Library).
2. **Start a room** — Click **Watch Together → Create room**, share the private invite code with your friends, and approve each guest after comparing joining IDs.
3. **Press Space** — Everyone with a local copy syncs automatically. If someone needs a copy, offer it straight from the **Transfer** panel.

> Need more detail on transfer recovery, frame comparison, subtitle timing, or keyboard shortcuts? Read the **[Full User Guide (`GUIDE.md`)](GUIDE.md)**.

### Keyboard Shortcuts

| Action | Windows | macOS |
| --- | --- | --- |
| Open movie / folder | `Ctrl+O` / `Ctrl+Shift+O` | `⌘O` / `⇧⌘O` |
| Play or pause | `Space` | `Space` |
| Seek 10 seconds | `←` / `→` | `←` / `→` |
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
<summary><strong>macOS first-launch &amp; folder permission note</strong></summary>

<br />

- **macOS (Gatekeeper):** Drag **Watch Together** to **Applications**. On the Gatekeeper popup, click **Done** (not *Move to Trash*), then open **System Settings → Privacy & Security → Open Anyway** — or clear the quarantine attribute in Terminal:
  ```sh
  xattr -cr "/Applications/Watch Together.app"
  ```
- **Folder access:** When opening videos from **Movies**, **Downloads**, or external drives for the first time, macOS may ask for permission to read those folders so Watch Together can load subtitles and build your library.
- **Windows (SmartScreen):** Click **More info → Run anyway** on the one-time SmartScreen prompt.
- **Windows VPN tip:** If you use split tunneling, exclude both `WatchTogether.Desktop.exe` and `peer\node.exe` so direct peer connections bypass the VPN. Alternatively, forward a UDP port in your VPN client and enter it under **Preferences → Network → Host UDP port**.

</details>

<details>
<summary><strong>Optional FFmpeg / ffprobe setup &amp; building from source</strong></summary>

<br />

**FFmpeg / ffprobe** is only needed for thumbnails and the **Track & Mux Editor** / subtitle embedding tools. It is never downloaded at startup — open **Preferences → Tools** to download a verified build in one click or point Watch Together to an existing installation.

**Building from source** requires the .NET 10 SDK, Node.js 24, and stable Rust. Run from the repository root; packages and checksums are written to `artifacts/`.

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

See [ARCHITECTURE.md](ARCHITECTURE.md), [tests/README.md](tests/README.md), and the [release workflow](.github/workflows/release.yml) for details.

</details>

---

## Documentation & License

- [User Guide (`GUIDE.md`)](GUIDE.md) — transfers, frame comparison, subtitle timing, batch editing, and queues
- [Security Policy (`SECURITY.md`)](SECURITY.md) — private vulnerability reporting and download verification
- [Third-Party Licenses (`THIRD_PARTY_LICENSES.md`)](THIRD_PARTY_LICENSES.md) — LibVLC, .NET, Iroh, and bundled notices

Watch Together is released under the [MIT License](LICENSE).
