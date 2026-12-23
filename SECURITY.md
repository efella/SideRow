# WatchTogether security policy

| Version | Security fixes |
| --- | --- |
| 5.x | Supported |
| < 5.0 | Unsupported |

Use the latest [5.x release](https://github.com/efella/WatchTogether/releases/latest) on every computer in the room.

## Report a vulnerability privately

[Open a private vulnerability report](https://github.com/efella/WatchTogether/security/advisories/new) using GitHub Private Vulnerability Reporting. Keep vulnerabilities out of public issues and pull requests.

Include the app version, OS and architecture, steps to reproduce, and likely impact. For room or transfer bugs, note the host and guest roles and whether the connection was Direct or Relay. Remove secrets and personal paths from logs and screenshots.

## Protect room access

Live `WT1-` and compact `WT2-` invites contain room keys (and for `WT1-`, peer endpoints), so share them privately with intended guests only and redact the entire token before posting logs, screenshots, or recordings. Verify joining IDs over a separate channel before admitting guests.

When **Allow Discord room invites** is enabled, Discord publishes a compact `WT2-` invite secret while you host. Direct peer-to-peer connections can reveal your IP address to accepted peers, so avoid sharing invites in public servers.

Direct subtitle sharing (`subOnly`) accepts only `.srt`, `.ass`, `.ssa`, and `.vtt` files up to 25 MiB. Incoming filenames are sanitized to strip traversal segments, control characters, and bidi overrides, and files are written exclusively inside the app's managed subtitle directory.

## Verify downloads

Windows releases are currently unsigned, and macOS builds use ad hoc signing by default. Before opening an installer or archive, compare its full SHA-256 digest with the entry for that exact filename on the release page. Version 5.3.0 publishes a combined `SHA256SUMS` file; for releases that ship individual `.sha256` files, use the matching file instead.

- Windows PowerShell: `Get-FileHash -Algorithm SHA256 .\WatchTogether-5.3.0-win-x64.zip`
- macOS Terminal: `shasum -a 256 WatchTogether-5.3.0-macos-arm64.zip`

Substitute your downloaded filename, and do not run the file if the digest differs.
