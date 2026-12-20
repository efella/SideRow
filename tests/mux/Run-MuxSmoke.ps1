param([switch]$Regressions,[switch]$OnlyDesktop)
$ErrorActionPreference='Stop'
Push-Location (Split-Path -Parent (Split-Path -Parent $PSScriptRoot))
try {
    $dotnet = if (Test-Path .dotnet/dotnet.exe) { (Resolve-Path .dotnet/dotnet.exe).Path } else { 'dotnet.exe' }
    if (!$OnlyDesktop) {
        & $dotnet run --project tests/mux
        if ($LASTEXITCODE) {throw 'Mux checks failed'}
    }
    $builds=@('EmbedTest')
    if ($Regressions) { $builds+=@('SmokeTest','RoomTest','SeasonTest','EarlyTest') }
    foreach ($build in $builds) {
        & $dotnet publish src/WatchTogether.Desktop -c Release -r win-x64 --self-contained true --no-restore "-p:$build=true" -o "artifacts/$build"
        if ($LASTEXITCODE) {throw "Could not publish $build"}
        node packaging/stage-peer.cjs "artifacts/$build"
        if ($LASTEXITCODE) {throw "Could not stage $build"}
        if ($build -eq 'SmokeTest') {
            $p=Start-Process "artifacts/$build/WatchTogether.Desktop.exe" -WindowStyle Hidden -PassThru
            if (!$p.WaitForExit(150000)) {Stop-Process -InputObject $p;throw 'Playback timeout'}
            Get-Content artifacts/smoke.log -Tail 10
            if ($p.ExitCode -ne 0) {throw "Playback exited with $($p.ExitCode)"}
            if ((Get-Content artifacts/smoke.log -Tail 1) -notmatch 'PASS') {throw 'Playback failed'}
        } else {
            & ./tests/Run-RoomSmoke.ps1 -Embed:($build -eq 'EmbedTest') -Season:($build -eq 'SeasonTest') -EarlySeason:($build -eq 'EarlyTest') -Fixture $(if ($build -eq 'EarlyTest') {'early.mp4'} else {'sample'})
            if ($LASTEXITCODE) {throw "$build failed"}
        }
    }
} finally { Pop-Location }
