[CmdletBinding()]
param(
    [ValidatePattern('^[0-9]+\.[0-9]+\.[0-9]+(\.[0-9]+)?$')]
    [string]$Version = '1.1.0',
    [string]$PublishDir,
    [string]$OutputDir = 'artifacts',
    [string]$IdentityName,
    [string]$Publisher,
    [string]$PublisherDisplayName,
    [switch]$SelfSign
)

$ErrorActionPreference = 'Stop'

function Resolve-Fallback {
    param([string]$Value, [string]$EnvName, [string]$Default)
    if ($Value) { return $Value }
    $fromEnv = [Environment]::GetEnvironmentVariable($EnvName)
    if ($fromEnv) { return $fromEnv }
    return $Default
}

function Find-WindowsKitTool {
    param([string]$ToolName)
    $kitsRoot = 'C:\Program Files (x86)\Windows Kits\10\bin'
    if (-not (Test-Path -LiteralPath $kitsRoot -PathType Container)) {
        throw "Windows 10/11 SDK not found at $kitsRoot."
    }
    $found = Get-ChildItem -LiteralPath $kitsRoot -Directory |
        Where-Object { $_.Name -match '^\d+\.\d+\.\d+\.\d+$' } |
        Sort-Object { [version]$_.Name } -Descending |
        ForEach-Object { Join-Path $_.FullName "x64\$ToolName" } |
        Where-Object { Test-Path -LiteralPath $_ -PathType Leaf } |
        Select-Object -First 1
    if (-not $found) {
        throw "$ToolName not found under $kitsRoot\*\x64."
    }
    return $found
}

$repoRoot = Split-Path -Parent $PSScriptRoot
if (-not $PublishDir) {
    $PublishDir = Join-Path $repoRoot "artifacts\SideRow-$Version-win-x64"
}
$resolvedPublish = (Resolve-Path -LiteralPath $PublishDir).Path
$resolvedOutput = if ([IO.Path]::IsPathRooted($OutputDir)) { $OutputDir } else { Join-Path $repoRoot $OutputDir }
New-Item -ItemType Directory -Path $resolvedOutput -Force | Out-Null

foreach ($required in @('SideRow.Desktop.exe', 'libvlc', 'siderow_peer.dll', 'bin\subbs-core.exe')) {
    $candidate = Join-Path $resolvedPublish $required
    if (-not (Test-Path -LiteralPath $candidate)) {
        throw "Required publish payload missing: $candidate"
    }
}

$IdentityName = Resolve-Fallback $IdentityName 'MSIX_IDENTITY_NAME' 'SideRow.Desktop.LocalDev'
$Publisher = Resolve-Fallback $Publisher 'MSIX_PUBLISHER' 'CN=SideRowLocalDev'
$PublisherDisplayName = Resolve-Fallback $PublisherDisplayName 'MSIX_PUBLISHER_DISPLAY_NAME' 'SideRow'

$msixVersion = if ($Version -match '^\d+\.\d+\.\d+$') { "$Version.0" } else { $Version }

$manifestTemplate = Join-Path $PSScriptRoot 'AppxManifest.template.xml'
$assetsDir = Join-Path $PSScriptRoot 'msix-assets'
if (-not (Test-Path -LiteralPath $manifestTemplate -PathType Leaf)) {
    throw "Missing manifest template: $manifestTemplate"
}
if (-not (Test-Path -LiteralPath $assetsDir -PathType Container)) {
    throw "Missing MSIX assets directory: $assetsDir"
}

$makeAppx = Find-WindowsKitTool 'MakeAppx.exe'
$signtool = Join-Path (Split-Path -Parent $makeAppx) 'signtool.exe'

$msixName = "SideRow-$Version-win-x64.msix"
$msixPath = Join-Path $resolvedOutput $msixName
$shaPath = "$msixPath.sha256"

$stageDir = Join-Path ([IO.Path]::GetTempPath()) ('siderow-msix-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $stageDir -Force | Out-Null

try {
    Copy-Item -Path (Join-Path $resolvedPublish '*') -Destination $stageDir -Recurse -Force
    $stageAssets = Join-Path $stageDir 'Assets'
    New-Item -ItemType Directory -Path $stageAssets -Force | Out-Null
    Copy-Item -Path (Join-Path $assetsDir '*.png') -Destination $stageAssets -Force

    $manifest = Get-Content -LiteralPath $manifestTemplate -Raw -Encoding UTF8
    $manifest = $manifest.Replace('{{IDENTITY_NAME}}', [System.Security.SecurityElement]::Escape($IdentityName))
    $manifest = $manifest.Replace('{{PUBLISHER}}', [System.Security.SecurityElement]::Escape($Publisher))
    $manifest = $manifest.Replace('{{VERSION}}', [System.Security.SecurityElement]::Escape($msixVersion))
    $manifest = $manifest.Replace('{{PUBLISHER_DISPLAY_NAME}}', [System.Security.SecurityElement]::Escape($PublisherDisplayName))
    [IO.File]::WriteAllText((Join-Path $stageDir 'AppxManifest.xml'), $manifest, (New-Object System.Text.UTF8Encoding($false)))

    & $makeAppx pack /d $stageDir /p $msixPath /o /nv
    if ($LASTEXITCODE -ne 0) {
        throw "MakeAppx.exe failed with exit code $LASTEXITCODE"
    }

    if ($SelfSign) {
        if (-not (Test-Path -LiteralPath $signtool -PathType Leaf)) {
            throw "signtool.exe not found next to MakeAppx.exe at $signtool"
        }
        $cert = Get-ChildItem -Path 'Cert:\CurrentUser\My' |
            Where-Object {
                $_.Subject -eq $Publisher -and
                $_.NotAfter -gt (Get-Date).AddDays(1) -and
                $_.HasPrivateKey -and
                ($_.EnhancedKeyUsageList | Where-Object { $_.ObjectId -eq '1.3.6.1.5.5.7.3.3' })
            } |
            Sort-Object NotAfter -Descending |
            Select-Object -First 1
        if (-not $cert) {
            $cert = New-SelfSignedCertificate `
                -Type Custom `
                -Subject $Publisher `
                -KeyUsage DigitalSignature `
                -FriendlyName 'SideRow Local Dev MSIX' `
                -CertStoreLocation 'Cert:\CurrentUser\My' `
                -TextExtension @('2.5.29.37={text}1.3.6.1.5.5.7.3.3', '2.5.29.19={text}')
        }
        & $signtool sign /fd SHA256 /sha1 $cert.Thumbprint $msixPath
        if ($LASTEXITCODE -ne 0) {
            throw "signtool.exe failed with exit code $LASTEXITCODE"
        }
    }

    $hash = (Get-FileHash -LiteralPath $msixPath -Algorithm SHA256).Hash.ToLowerInvariant()
    Set-Content -LiteralPath $shaPath -Value "$hash  $msixName" -Encoding ASCII
    Write-Output $msixPath, $shaPath
} finally {
    if (Test-Path -LiteralPath $stageDir) {
        Remove-Item -LiteralPath $stageDir -Recurse -Force
    }
}
