# Watch Together

Watch Together is a serverless peer-to-peer video player for Windows x64 and Apple Silicon Macs. Start a room for **8 people by default, up to 16 including the host**. Everyone watches a local copy on the same timeline. Guests who need the movie can download it from the host and start watching as verified chunks arrive.

- **Shared playback.** Play, pause, seek and change speed together. Keep volume, audio tracks and subtitles personal. The host can limit playback controls to one person.
- **Movies and series.** Match local copies, compare frames, send missing episodes and resume interrupted transfers. Early Start pauses the room when a viewer needs to buffer.
- **Track & Mux Editor.** Add audio, edit chapters or batch embed a season’s subtitles. Save a copy or opt into validated replacement with backup and rollback. Move embedded sidecars to the native Trash or Recycle Bin after a successful replacement.
- **Desktop integration.** Windows uses an in-window menu and custom title bar. macOS uses native menus, Command shortcuts and fullscreen transitions.

## Download and install v5.0.1

Use the same version on every computer. The [release page](https://github.com/efella/WatchTogether/releases/tag/v5.0.1) lists the checksum for each download in [SHA256SUMS](https://github.com/efella/WatchTogether/releases/download/v5.0.1/SHA256SUMS). Compare the SHA-256 digest with `Get-FileHash` in PowerShell or `shasum -a 256` on macOS before opening a download.

| Platform | Installer | Portable |
| --- | --- | --- |
| Windows x64 | [WatchTogether-5.0.1-win-x64-Setup.exe](https://github.com/efella/WatchTogether/releases/download/v5.0.1/WatchTogether-5.0.1-win-x64-Setup.exe) | [Windows ZIP](https://github.com/efella/WatchTogether/releases/download/v5.0.1/WatchTogether-5.0.1-win-x64.zip) |
| macOS arm64 | [WatchTogether-5.0.1-macos-arm64.dmg](https://github.com/efella/WatchTogether/releases/download/v5.0.1/WatchTogether-5.0.1-macos-arm64.dmg) | [Mac ZIP](https://github.com/efella/WatchTogether/releases/download/v5.0.1/WatchTogether-5.0.1-macos-arm64.zip) |

Both Windows packages include the Visual C++ runtime used by Iroh and subbs-core. On Windows, run Setup for your user account. For portable use, extract the entire ZIP and open `WatchTogether.Desktop.exe`. On Apple Silicon, open the DMG or extract the ZIP. Only proceed after verifying the download.

> [!NOTE]
> **First-launch security warnings:** Releases are currently unsigned, so your OS will show a one-time warning.
> - **macOS:** Drag **Watch Together** to **Applications**. On the Gatekeeper popup, click **Done** (not **Move to Trash**), then open **System Settings → Privacy & Security → Open Anyway** (or run `xattr -cr "/Applications/Watch Together.app"`).
> - **Windows:** Click **More info → Run anyway** on the SmartScreen prompt.

**Updates.** Watch Together checks GitHub Releases at startup at most once every 12 hours. In **Preferences → Playback & Subtitles**, turn automatic checks off or check manually at any time. Downloads open in your browser.

## Start a watch party

1. Check your display name in **Preferences → Transfer & Watch Together**. It defaults to your OS account name.
2. Open a movie or series folder. Choose **Watch Together → Create room** and send the invite privately. It expires in ten minutes.
3. Guests paste the invite and choose **Join room**. Compare the joining ID privately before accepting each guest.
4. Open matching files or offer the movie through **Transfer**. Once everyone is ready, press **Space**.

In **Transfer**, choose **Choose episodes…** to send the next four episodes starting with the current one, or check individual episodes. **Send next episode** on the Up Next card offers just that episode without interrupting playback.

For editing, open **Tools → Track & Mux Editor**. One-click FFmpeg setup is available in **Preferences → Tools**. You can also select an existing FFmpeg and ffprobe installation. FFmpeg downloads only on request and is separate from the installers.

See the [user guide](GUIDE.md) for transfer recovery, subtitle timing, batch editing and shared queues.

## Networking and privacy

No account or central watch-party server is required. Iroh helps peers find each other and attempts a direct connection using NAT hole punching. Peers may learn each other’s IP addresses. Invites contain a secret and network candidates. Keep them out of screenshots and issue reports.

File transfers get a **2.75-second grace period** for a direct path. If that fails, both peers must allow encrypted relay fallback. Direct attempts continue while the prompt is open. A successful connection closes the prompt automatically. **Direct** and **Relay** show the active file path, which can differ from the room control path.

A relay forwards encrypted traffic and can observe connection metadata. It may be slower than a direct link. **Always allow** saves your preference (`AutoAllowRelayTransfers`, off by default). Reconnecting clears one-time approvals. Room members exchange display names and media details such as titles, timing and fingerprints. You choose which files to send.

> **VPN tip (Windows):** If you use VPN split tunneling, exclude both `WatchTogether.Desktop.exe` and `peer\node.exe` so direct peer connections bypass the tunnel. Alternatively, forward a UDP port in your VPN client (e.g. Proton VPN P2P) and enter it under **Preferences → Network → Host UDP port**.

## Keyboard shortcuts

| Action | Windows | macOS |
| --- | --- | --- |
| Open movie / folder | Ctrl+O / Ctrl+Shift+O | ⌘O / ⇧⌘O |
| Play or pause | Space | Space |
| Seek 10 seconds | ← / → | ← / → |
| Add subtitles | Ctrl+L | ⌘L |
| Track & Mux Editor | Ctrl+M | ⇧⌘M |
| Minimal interface | Ctrl+H | ⇧⌘H |
| Fullscreen | F or F11 | F or ⌃⌘F |
| Search commands | Ctrl+K | ⌘K |
| Preferences | Ctrl+, | ⌘, |
| Quit | Alt+F4 | ⌘Q |

## Building from source

Use the .NET 10 SDK, Node.js 24 and stable Rust. Run from the repository root. Packages and checksums go into `artifacts/`. Move previous Windows outputs aside before rebuilding the same version.

**Windows x64** requires PowerShell, MSVC x64 build tools with the x64 CRT redistributable files, the Rust MSVC toolchain and Inno Setup 6.

```powershell
./packaging/Build-Windows.ps1 -Version 5.0.1 -RequireInstaller
```

**Apple Silicon** requires Xcode command line tools and arm64 builds of .NET and Node.js.

```sh
rustup target add aarch64-apple-darwin
./packaging/Build-Mac.sh --version 5.0.1
```

| Directory | Purpose |
| --- | --- |
| [src/WatchTogether.Desktop](src/WatchTogether.Desktop) | Avalonia UI, LibVLC playback and room controls |
| [native/peer](native/peer) | Node.js peer process, Iroh networking and transfers |
| [subbs-core](subbs-core) | Rust media inspection and muxing helper |
| [packaging](packaging) | Platform builds, installer definitions and notices |
| [tests](tests) | Transport, playback, editor and room checks |

See [architecture](ARCHITECTURE.md) and [smoke tests](tests/README.md). Manual runs of the [release workflow](.github/workflows/release.yml) build and test both platforms. Version tag pushes also publish verified packages.

## License

Watch Together uses the [MIT License](LICENSE). Bundled components retain their [third-party licenses](THIRD_PARTY_LICENSES.md).
