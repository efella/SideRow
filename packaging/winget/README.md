# winget Manifest Generation

Generate multi-file `winget` manifests for a SideRow release matching `packaging/SideRow.iss`:

```powershell
# Compute SHA-256 directly from the built installer
./packaging/Update-Winget.ps1 -Version 1.1.0 -InstallerPath artifacts/SideRow-1.1.0-win-x64-Setup.exe

# Or supply a known SHA-256 from SHA256SUMS
./packaging/Update-Winget.ps1 -Version 1.1.0 -Sha256 <64-hex-sha256>
```

By default, manifests are written to `packaging/winget/manifests/e/efella/SideRow/<version>/`:

- `efella.SideRow.yaml`
- `efella.SideRow.installer.yaml`
- `efella.SideRow.locale.en-US.yaml`

The release workflow runs this script in the `publish-winget` job, uploads the generated manifests as the `winget-manifests` artifact, and submits them with `wingetcreate` only when the `WINGET_TOKEN` repository secret is configured.
