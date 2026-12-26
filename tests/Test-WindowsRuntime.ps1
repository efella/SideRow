# Run against both the installed application and the extracted release archive.
# Keep this compatible with Windows PowerShell in the offline Server Core image.
param([Parameter(Mandatory)][string]$Root, [switch]$Headless)
$ErrorActionPreference = 'Stop'
$Root = (Resolve-Path -LiteralPath $Root).Path
$env:PATH = "$env:SystemRoot\system32;$env:SystemRoot"
$env:CI = 'true'
Remove-Item Env:DOTNET_ROOT -ErrorAction SilentlyContinue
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
        $loaded = $child.Modules.FileName | Where-Object { (Split-Path $_ -Leaf) -eq (Split-Path $file -Leaf) }
        throw "Process $($child.Id) expected $file, found [$loaded]"
    }
    Write-Host "Loaded $file"
}

# Rooms run inside SideRow. Version 1.0 started a bundled Node.js for them.
if (Get-ChildItem $Root -Recurse -Include 'node.exe','*.cjs','*.node') { throw 'Node.js files found in the package' }

# Load the room library the way SideRow does, from its full path.
$library = (Join-Path $Root 'siderow_peer.dll').Replace('"', '""')
$peer = Add-Type -Name Peer -Namespace RuntimeTest -PassThru -MemberDefinition @"
[DllImport(@"$library")] public static extern uint siderow_peer_abi_version();
"@
if ($peer::siderow_peer_abi_version() -ne 1) { throw 'Unexpected room library version' }
Assert-Loaded (Get-Process -Id $PID) 'siderow_peer.dll'

$helper = Start-PackagedProcess 'bin\subbs-core.exe' ''
try {
    # Windows PowerShell may send a byte order mark first. An empty line takes it, and gets an error back.
    $helper.StandardInput.WriteLine()
    $reply = $helper.StandardOutput.ReadLineAsync()
    if (!$reply.Wait(15000)) { throw 'No reply from subbs-core' }
    $reply = $helper.StandardOutput.ReadLineAsync()
    $helper.StandardInput.WriteLine('{"version":1,"command":"hello","jobId":"runtime"}')
    $helper.StandardInput.Flush()
    if (!$reply.Wait(15000) -or $reply.Result -notmatch '"completed"' -or $reply.Result -notmatch 'subbs-core') { throw "Unexpected subbs-core reply: $($reply.Result)" }
    Assert-Loaded $helper 'bin\vcruntime140.dll'
    $helper.StandardInput.Close()
    if (!$helper.WaitForExit(10000) -or $helper.ExitCode) { throw 'subbs-core failed to exit cleanly' }
} finally {
    if (!$helper.HasExited) { $helper.Kill() }
    $helper.Dispose()
}

if (!$Headless) {
    $player = Start-PackagedProcess 'SideRow.Desktop.exe' ''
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
