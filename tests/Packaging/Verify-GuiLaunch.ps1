#Requires -Version 7.0
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$AppDirectory
)

$ErrorActionPreference = 'Stop'
$exe = Join-Path (Resolve-Path -LiteralPath $AppDirectory).Path 'LTEXP.exe'
if (!(Test-Path -LiteralPath $exe -PathType Leaf)) { throw "Missing GUI executable at $exe." }

# Use an empty working directory outside the application directory.
$workingDirectory = Join-Path ([IO.Path]::GetTempPath()) ('LTEXP-verify-gui-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $workingDirectory | Out-Null
$process = $null
try {
    $startInfo = [Diagnostics.ProcessStartInfo]::new($exe)
    $startInfo.WorkingDirectory = $workingDirectory
    $startInfo.UseShellExecute = $false
    $startInfo.Environment['PATH'] = Join-Path $env:SystemRoot 'System32'
    $process = [Diagnostics.Process]::Start($startInfo)

    $timer = [Diagnostics.Stopwatch]::StartNew()
    $matchingHandle = [IntPtr]::Zero
    $visibleSince = [TimeSpan]::Zero
    $verified = $false
    $lastTitle = ''
    while ($timer.Elapsed.TotalSeconds -lt 30) {
        # Refresh the cached HWND and title for this process on every poll.
        $process.Refresh()
        if ($process.HasExited) {
            throw "GUI $exe exited with code $($process.ExitCode) before its main window was verified."
        }
        $handle = $process.MainWindowHandle
        if ($handle -ne [IntPtr]::Zero) { $lastTitle = $process.MainWindowTitle }
        if ($handle -ne [IntPtr]::Zero -and $lastTitle -ceq 'LTEXP') {
            if ($handle -ne $matchingHandle) {
                $matchingHandle = $handle
                $visibleSince = $timer.Elapsed
            } elseif (($timer.Elapsed - $visibleSince).TotalSeconds -ge 1) {
                $verified = $true
                break
            }
        } else {
            $matchingHandle = [IntPtr]::Zero
        }
        Start-Sleep -Milliseconds 100
    }
    if (!$verified) {
        throw "GUI $exe did not show a stable 'LTEXP' main window within 30 seconds. Last observed title: '$lastTitle'."
    }
    if ($process.HasExited) {
        throw "GUI $exe exited with code $($process.ExitCode) before its main window was verified."
    }
} finally {
    try {
        if ($null -ne $process -and !$process.HasExited) {
            if (!$process.CloseMainWindow() -or !$process.WaitForExit(2000)) {
                try { $process.Kill() }
                catch [InvalidOperationException] { if (!$process.HasExited) { throw } }
                if (!$process.WaitForExit(5000)) { throw "Could not stop GUI process $($process.Id) for $exe." }
            }
        }
    } finally {
        if ($null -ne $process) { $process.Dispose() }
        [IO.Directory]::Delete($workingDirectory)
    }
}
"PASS LTEXP main window opened from $exe with an unrelated working directory."
