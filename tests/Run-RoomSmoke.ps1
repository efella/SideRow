param(
    [ValidateSet('sample','early.mov','early.mp4','early.mkv','early-tail.mp4','early-mid.mkv')] [string]$Fixture='sample',
    [switch]$Embed,
    [switch]$Season,
    [switch]$EarlySeason
)
$ErrorActionPreference = 'Stop'
$env:WT_TEST_DIR = (New-Item -ItemType Directory -Path "artifacts/room-$([guid]::NewGuid())").FullName
if ($Fixture -eq 'early.mov' -and !(Test-Path -LiteralPath 'artifacts/early.mov')) {
    ffmpeg -v error -nostdin -n -i tests/fixtures/early.mp4 -map 0:v:0 -map 0:a:0 -c copy artifacts/early.mov
    if ($LASTEXITCODE) {throw 'Failed to prepare MOV fixture.'}
}
$env:WT_EARLY_FIXTURE = $Fixture
$env:WT_EARLY_SEASON = if ($EarlySeason) { "yes" } else { "no" }
$build = if ($Embed) { 'EmbedTest' } elseif ($Season) { 'SeasonTest' } elseif ($Fixture -eq 'sample') { 'RoomTest' } else { 'EarlyTest' }
$extension = if ($IsMacOS) { '' } else { '.exe' }
$launch = @{ PassThru = $true; WorkingDirectory = $PWD.Path }
if (!$IsMacOS) { $launch.WindowStyle = 'Hidden' }
$app = (Resolve-Path "artifacts/$build/SideRow.Desktop$extension").Path
$a = Start-Process $app -ArgumentList '--owner' @launch
$b = Start-Process $app -ArgumentList '--guest' @launch
foreach ($p in @($a,$b)) {
    if (-not $p.WaitForExit(90000)) { Stop-Process -InputObject $p; throw 'Timed out' }
}
foreach ($name in 'host','guest') {
    $log = Get-Content "$env:WT_TEST_DIR/$name.log"
    $log | Where-Object { $_ -notmatch 'sample ' }
    if ($log[-1] -cnotmatch '^(\d+\s+)?PASS$') { $failed = $true }
}
if ($failed) { throw 'Room playback failed' }
