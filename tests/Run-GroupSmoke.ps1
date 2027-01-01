# -Sites: the host opens web addresses, and one person says no.
param([switch]$Sites)
$ErrorActionPreference='Stop'
$env:WT_TEST_SITES = if ($Sites) { '1' } else { '' }
$env:WT_TEST_DIR=(New-Item -ItemType Directory -Path "artifacts/group-ui-$([guid]::NewGuid())").FullName
$extension = if ($IsMacOS) { '' } else { '.exe' }
$launch = @{ PassThru = $true; WorkingDirectory = $PWD.Path }
if (!$IsMacOS) { $launch.WindowStyle = 'Hidden' }
$app=(Resolve-Path "artifacts/GroupTest/SideRow.Desktop$extension").Path
if ($Sites) {
    # Different lengths, so nobody has the right video by accident.
    $films = @{ first = 30; other = 40; again = 50; last = 60 }
    foreach ($film in $films.Keys) {
        & ffmpeg -hide_banner -loglevel error -nostdin -y -i tests/fixtures/early.mp4 -t $films[$film] -c copy -movflags +faststart "$env:WT_TEST_DIR/$film.mp4"
        if ($LASTEXITCODE) { throw "ffmpeg failed to create $film.mp4" }
    }
}
$names='Host','Alex','Kai','Derya'
$processes=foreach($name in $names) {Start-Process $app -ArgumentList $name @launch}
foreach($p in $processes) {
    if(!$p.WaitForExit($(if ($Sites) { 150000 } else { 70000 }))) {Stop-Process -InputObject $p}
}
foreach($name in $names) {
    $log=Get-Content "$env:WT_TEST_DIR/$name.log"
    $name
    $log
    if($log[-1] -notmatch 'PASS') {$failed=$true}
}
if($failed) {throw 'Group playback failed'}
