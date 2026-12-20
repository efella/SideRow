$ErrorActionPreference = 'Stop'

$ffmpeg = (Get-Command ffmpeg -CommandType Application | Select-Object -First 1).Source
$fixtureDir = Join-Path $PSScriptRoot 'fixtures'
New-Item -ItemType Directory -Path $fixtureDir -Force | Out-Null

$srt = Join-Path $fixtureDir 'sample.srt'
$ass = Join-Path $fixtureDir 'sample.ass'
$mkv = Join-Path $fixtureDir 'sample.mkv'
$mp4 = Join-Path $fixtureDir 'sample.mp4'

@'
1
00:00:01,000 --> 00:00:04,000
Playback fixture subtitle

2
00:00:06,000 --> 00:00:09,000
Second cue
'@ | Set-Content -LiteralPath $srt -Encoding ascii

@'
[Script Info]
ScriptType: v4.00+
PlayResX: 640
PlayResY: 360
ScaledBorderAndShadow: yes

[V4+ Styles]
Format: Name, Fontname, Fontsize, PrimaryColour, SecondaryColour, OutlineColour, BackColour, Bold, Italic, Underline, StrikeOut, ScaleX, ScaleY, Spacing, Angle, BorderStyle, Outline, Shadow, Alignment, MarginL, MarginR, MarginV, Encoding
Style: Fixture,Arial,28,&H0000FFFF,&H000000FF,&H00000000,&H80000000,-1,0,0,0,100,100,0,0,1,2,1,2,20,20,24,1

[Events]
Format: Layer, Start, End, Style, Name, MarginL, MarginR, MarginV, Effect, Text
Dialogue: 0,0:00:01.00,0:00:04.00,Fixture,,0,0,0,,Styled playback subtitle
Dialogue: 0,0:00:06.00,0:00:09.00,Fixture,,0,0,0,,{\i1}Second styled cue
'@ | Set-Content -LiteralPath $ass -Encoding ascii

$chapters = Join-Path $fixtureDir 'chapters.txt'
@'
;FFMETADATA1
[CHAPTER]
TIMEBASE=1/1000
START=0
END=5000
title=Opening
[CHAPTER]
TIMEBASE=1/1000
START=5000
END=10000
title=Finale
'@ | Set-Content -LiteralPath $chapters -Encoding ascii
$encodeArgs = @(
    '-hide_banner', '-loglevel', 'error', '-nostdin', '-y'
    '-f', 'lavfi', '-i', 'testsrc2=size=640x360:rate=30:duration=10'
    '-f', 'lavfi', '-i', 'sine=frequency=440:sample_rate=48000:duration=10'
    '-f', 'lavfi', '-i', 'sine=frequency=880:sample_rate=48000:duration=10'
    '-i', $srt
    '-i', $chapters, '-map_chapters', '4'
    '-map', '0:v:0', '-map', '1:a:0', '-map', '2:a:0', '-map', '3:s:0'
    '-c:v', 'libx264', '-pix_fmt', 'yuv420p', '-g', '30'
    '-c:a', 'aac', '-c:s', 'srt'
    '-metadata:s:a:0', 'language=eng', '-metadata:s:a:0', 'title=440 Hz tone'
    '-metadata:s:a:1', 'language=fra', '-metadata:s:a:1', 'title=880 Hz tone'
    '-metadata:s:s:0', 'language=eng'
    $mkv
)
& $ffmpeg @encodeArgs
if ($LASTEXITCODE -ne 0) { throw "ffmpeg failed to create sample.mkv (exit code $LASTEXITCODE)." }

& $ffmpeg -hide_banner -loglevel error -nostdin -y -i $mkv -map 0 -c copy -c:s mov_text -movflags +faststart $mp4
if ($LASTEXITCODE -ne 0) { throw "ffmpeg failed to create sample.mp4 (exit code $LASTEXITCODE)." }

Write-Output "Playback fixtures generated in $fixtureDir"
