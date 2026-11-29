#Requires -Version 7.0
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Installer,
    [Parameter(Mandatory)][string]$Manifest,
    [Parameter(Mandatory)][string]$Innounp,
    [string]$GuiPublishDirectory
)
$ErrorActionPreference = 'Stop'
$Installer = (Resolve-Path -LiteralPath $Installer).Path
$Innounp = (Resolve-Path -LiteralPath $Innounp).Path
$expected = Get-Content -LiteralPath $Manifest -Raw | ConvertFrom-Json
if ((Get-FileHash -LiteralPath $Installer).Hash -ne $expected.setupSha256) { throw 'Installer hash differs from package record.' }

function Get-RegistrationSnapshot {
    $ids = @('{F78760B9-8D49-46F3-8229-D89767A31482}_is1', '{6E9D2B4A-1C3F-4E58-9A7D-2F5B8C1E4D0A}_is1')
    foreach ($root in @('HKCU:', 'HKLM:')) {
        foreach ($uninstall in @('SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall',
            'SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall')) {
            foreach ($id in $ids) {
                $key = Join-Path "$root\$uninstall" $id
                if (Test-Path -LiteralPath $key) {
                    Get-ItemProperty -LiteralPath $key | ConvertTo-Json -Compress
                } else { "$key absent" }
            }
        }
    }
}

$before = @(Get-RegistrationSnapshot) -join "`n"
$tempRoot = [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetTempPath())
$temp = Join-Path $tempRoot ('LTEXP-verify-package-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $temp | Out-Null
try {
    Push-Location -LiteralPath $temp
    try { $extractLog = & $Innounp -x -q -b -o "-d$temp" $Installer }
    finally { Pop-Location }
    if ($LASTEXITCODE -ne 0) { throw "Extractor failed. $extractLog" }
    $app = Join-Path $temp '{app}'
    if (!(Test-Path -LiteralPath $app -PathType Container)) { throw 'Missing extracted app directory.' }
    $actualFiles = @(Get-ChildItem -LiteralPath $app -File -Recurse -Force)
    $expectedByPath = @{}
    foreach ($entry in $expected.files) {
        if ($expectedByPath.ContainsKey($entry.path)) { throw "Duplicate payload entry $($entry.path)." }
        $expectedByPath[$entry.path] = $entry
    }
    if ($expectedByPath.Count -ne $actualFiles.Count) { throw "Expected $($expectedByPath.Count) files, extracted $($actualFiles.Count)." }
    foreach ($file in $actualFiles) {
        $relative = [IO.Path]::GetRelativePath($app, $file.FullName)
        $entry = $expectedByPath[$relative]
        if (!$entry -or $entry.length -ne $file.Length -or $entry.sha256 -ne (Get-FileHash -LiteralPath $file.FullName).Hash) {
            throw "Extracted content differs at $relative."
        }
    }
    foreach ($name in @('LTEXP.exe', 'LTEXP.Archive.exe', 'headless\ltexp-headless.exe', 'writer\ltexp-write.exe')) {
        if (!$expectedByPath.ContainsKey($name)) { throw "Missing packaged executable $name." }
    }
    $setupScript = Get-Content -LiteralPath (Join-Path $temp 'install_script.iss') -Raw
    if ($setupScript -notmatch '(?im)^AppId=\{\{?F78760B9-8D49-46F3-8229-D89767A31482\}\s*$' -or
        $setupScript -notmatch '(?im)^DefaultDirName=\{localappdata\}\\Programs\\LTEXP\s*$' -or
        $setupScript -match '(?i)6E9D2B4A-1C3F-4E58-9A7D-2F5B8C1E4D0A|winfsp') {
        throw 'Extracted setup identity differs from the LTEXP per-user identity.'
    }
    $processInfo = [Diagnostics.ProcessStartInfo]::new((Join-Path $app 'LTEXP.Archive.exe'))
    $processInfo.WorkingDirectory = $temp
    $processInfo.UseShellExecute = $false
    $processInfo.RedirectStandardOutput = $true
    $processInfo.RedirectStandardError = $true
    $processInfo.CreateNoWindow = $true
    $processInfo.Environment['PATH'] = Join-Path $env:SystemRoot 'System32'
    $process = [Diagnostics.Process]::Start($processInfo)
    try {
        $stdout = $process.StandardOutput.ReadToEndAsync()
        $stderr = $process.StandardError.ReadToEndAsync()
        if (!$process.WaitForExit(10000)) { $process.Kill(); $process.WaitForExit(); throw 'Extracted CLI smoke test timed out.' }
        $text = $stdout.GetAwaiter().GetResult() + $stderr.GetAwaiter().GetResult()
        if ($text -notmatch '(?i)LTEXP archive tools') { throw "Extracted CLI did not display its usage. $text" }
    } finally { $process.Dispose() }
    if ($GuiPublishDirectory) {
        $verifyGui = Join-Path $PSScriptRoot 'Verify-GuiLaunch.ps1'
        & $verifyGui -AppDirectory $GuiPublishDirectory
        & $verifyGui -AppDirectory $app
    }
    if ((@(Get-RegistrationSnapshot) -join "`n") -cne $before) { throw 'Install registration changed during extraction.' }
    "PASS $($actualFiles.Count) extracted files matched staged SHA-256 and length."
    'PASS LTEXP identity and install directory, extracted archive CLI startup, unchanged LTEXP and LTOG registrations.'
} finally {
    $resolved = (Resolve-Path -LiteralPath $temp).Path
    if ((Split-Path -Parent $resolved) -ieq $tempRoot -and (Split-Path -Leaf $resolved) -match '^LTEXP-verify-package-[0-9a-f]{32}$') {
        Remove-Item -LiteralPath $resolved -Recurse -Force
    }
}
