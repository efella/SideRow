$ErrorActionPreference = 'Stop'

$ffmpeg = (Get-Command ffmpeg -CommandType Application | Select-Object -First 1).Source
$fixtureDir = Join-Path $PSScriptRoot 'fixtures'
New-Item -ItemType Directory -Path $fixtureDir -Force | Out-Null

$mp4 = Join-Path $fixtureDir 'early.mp4'
$mkv = Join-Path $fixtureDir 'early.mkv'
$tailMp4 = Join-Path $fixtureDir 'early-tail.mp4'
$midMkv = Join-Path $fixtureDir 'early-mid.mkv'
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

# The same MKV with 5 MiB of padding after its index, so the index is not in the last chunk.
# FFmpeg writes the Segment size as an 8-byte number, which then has to grow too.
function Read-VInt([System.IO.Stream]$Stream, [switch]$KeepMarker) {
    $first = $Stream.ReadByte()
    $length = 1
    for ($mask = 0x80; $mask -and !($first -band $mask); $mask = $mask -shr 1) { $length++ }
    if ($length -gt 8) { throw 'Not an EBML number.' }
    [long]$value = if ($KeepMarker) { $first } else { $first -band ($mask - 1) }
    for ($i = 1; $i -lt $length; $i++) { $value = $value * 256 + $Stream.ReadByte() }
    $value
}

# The top-level parts of an MKV Segment, by their ID.
function Get-MkvPart([string]$Path) {
    $stream = [System.IO.File]::OpenRead($Path)
    try {
        if ((Read-VInt $stream -KeepMarker) -ne 0x1A45DFA3) { throw "$Path is not an MKV file." }
        $headerSize = Read-VInt $stream
        $null = $stream.Seek($headerSize, 'Current')
        if ((Read-VInt $stream -KeepMarker) -ne 0x18538067) { throw "$Path has no Segment." }
        $sizeAt = $stream.Position
        $size = Read-VInt $stream
        [pscustomobject]@{ Id = 0x18538067; Start = $sizeAt - 4; SizeAt = $sizeAt; End = $stream.Position + $size }
        while ($stream.Position -lt $stream.Length) {
            $start = $stream.Position
            $id = Read-VInt $stream -KeepMarker
            $size = Read-VInt $stream
            $null = $stream.Seek($size, 'Current')
            [pscustomobject]@{ Id = $id; Start = $start; SizeAt = $start + 4; End = $stream.Position }
        }
    }
    finally { $stream.Dispose() }
}

# The top-level boxes of an MP4, by their name.
function Get-Mp4Part([string]$Path) {
    $stream = [System.IO.File]::OpenRead($Path)
    try {
        $header = [byte[]]::new(16)
        while ($stream.Position -lt $stream.Length) {
            $start = $stream.Position
            $null = $stream.Read($header, 0, 16)
            [long]$size = 0
            foreach ($i in 0..3) { $size = $size * 256 + $header[$i] }
            if ($size -eq 1) { $size = 0; foreach ($i in 8..15) { $size = $size * 256 + $header[$i] } }
            if ($size -lt 8) { throw "$Path has a box without a size." }
            [pscustomobject]@{ Id = [Text.Encoding]::ASCII.GetString($header, 4, 4); Start = $start; End = $start + $size }
            $null = $stream.Seek($start + $size, 'Begin')
        }
    }
    finally { $stream.Dispose() }
}

$segment = Get-MkvPart $mkv | Where-Object Id -eq 0x18538067
Copy-Item -LiteralPath $mkv -Destination $midMkv -Force
$stream = [System.IO.File]::Open($midMkv, 'Open', 'ReadWrite')
try {
    if ($segment.End -ne $stream.Length) { throw 'early.mkv does not end with its Segment.' }
    $null = $stream.Seek($segment.SizeAt, 'Begin')
    if ($stream.ReadByte() -ne 1) { throw 'The Segment size of early.mkv is not 8 bytes long.' }
    $padding = 5MB
    [long]$size = $segment.End - $segment.SizeAt - 8 + $padding
    $null = $stream.Seek($segment.SizeAt, 'Begin')
    $bytes = [BitConverter]::GetBytes($size)
    [Array]::Reverse($bytes)
    $bytes[0] = 1
    $stream.Write($bytes, 0, 8)
    $null = $stream.Seek(0, 'End')
    # An EBML Void element: one ID byte, eight size bytes, then zeros.
    $bytes = [BitConverter]::GetBytes([long]($padding - 9))
    [Array]::Reverse($bytes)
    $bytes[0] = 1
    $stream.WriteByte(0xEC)
    $stream.Write($bytes, 0, 8)
    $stream.Write([byte[]]::new($padding - 9), 0, $padding - 9)
}
finally { $stream.Dispose() }

# A different FFmpeg could put the index elsewhere, and the tests that use these files would then prove nothing.
# SideRow sends chunks of 4 MiB.
function Assert-Index([string]$Path, $Parts, $Id, [string]$Where) {
    $index = @($Parts | Where-Object Id -eq $Id)
    if ($index.Count -ne 1) { throw "$Path has $($index.Count) indexes instead of 1." }
    $first = [Math]::Floor($index[0].Start / 4MB)
    $last = [Math]::Floor(($index[0].End - 1) / 4MB)
    $end = [Math]::Floor(((Get-Item -LiteralPath $Path).Length - 1) / 4MB)
    $found = if ($last -eq 0) { 'first' } elseif ($first -eq $end) { 'last' } elseif ($first -gt 0 -and $last -lt $end) { 'middle' } else { 'several' }
    Write-Output "$(Split-Path $Path -Leaf): index at byte $($index[0].Start), chunk $first of 0 to $end"
    if ($found -ne $Where) { throw "The index of $Path is in the $found chunk instead of the $Where one." }
}
Assert-Index $mp4 (Get-Mp4Part $mp4) 'moov' 'first'
Assert-Index $tailMp4 (Get-Mp4Part $tailMp4) 'moov' 'last'
Assert-Index $mkv (Get-MkvPart $mkv) 0x1C53BB6B 'last'
Assert-Index $midMkv (Get-MkvPart $midMkv) 0x1C53BB6B 'middle'

& $ffmpeg -v error -nostdin -i $midMkv -map 0 -c copy -f null -
if ($LASTEXITCODE -ne 0) { throw "early-mid.mkv can't be read (exit code $LASTEXITCODE)." }

Write-Output "Early playback fixtures generated in $fixtureDir"
