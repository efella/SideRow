$ErrorActionPreference='Stop'
$env:WT_TEST_DIR=(New-Item -ItemType Directory -Path "artifacts/group-ui-$([guid]::NewGuid())").FullName
$app=(Resolve-Path "artifacts/GroupTest/WatchTogether.Desktop.exe").Path
$names='Host','Alex','Kai','Derya'
$processes=foreach($name in $names) {Start-Process $app -ArgumentList $name -WindowStyle Hidden -PassThru}
foreach($p in $processes) {
    if(!$p.WaitForExit(70000)) {Stop-Process -InputObject $p}
}
foreach($name in $names) {
    $log=Get-Content "$env:WT_TEST_DIR/$name.log"
    $name
    $log
    if($log[-1] -notmatch 'PASS') {$failed=$true}
}
if($failed) {throw 'Group playback failed'}
