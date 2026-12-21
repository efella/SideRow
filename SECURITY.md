# Watch Together security policy

| Version | Security fixes |
| --- | --- |
| 5.x | Supported |
| < 5.0 | Unsupported |

Use the latest [5.x release](https://github.com/efella/WatchTogether/releases/latest) on every computer in the room.

## Report a vulnerability privately

[Open a private vulnerability report](https://github.com/efella/WatchTogether/security/advisories/new) using GitHub Private Vulnerability Reporting. Keep vulnerabilities out of public issues and pull requests.

Include the app version, OS and architecture, steps to reproduce, and likely impact. For room or transfer bugs, note the host and guest roles and whether the connection was Direct or Relay. Remove secrets and personal paths from logs and screenshots.

## Protect room access

Live `WT1-` invites contain room keys and peer endpoints. Share them privately with intended guests only. Redact the entire token before posting logs, screenshots or recordings. Verify joining IDs privately before admitting guests.

## Verify downloads

Windows releases are currently unsigned. macOS builds use ad hoc signing by default. Before opening an installer or archive, compare its full SHA-256 digest with the entry for that exact filename on the release page. Version 5.1.0 publishes a combined `SHA256SUMS` file. For releases with individual `.sha256` files, use the matching file.

- Windows PowerShell — `Get-FileHash -Algorithm SHA256 .\WatchTogether-5.1.0-win-x64.zip`
- macOS Terminal — `shasum -a 256 WatchTogether-5.1.0-macos-arm64.zip`

Substitute your downloaded filename. If the digest differs, do not run the file.
