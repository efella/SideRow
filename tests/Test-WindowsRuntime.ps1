# Run against both the installed application and the extracted release archive.
# Keep this compatible with Windows PowerShell in the offline Server Core image.
param([Parameter(Mandatory)][string]$Root, [switch]$Headless)
$ErrorActionPreference = 'Stop'
$Root = (Resolve-Path -LiteralPath $Root).Path
$env:PATH = "$env:SystemRoot\system32;$env:SystemRoot"
$env:CI = 'true'
Remove-Item Env:NODE_PATH, Env:NODE_OPTIONS, Env:DOTNET_ROOT -ErrorAction SilentlyContinue
Write-Host "Testing $Root (system VC runtime present: $(Test-Path "$env:SystemRoot\System32\vcruntime140.dll"))"

function Start-PackagedProcess([string]$relative, [string]$arguments) {
    $info = New-Object System.Diagnostics.ProcessStartInfo
    $info.FileName = Join-Path $Root $relative
    $info.WorkingDirectory = $Root
    $info.Arguments = $arguments
    $info.UseShellExecute = $false
    $info.RedirectStandardInput = $true
    $info.RedirectStandardOutput = $true
    return [Diagnostics.Process]::Start($info)
}

function Assert-Loaded([Diagnostics.Process]$child, [string]$relative) {
    $file = Join-Path $Root $relative
    $child.Refresh()
    if ($child.HasExited -or $file -notin $child.Modules.FileName) {
        throw "Process $($child.Id) did not load $file"
    }
    Write-Host "Loaded $file"
}

foreach ($tool in 'bin','peer') {
    if ($tool -eq 'bin') {
        $child = Start-PackagedProcess 'bin\subbs-core.exe' ''
    } else {
        $child = Start-PackagedProcess 'peer\node.exe' @'
-e "const i=require('./peer/node_modules/@number0/iroh'); if(!i.Endpoint) process.exit(1); console.log('ready'); process.stdin.resume()"
'@
    }
    try {
        if ($tool -eq 'bin') {
            $child.StandardInput.WriteLine('{"version":1,"command":"hello","jobId":"runtime"}')
        }
        $reply = $child.StandardOutput.ReadLineAsync()
        if (!$reply.Wait(15000) -or !$reply.Result) { throw "No response from $tool" }
        if ($tool -eq 'bin') {
            $message = $reply.Result | ConvertFrom-Json
            if ($message.data.name -ne 'subbs-core') { throw $reply.Result }
        } elseif ($reply.Result -ne 'ready') { throw $reply.Result }
        Assert-Loaded $child "$tool\vcruntime140.dll"
        $child.StandardInput.Close()
        if (!$child.WaitForExit(10000) -or $child.ExitCode) { throw "$tool failed to exit cleanly" }
    } finally {
        if (!$child.HasExited) { $child.Kill() }
        $child.Dispose()
    }
}

if (!$Headless) {
    $player = Start-PackagedProcess 'WatchTogether.Desktop.exe' ''
    try {
        for ($i=0; $i -lt 60; $i++) {
            Start-Sleep -Milliseconds 500
            $player.Refresh()
            if ($player.HasExited) { throw "Desktop exited with $($player.ExitCode)" }
            if ($player.MainWindowHandle -ne 0) { break }
        }
        if (!$player.MainWindowHandle) { throw 'Desktop window did not open' }
        Assert-Loaded $player 'coreclr.dll'
        Assert-Loaded $player 'libvlc\win-x64\libvlc.dll'
        Assert-Loaded $player 'libvlc\win-x64\libvlccore.dll'
        $null = $player.CloseMainWindow()
        if (!$player.WaitForExit(15000) -or $player.ExitCode) { throw 'Desktop failed to exit cleanly' }
    } finally {
        if (!$player.HasExited) { $player.Kill() }
        $player.Dispose()
    }
}
