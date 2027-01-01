# SideRow security policy

| Version | Security fixes |
| --- | --- |
| 1.x | Supported |

Run the latest [1.x release](https://github.com/efella/SideRow/releases/latest) on every device in the room.

## Report a vulnerability privately

Submit reports through [GitHub Private Vulnerability Reporting](https://github.com/efella/SideRow/security/advisories/new) or email `siderow@efella.dev`. Do not open public issues or pull requests for security vulnerabilities.

Include:

- SideRow version, OS, and architecture
- Install type (GitHub Installer, GitHub Portable, macOS DMG/ZIP, Homebrew, or Linux AppImage)
- Steps to reproduce and expected impact
- For room or transfer issues: host/guest role and whether the path was Direct or Relay

Strip room codes, `SR1-` invite codes, tokens, and personal file paths from logs and screenshots before sending.

## Protocol and invite security

- **Room control (`siderow/1`):** Uses ephemeral Iroh endpoint keys over encrypted, authenticated QUIC streams. Guests prove possession of the room secret with an HMAC challenge before entering either the waiting room (`knockToJoin`) or the session.
- **Short 12-char DHT room codes (`XXXX-XXXX-XXXX`):** Online rooms derive an hourly Ed25519 keypair and AES-256-GCM key using scrypt (`N=32768`, `r=8`, `p=1`) with salt `siderow:dht:v1:<utcHourBucket>`. The host publishes the encrypted endpoint payload as a signed BEP 44 mutable item, re-announces every 45 minutes, and pre-publishes the next hour bucket 5 minutes before rollover. Guests verify the Ed25519 signature and GCM authentication tag before dialing Iroh.
- **Host-enforced security controls:** All join protections run on the host, so modified clients cannot bypass them:
  - Per-peer ban for the room session after 3 failed room-secret proofs.
  - Global anti-Sybil circuit breaker that pauses new unauthenticated joins for 120 seconds after 8 failed handshakes from unknown peers in a 60-second window, without disturbing connected peers.
  - 1-click **Lock room** drops all new incoming handshakes immediately.
  - **Approve before joining** (off by default) isolates valid-code callers in a `pending` queue (capped at 10, 60 s timeout) and sends zero playlist, chat, file offer, or playback data until accepted.
  - **Rotate code** generates a fresh 12-char code and room secret, updates the DHT record, and keeps existing sessions connected. The old code stops working for anyone new. Guests already admitted can still reconnect from the same session, so kick anyone who should not come back.
- **File and subtitle transfer (`siderow/files/1`):** Uses a separate encrypted QUIC connection with ephemeral peer IDs pinned over `siderow/1`. Relay fallback is disabled unless both peers agree to allow it. Every 4 MiB chunk and every completed file is verified with SHA-256.
- **`SR1-` invite codes:** Full JSON `SR1-` invites (up to 2048 chars) and compact binary `SR1-` invites (up to 128 chars, used in Discord `secrets.join`) carry room keys. Share them only with people you intend to admit, and redact the entire token from screenshots, issues, or recordings.
- **Early Start loopback preview server:** During partial playback, `preview.rs` in the room engine binds a read-only HTTP server to `127.0.0.1` on an ephemeral port. It accepts only `GET` and `HEAD`, validates an exact `Host` header, requires a per-movie random token in the path, and serves only verified byte ranges.
- **Direct subtitle sharing:** Accepts only `.srt`, `.ass`, `.ssa`, and `.vtt` files up to 25 MiB. Incoming filenames are stripped of traversal segments, control characters, and bidi overrides, and written inside the app's managed subtitle directory.
- **IP exposure:** Direct P2P connections reveal your IP address to accepted peers in the room. Avoid posting `SR1-` invites in public servers or channels.
- **Asking first:** An invite accepted in Discord, and a web address that someone else in the room opens, connect to nothing until you click in SideRow's own window. The keyboard can't accept the question, and the button works only after the question has been on screen for 0.6 seconds. For a web address, the window shows the site's real host name, its `xn--` form if the name has other letters than plain Latin ones, and the full address. SideRow remembers the answer per site until you leave the room. This covers the address itself. A page or a redirect can still lead to other servers.

## Verify GitHub Release downloads

Windows GitHub builds are currently unsigned, and macOS builds use ad hoc signing by default. Before running an installer or archive, verify its SHA-256 digest against `SHA256SUMS` on the [v1.1.0 release page](https://github.com/efella/SideRow/releases/tag/v1.1.0).

```powershell
# Windows PowerShell
Get-FileHash -Algorithm SHA256 .\SideRow-1.1.0-win-x64-Setup.exe
Get-FileHash -Algorithm SHA256 .\SideRow-1.1.0-win-x64.zip
```

```sh
# macOS Terminal
shasum -a 256 SideRow-1.1.0-macos-arm64.dmg
shasum -a 256 SideRow-1.1.0-macos-arm64.zip
```

```sh
# Linux
sha256sum SideRow-1.1.0-linux-x64.AppImage
```

Do not run any file whose digest does not match `SHA256SUMS`.

On Windows, the [Microsoft Store version](https://apps.microsoft.com/detail/9NJG9SM37NQ9) is signed by Microsoft, installs without a SmartScreen warning and updates automatically.
