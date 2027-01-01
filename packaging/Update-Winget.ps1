[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [ValidatePattern('^[0-9]+\.[0-9]+\.[0-9]+$')]
    [string]$Version,

    [ValidatePattern('^[0-9a-fA-F]{64}$')]
    [string]$Sha256,

    [string]$InstallerPath,

    [string]$OutputDir
)

$ErrorActionPreference = 'Stop'

$repoRoot = Split-Path -Parent $PSScriptRoot
if ([string]::IsNullOrWhiteSpace($OutputDir)) {
    $OutputDir = Join-Path $PSScriptRoot "winget\manifests\e\efella\SideRow\$Version"
}

if ([string]::IsNullOrWhiteSpace($Sha256)) {
    if ([string]::IsNullOrWhiteSpace($InstallerPath)) {
        $InstallerPath = Join-Path $repoRoot "artifacts\SideRow-$Version-win-x64-Setup.exe"
    }
    if (-not (Test-Path -LiteralPath $InstallerPath -PathType Leaf)) {
        throw "Installer not found at '$InstallerPath'. Provide -Sha256 or a valid -InstallerPath."
    }
    $Sha256 = (Get-FileHash -LiteralPath $InstallerPath -Algorithm SHA256).Hash.ToUpperInvariant()
}
else {
    $Sha256 = $Sha256.ToUpperInvariant()
}

$installerUrl = "https://github.com/efella/SideRow/releases/download/v$Version/SideRow-$Version-win-x64-Setup.exe"
$releaseNotesUrl = "https://github.com/efella/SideRow/releases/tag/v$Version"
$productCode = '{F7A96478-B09F-4492-A636-06151F7A183F}_is1'

New-Item -ItemType Directory -Path $OutputDir -Force | Out-Null
$utf8NoBom = New-Object System.Text.UTF8Encoding($false)

function Write-Manifest {
    param([string]$FileName, [string]$Content)
    $normalized = $Content.Replace("`r`n", "`n").TrimStart("`n")
    $target = Join-Path $OutputDir $FileName
    [IO.File]::WriteAllText($target, $normalized, $utf8NoBom)
    Write-Output $target
}

$versionManifest = @"
# yaml-language-server: `$schema=https://aka.ms/winget-manifest.version.1.28.0.schema.json

PackageIdentifier: efella.SideRow
PackageVersion: $Version
DefaultLocale: en-US
ManifestType: version
ManifestVersion: 1.28.0
"@

$installerManifest = @"
# yaml-language-server: `$schema=https://aka.ms/winget-manifest.installer.1.28.0.schema.json

PackageIdentifier: efella.SideRow
PackageVersion: $Version
Platform:
- Windows.Desktop
MinimumOSVersion: 10.0.17763.0
InstallerType: inno
Scope: user
InstallModes:
- interactive
- silent
- silentWithProgress
UpgradeBehavior: install
ProductCode: '$productCode'
AppsAndFeaturesEntries:
- DisplayName: SideRow
  Publisher: efella
  ProductCode: '$productCode'
Installers:
- Architecture: x64
  InstallerUrl: $installerUrl
  InstallerSha256: $Sha256
ManifestType: installer
ManifestVersion: 1.28.0
"@

$localeManifest = @"
# yaml-language-server: `$schema=https://aka.ms/winget-manifest.defaultLocale.1.28.0.schema.json

PackageIdentifier: efella.SideRow
PackageVersion: $Version
PackageLocale: en-US
Publisher: efella
PublisherUrl: https://siderow.efella.dev
PublisherSupportUrl: https://github.com/efella/SideRow/issues
PrivacyUrl: https://siderow.efella.dev/privacy
Author: efella
PackageName: SideRow
PackageUrl: https://siderow.efella.dev
License: MIT
LicenseUrl: https://github.com/efella/SideRow/blob/main/LICENSE
Copyright: Copyright (c) efella
ShortDescription: Direct P2P desktop video player for synced rooms, file transfers, and dual subtitles.
Description: |-
  SideRow is an MIT-licensed desktop video player for Windows, macOS, and Linux. It keeps local files and public video links aligned across peers over encrypted Iroh QUIC connections, with zero user accounts and zero central media server.

  Send movies, selected episodes, or full seasons directly in 4 MiB SHA-256 verified chunks with crash-safe resume, Early Start playback at 25%, live upload pacing caps, and FFmpeg proxy encoding. Online rooms use hourly-rotated 12-character Mainline DHT codes with SR1- fallback invites and host-enforced join defenses. SideRow also includes LibVLC native decoding, dual subtitles with RTL detection, a bundled Rust subbs-core Track & Mux Editor, opt-in OpenSubtitles and DeepL or Ollama translation, on-demand yt-dlp, and 20 UI languages.

  Source repository: https://github.com/efella/SideRow
  Support contact: siderow@efella.dev
Moniker: siderow
Tags:
- video-player
- p2p
- iroh
- quic
- watch-together
- watch-party
- libvlc
- subtitles
- dual-subtitles
- dht
- open-source
ReleaseNotesUrl: $releaseNotesUrl
ManifestType: defaultLocale
ManifestVersion: 1.28.0
"@

Write-Manifest -FileName 'efella.SideRow.yaml' -Content $versionManifest
Write-Manifest -FileName 'efella.SideRow.installer.yaml' -Content $installerManifest
Write-Manifest -FileName 'efella.SideRow.locale.en-US.yaml' -Content $localeManifest
