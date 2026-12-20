$ErrorActionPreference = 'Stop'

$ffmpeg = (Get-Command ffmpeg -CommandType Application | Select-Object -First 1).Source
$fixtureDir = Join-Path $PSScriptRoot 'fixtures'
New-Item -ItemType Directory -Path $fixtureDir -Force | Out-Null

$mp4 = Join-Path $fixtureDir 'early.mp4'
$mkv = Join-Path $fixtureDir 'early.mkv'
$tailMp4 = Join-Path $fixtureDir 'early-tail.mp4'
$commonArgs = @('-hide_banner', '-loglevel', 'error', '-nostdin', '-y')

# CBR filler keeps byte offsets representative of playback time in range tests.
$encodeArgs = @(
    '-f', 'lavfi', '-i', 'testsrc2=size=640x360:rate=30:duration=120'
    '-f', 'lavfi', '-i', 'sine=frequency=440:sample_rate=48000:duration=120'
    '-map', '0:v:0', '-map', '1:a:0'
    '-c:v', 'libx264', '-preset', 'veryfast', '-pix_fmt', 'yuv420p'
    '-g', '30', '-sc_threshold', '0'
    '-b:v', '2400k', '-minrate', '2400k', '-maxrate', '2400k', '-bufsize', '2400k'
    '-x264-params', 'nal-hrd=cbr'
    '-c:a', 'aac', '-b:a', '96k'
    '-movflags', '+faststart', $mp4
)
& $ffmpeg @commonArgs @encodeArgs
if ($LASTEXITCODE -ne 0) { throw "ffmpeg failed to create early.mp4 (exit code $LASTEXITCODE)." }

& $ffmpeg @commonArgs -i $mp4 -map 0 -c copy $mkv
if ($LASTEXITCODE -ne 0) { throw "ffmpeg failed to create early.mkv (exit code $LASTEXITCODE)." }

# The default MP4 muxer writes the moov atom after the media data.
& $ffmpeg @commonArgs -i $mp4 -map 0 -c copy $tailMp4
if ($LASTEXITCODE -ne 0) { throw "ffmpeg failed to create early-tail.mp4 (exit code $LASTEXITCODE)." }

Write-Output "Early playback fixtures generated in $fixtureDir"
