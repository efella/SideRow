[CmdletBinding()]
param(
    [ValidatePattern('^[0-9][0-9A-Za-z.-]*[0-9A-Za-z]$|^[0-9]$')]
    [string]$Version = '5.0.1',
    [switch]$RequireInstaller,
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

function Find-InnoCompiler {
    $command = Get-Command ISCC.exe -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($command) { return $command.Source }
    foreach ($candidate in @(
        "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe"
        "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe"
    )) {
        if (Test-Path -LiteralPath $candidate -PathType Leaf) { return $candidate }
    }
}

# Use only the release CRT from the installed Visual Studio redistribution tree.
# libuv loads Iroh with LOAD_WITH_ALTERED_SEARCH_PATH, so its imports
# resolve beside the native addon. Subbs resolves imports beside its EXE.
$vswhere = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe"
$crt = & $vswhere -products '*' -prerelease -find 'VC\Redist\MSVC\*\x64\Microsoft.VC*.CRT\vcruntime140.dll' |
    ForEach-Object { Get-Item -LiteralPath $_ } |
    Sort-Object { $_.VersionInfo.FileVersionRaw } -Descending | Select-Object -First 1
if (!$crt) { throw 'Install the Visual Studio MSVC x64 redistributable files.' }
$signature = Get-AuthenticodeSignature -FilePath $crt.FullName
# Windows may report the catalog publisher instead of the embedded signer's common name.
Write-Host "CRT signature: $($signature.Status) $($signature.SignatureType) $($signature.SignerCertificate.Subject)"
if ($signature.Status -ne 'Valid' -or $signature.SignerCertificate.Subject -notmatch '(?:^|, )O=Microsoft Corporation(?:,|$)') {
    throw "Invalid Microsoft signature on $($crt.FullName)"
}
Write-Host "Bundling $($crt.FullName) ($($crt.VersionInfo.FileVersion))"

$iscc = Find-InnoCompiler
if (-not $iscc) {
    if ($RequireInstaller) { throw 'ISCC.exe not found. Install Inno Setup 6 or add its directory to PATH.' }
    Write-Warning 'ISCC.exe not found. Building only the portable ZIP.'
}

$repoRoot = Split-Path -Parent $PSScriptRoot
$artifacts = Join-Path $repoRoot 'artifacts'
$bundleName = "WatchTogether-$Version-win-x64"
$zipName = "$bundleName.zip"
$setupName = "$bundleName-Setup.exe"
$outputs = @($zipName)
if ($iscc) { $outputs += $setupName }
$portablePath = Join-Path $artifacts $bundleName
if (Test-Path -LiteralPath $portablePath) { throw "Release output already exists: $portablePath" }
foreach ($name in $outputs) {
    $path = Join-Path $artifacts $name
    if ((Test-Path -LiteralPath $path) -or (Test-Path -LiteralPath "$path.sha256")) {
        throw "Release output or checksum already exists: $path"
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
    foreach ($folder in 'bin','peer/node_modules/@number0/iroh-win32-x64-msvc') {
        Copy-Item -LiteralPath $crt.FullName -Destination (Join-Path $publishDirectory "$folder/vcruntime140.dll")
    }
    Copy-Item -LiteralPath 'README.md', 'LICENSE', 'THIRD_PARTY_LICENSES.md', 'packaging/licenses' -Destination $publishDirectory -Recurse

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
            'bin/vcruntime140.dll'
            'peer/node_modules/@number0/iroh-win32-x64-msvc/vcruntime140.dll'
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
            'LICENSE'
            'THIRD_PARTY_LICENSES.md'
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

    if ($iscc) {
        Invoke-BuildStep $iscc @('/Qp', "/DAppVersion=$Version", "/DPublishDir=$publishDirectory", "/O$workDirectory", (Join-Path $PSScriptRoot 'WatchTogether.iss'))
    }
    foreach ($name in $outputs) {
        $pending = Join-Path $workDirectory $name
        if ((Get-Item -LiteralPath $pending).Length -le 0) { throw "Empty release file: $name" }
        $hash = (Get-FileHash -LiteralPath $pending -Algorithm SHA256).Hash.ToLowerInvariant()
        Set-Content -LiteralPath "$pending.sha256" -Value "$hash  $name" -Encoding ASCII
    }
    [IO.Directory]::Move($publishDirectory, $portablePath)
    foreach ($name in $outputs) {
        $pending = Join-Path $workDirectory $name
        $path = Join-Path $artifacts $name
        [IO.File]::Move($pending, $path)
        [IO.File]::Move("$pending.sha256", "$path.sha256")
        Write-Output $path, "$path.sha256"
    }
} finally {
    Pop-Location
    $resolvedWorkDirectory = (Resolve-Path -LiteralPath $workDirectory).ProviderPath
    $resolvedArtifacts = (Resolve-Path -LiteralPath $artifacts).ProviderPath
    if ([IO.Path]::GetDirectoryName($resolvedWorkDirectory) -eq $resolvedArtifacts -and
        [IO.Path]::GetFileName($resolvedWorkDirectory) -like '.windows-release-*') {
        Remove-Item -LiteralPath $resolvedWorkDirectory -Recurse -Force
    }
}
