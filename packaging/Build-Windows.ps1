[CmdletBinding()]
param(
    [ValidatePattern('^[0-9][0-9A-Za-z.-]*[0-9A-Za-z]$|^[0-9]$')]
    [string]$Version = '4.8.0',
    [switch]$SkipRestore,
    [switch]$SkipSubbsBuild
)

$ErrorActionPreference = 'Stop'

function Invoke-BuildStep {
    param([string]$Command, [string[]]$Arguments)

    & $Command @Arguments
    if ($LASTEXITCODE -ne 0) {
        throw "$Command failed with exit code $LASTEXITCODE. Arguments: $($Arguments -join ' ')"
    }
}

$repoRoot = Split-Path -Parent $PSScriptRoot
$artifacts = Join-Path $repoRoot 'artifacts'
$bundleName = "WatchTogether-$Version-win-x64"
$zipName = "$bundleName.zip"
$zipPath = Join-Path $artifacts $zipName
$checksumPath = "$zipPath.sha256"
$portablePath = Join-Path $artifacts $bundleName
foreach ($path in @($zipPath, $checksumPath, $portablePath)) {
    if (Test-Path -LiteralPath $path) {
        throw "Release output already exists: $path"
    }
}

$dotnet = Join-Path $repoRoot '.dotnet/dotnet.exe'
if (-not (Test-Path -LiteralPath $dotnet -PathType Leaf)) {
    $dotnet = (Get-Command dotnet.exe -CommandType Application | Select-Object -First 1).Source
}
$node = (Get-Command node.exe -CommandType Application | Select-Object -First 1).Source
if ((& $node -p 'process.platform + process.arch') -ne 'win32x64' -or $LASTEXITCODE -ne 0) {
    throw 'Install the Windows x64 build of Node.js 24 to stage the bundled peer runtime.'
}

$workDirectory = Join-Path $artifacts ('.windows-release-' + [Guid]::NewGuid().ToString('N'))
$publishDirectory = Join-Path $workDirectory 'player'
$pendingZip = Join-Path $workDirectory $zipName
$pendingChecksum = "$pendingZip.sha256"
New-Item -ItemType Directory -Path $publishDirectory | Out-Null

Push-Location -LiteralPath $repoRoot
try {
    if (-not $SkipRestore) {
        Invoke-BuildStep $dotnet @('restore', 'WatchTogether.slnx', '-r', 'win-x64', '-p:SelfContained=true', '--locked-mode')
        $npm = (Get-Command npm.cmd -CommandType Application | Select-Object -First 1).Source
        Invoke-BuildStep $npm @('ci', '--prefix', 'native/peer', '--ignore-scripts')
    }

    if (-not $SkipSubbsBuild) { & (Join-Path $PSScriptRoot 'Build-SubbsCore.ps1') }
    if (-not (Test-Path -LiteralPath 'bin/subbs-core.exe' -PathType Leaf)) {
        throw 'Run packaging/Build-SubbsCore.ps1 once before using -SkipSubbsBuild.'
    }
    Invoke-BuildStep $dotnet @('publish', 'src/WatchTogether.Desktop', '-c', 'Release', '-r', 'win-x64', '--self-contained', 'true', "-p:Version=$Version", '--no-restore', '-o', $publishDirectory)
    Invoke-BuildStep $node @('packaging/stage-peer.cjs', $publishDirectory)
    Copy-Item -LiteralPath 'README.md', 'THIRD_PARTY_NOTICES.md', 'packaging/licenses' -Destination $publishDirectory -Recurse

    Copy-Item 'subbs-core/LICENSE' (Join-Path $publishDirectory 'licenses/Subbs-LICENSE.txt')
    Copy-Item 'subbs-core/UPSTREAM.md' (Join-Path $publishDirectory 'licenses/Subbs-UPSTREAM.md')
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    [IO.Compression.ZipFile]::CreateFromDirectory($publishDirectory, $pendingZip, [IO.Compression.CompressionLevel]::Fastest, $false)
    $archive = [IO.Compression.ZipFile]::OpenRead($pendingZip)
    try {
        $entries = @{}
        foreach ($entry in $archive.Entries) {
            $entries[$entry.FullName.Replace('\', '/')] = $entry.Length
        }
        $requiredFiles = @(
            'WatchTogether.Desktop.exe'
            'bin/subbs-core.exe'
            'licenses/Subbs-LICENSE.txt'
            'licenses/Subbs-UPSTREAM.md'
            'libvlc/win-x64/libvlc.dll'
            'libvlc/win-x64/libvlccore.dll'
            'libvlc/win-x64/plugins/access/libfilesystem_plugin.dll'
            'peer/node.exe'
            'peer/peer.cjs'
            'peer/bulk.cjs'
            'peer/scheduler.cjs'
            'peer/storage.cjs'
            'peer/preview.cjs'
            'peer/season.cjs'
            'peer/node_modules/@number0/iroh/index.js'
            'peer/node_modules/@number0/iroh/package.json'
            'peer/node_modules/@number0/iroh-win32-x64-msvc/iroh.win32-x64-msvc.node'
            'peer/node_modules/@number0/iroh-win32-x64-msvc/package.json'
            'README.md'
            'THIRD_PARTY_NOTICES.md'
            'licenses/Dotnet-LICENSE.txt'
            'licenses/Dotnet-NOTICES.txt'
            'licenses/Node-LICENSE.txt'
        )
        foreach ($file in $requiredFiles) {
            if ($entries[$file] -le 0) {
                throw "Release archive is missing a nonempty $file."
            }
        }
    } finally {
        $archive.Dispose()
    }

    $hash = (Get-FileHash -LiteralPath $pendingZip -Algorithm SHA256).Hash.ToLowerInvariant()
    Set-Content -LiteralPath $pendingChecksum -Value "$hash  $zipName" -Encoding ASCII
    [IO.Directory]::Move($publishDirectory, $portablePath)
    [IO.File]::Move($pendingZip, $zipPath)
    [IO.File]::Move($pendingChecksum, $checksumPath)
    Write-Output $zipPath, $checksumPath
} finally {
    Pop-Location
    $resolvedWorkDirectory = (Resolve-Path -LiteralPath $workDirectory).ProviderPath
    $resolvedArtifacts = (Resolve-Path -LiteralPath $artifacts).ProviderPath
    if ([IO.Path]::GetDirectoryName($resolvedWorkDirectory) -eq $resolvedArtifacts -and
        [IO.Path]::GetFileName($resolvedWorkDirectory) -like '.windows-release-*') {
        Remove-Item -LiteralPath $resolvedWorkDirectory -Recurse -Force
    }
}
