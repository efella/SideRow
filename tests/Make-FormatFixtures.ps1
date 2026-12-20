$ErrorActionPreference = 'Stop'

$ffmpeg = (Get-Command ffmpeg -CommandType Application | Select-Object -First 1).Source
$inputVideo = Join-Path $PSScriptRoot 'fixtures/sample.mp4'
$inputSubtitle = Join-Path $PSScriptRoot 'fixtures/sample.srt'
$artifacts = Join-Path (Split-Path -Parent $PSScriptRoot) 'artifacts'
$destination = Join-Path $artifacts 'formats'
if (Test-Path -LiteralPath $destination) {
    throw "Format fixture directory already exists at $destination."
}

$null = [IO.Directory]::CreateDirectory($artifacts)
$staging = [IO.Directory]::CreateDirectory((Join-Path $artifacts "formats-$([Guid]::NewGuid().ToString('N'))"))
$formats = @(
    @{ Extension = 'mov'; Options = @('-c', 'copy') }
    @{ Extension = 'm4v'; Options = @('-c', 'copy', '-f', 'ipod') }
    @{ Extension = 'webm'; Options = @('-c:v', 'libvpx-vp9', '-deadline', 'realtime', '-cpu-used', '5', '-c:a', 'libopus') }
    @{ Extension = 'avi'; Options = @('-c:v', 'mpeg4', '-q:v', '5', '-c:a', 'libmp3lame') }
    @{ Extension = 'ts'; Options = @('-c', 'copy') }
)

try {
    for ($index = 0; $index -lt $formats.Count; $index++) {
        $format = $formats[$index]
        $stem = 'Studio.S01E{0:00}' -f ($index + 1)
        $output = Join-Path $staging.FullName "$stem.$($format.Extension)"
        $encodeOptions = $format.Options
        & $ffmpeg -hide_banner -loglevel error -nostdin -n -i $inputVideo -map 0:v:0 -map 0:a:0 -map_metadata -1 -map_chapters -1 @encodeOptions $output
        if ($LASTEXITCODE -ne 0) { throw "ffmpeg failed for .$($format.Extension) (exit $LASTEXITCODE)." }
        [IO.File]::Copy($inputSubtitle, (Join-Path $staging.FullName "$stem.tr.srt"))
    }

    [IO.Directory]::Move($staging.FullName, $destination)
    Write-Output "Format fixtures generated in $destination"
} finally {
    if ($staging.Exists) {
        foreach ($file in $staging.EnumerateFiles()) { $file.Delete() }
        $staging.Delete()
    }
}
