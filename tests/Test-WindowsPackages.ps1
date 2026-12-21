param([Parameter(Mandatory)][string]$Version)
$ErrorActionPreference = 'Stop'
$base = "artifacts/WatchTogether-$Version-win-x64"
$work = Join-Path $env:RUNNER_TEMP 'runtime-test'
$install = Join-Path $work 'installed'
$portable = Join-Path $work 'portable'
New-Item -ItemType Directory $work | Out-Null
foreach ($file in "$base.zip","$base-Setup.exe") {
    if ((Get-FileHash $file).Hash -ne (Get-Content "$file.sha256").Split(' ')[0]) { throw "Bad checksum: $file" }
}
[IO.Compression.ZipFile]::ExtractToDirectory("$base.zip", $portable)
$setup = Start-Process "$base-Setup.exe" -ArgumentList "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /DIR=`"$install`"" -Wait -PassThru
if ($setup.ExitCode) { throw "Setup failed: $($setup.ExitCode)" }
Copy-Item "$PSScriptRoot/Test-WindowsRuntime.ps1","$PSScriptRoot/windows-runtime.cjs" -Destination $work
foreach ($dir in $portable,$install) {
    & powershell.exe -NoProfile -ExecutionPolicy Bypass -File "$work/Test-WindowsRuntime.ps1" -Root $dir
    if ($LASTEXITCODE) { throw "Desktop dependency check failed for $dir" }
}

# The hosted desktop includes build tools. Recheck the affected native helpers
# in a new Windows base image without network access or host tools.
foreach ($name in 'installed','portable') {
    docker run --rm --network none --volume "${work}:C:\audit:ro" mcr.microsoft.com/windows/servercore:ltsc2025 powershell.exe -NoProfile -ExecutionPolicy Bypass -File C:\audit\Test-WindowsRuntime.ps1 -Root "C:\audit\$name" -Headless
    if ($LASTEXITCODE) { throw "Offline Windows dependency check failed for $name" }
}
