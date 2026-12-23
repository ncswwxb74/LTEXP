param([Parameter(Mandatory=$true)][string]$DotNet, [string]$Configuration = 'Release')
$ErrorActionPreference='Stop'
$cli=Join-Path $PSScriptRoot "..\archive\Cli\bin\$Configuration\net8.0\LTEXP.Archive.dll"
$volumeFixture = Join-Path ([IO.Path]::GetTempPath()) ('LTEXP-workflow-' + [guid]::NewGuid().ToString('N'))
$work = New-Item -ItemType Directory -Path $volumeFixture
function Run-Cli { & $DotNet $cli @args; if ($LASTEXITCODE -ne 0) {throw "CLI exited with $LASTEXITCODE"} }
try {
    $source = (New-Item -ItemType Directory -Path (Join-Path $work source)).FullName
    $empty = New-Item -ItemType Directory -Path (Join-Path $source '空目录')
    $file = Join-Path $source 'photo.txt'
    $second = Join-Path $source 'another.txt'
    [IO.File]::WriteAllText($file,'version 1')
    [IO.File]::WriteAllText($second,'unchanged')
    $history = Join-Path $work history
    $first = Join-Path $work A
    $next = Join-Path $work B
    Run-Cli plan --source $source --history $history --mode full --layout tar --strict
    if (Test-Path $history) {throw 'Preview should not create a catalog'}
    Run-Cli backup --source $source --history $history --mode full --layout tar --volume-dir $first --strict
    [IO.File]::WriteAllText($file,'version 2')
    Run-Cli backup --source $source --history $history --mode incremental --layout loose --volume-dir $next --strict
    $manifest = (Get-ChildItem (Join-Path $next LTEXP) -Recurse -Filter manifest.json).FullName
    $out = Join-Path $work subset
    Run-Cli restore --manifest $manifest --destination $out --volume-dir $next --select photo.txt
    if ([IO.File]::ReadAllText((Join-Path $out photo.txt)) -ne 'version 2' -or (Test-Path (Join-Path $out another.txt))) { throw 'Selected restore mismatch' }
    Run-Cli verify --manifest $manifest --volume-dir $first --volume-dir $next --history $history
    if (@(Get-ChildItem $history -Filter '*.ltexp-verification').Count -ne 1) { throw 'Verification record missing' }
    $whole = Join-Path $work whole
    Run-Cli restore --manifest $manifest --destination $whole --volume-dir $first --volume-dir $next
    if (!(Test-Path -LiteralPath (Join-Path $whole $empty.Name) -PathType Container) -or [IO.File]::ReadAllText((Join-Path $whole another.txt)) -ne 'unchanged') {throw 'Whole tree restore mismatch'}
    $nestedHistory = Join-Path $source 'history'
    $selectedVolume = Join-Path $work 'selected-volume'
    Run-Cli backup --source $source --select 'photo.txt' --history $nestedHistory --mode full --layout tar --volume-dir $selectedVolume
    $selectedManifest = (Get-ChildItem (Join-Path $selectedVolume LTEXP) -Recurse -Filter manifest.json).FullName
    $selectedOut = Join-Path $work 'selected-restore'
    Run-Cli restore --manifest $selectedManifest --destination $selectedOut --volume-dir $selectedVolume
    if ([IO.File]::ReadAllText((Join-Path $selectedOut 'photo.txt')) -ne 'version 2' -or @(Get-ChildItem -LiteralPath $selectedOut -Force).Count -ne 1) {
        throw 'Partial backup under a shared ancestor selected unrequested entries'
    }
    $rejection = & $DotNet $cli plan --source $source --history $nestedHistory --mode full --layout tar 2>&1
    if ($LASTEXITCODE -eq 0 -or ($rejection -join ' ') -notmatch 'overlaps selected source') { throw 'Whole-source history overlap was not rejected' }
    Write-Host 'PASS: full PAX to incremental loose, historical volume references, fresh catalog, subset and whole restore, and history overlap.'
} finally {
    $resolved = (Resolve-Path -LiteralPath $work.FullName).Path
    if ($resolved -eq $volumeFixture -and (Split-Path $resolved -Parent) -eq [IO.Path]::GetTempPath().TrimEnd('\')) {Remove-Item -Force -Recurse -LiteralPath $resolved}
}
