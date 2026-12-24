# SideRow security policy

| Version | Security fixes |
| --- | --- |
| 1.x | Supported |

Run the latest [1.x release](https://github.com/efella/SideRow/releases/latest) on every device in the room.

## Report a vulnerability privately

Submit reports through [GitHub Private Vulnerability Reporting](https://github.com/efella/SideRow/security/advisories/new). Do not open public issues or pull requests for security vulnerabilities.

Include:

- SideRow version, OS, and architecture
- Install type (GitHub Installer, GitHub Portable, Microsoft Store, or macOS DMG/ZIP)
- Steps to reproduce and expected impact
- For room or transfer issues: host/guest role and whether the path was Direct or Relay

Strip `SR1-` invite codes, tokens, and personal file paths from logs and screenshots before sending.

## Protocol and invite security

- **Room control (`siderow/1`):** Uses ephemeral Iroh endpoint keys over encrypted, authenticated QUIC streams. Guests prove possession of the invite secret with an HMAC challenge, and the host approves each guest individually. Invites expire after 10 minutes (auto-renewed while hosting with Discord invites enabled).
- **File and subtitle transfer (`siderow/files/1`):** Uses a separate encrypted QUIC connection with ephemeral peer IDs pinned over `siderow/1`. Relay fallback is disabled unless both peers agree to allow it. Every 4 MiB chunk and every completed file is verified with SHA-256.
- **`SR1-` invite codes:** Full JSON `SR1-` invites (up to 2048 chars) and compact binary `SR1-` invites (up to 128 chars, used in Discord `secrets.join`) carry room keys. Share them only with people you intend to admit, and redact the entire token from screenshots, issues, or recordings.
- **Early Start loopback preview server:** During partial playback, `native/peer/preview.cjs` binds a read-only HTTP server to `127.0.0.1` on an ephemeral port. It accepts only `GET` and `HEAD`, validates an exact `Host` header, requires a per-movie random token in the path, and serves only verified byte ranges.
- **Direct subtitle sharing:** Accepts only `.srt`, `.ass`, `.ssa`, and `.vtt` files up to 25 MiB. Incoming filenames are stripped of traversal segments, control characters, and bidi overrides, and written inside the app's managed subtitle directory.
- **IP exposure:** Direct P2P connections reveal your IP address to accepted peers in the room. Avoid posting `SR1-` invites in public servers or channels.

## Verify GitHub Release downloads

Windows GitHub builds are currently unsigned, and macOS builds use ad hoc signing by default. Before running an installer or archive, verify its SHA-256 digest against `SHA256SUMS` on the [v1.0.0 release page](https://github.com/efella/SideRow/releases/tag/v1.0.0).

```powershell
# Windows PowerShell
Get-FileHash -Algorithm SHA256 .\SideRow-1.0.0-win-x64-Setup.exe
Get-FileHash -Algorithm SHA256 .\SideRow-1.0.0-win-x64.zip
```

```sh
# macOS Terminal
shasum -a 256 SideRow-1.0.0-macos-arm64.dmg
shasum -a 256 SideRow-1.0.0-macos-arm64.zip
```

Do not run any file whose digest does not match `SHA256SUMS`. Microsoft Store MSIX installs are signed and verified by Microsoft Store.
