param([string]$MsysRoot = 'C:\msys64', [string]$SourceZip, [switch]$WithFileDriver)
$ErrorActionPreference = 'Stop'
$work = Join-Path ([IO.Path]::GetTempPath()) ('LTEXP-writer-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $work | Out-Null
if (!$SourceZip) {
    $SourceZip = Join-Path $work 'source.zip'
    curl.exe -fsSL 'https://codeload.github.com/rlaphoenix/WinLtfs/zip/refs/tags/v1.2.0' -o $SourceZip
    if ($LASTEXITCODE) { throw 'WinLtfs source download failed.' }
}
if ((Get-FileHash -LiteralPath $SourceZip).Hash -ne 'B0EFF59B2BF8EE6FFB7F20F4025062E8E20714652BE33F3BD9976310FD77B959') {
    throw 'Unexpected WinLtfs v1.2.0 source digest.'
}
Expand-Archive -LiteralPath $SourceZip -DestinationPath $work
$env:LTEXP_WRITER_UPSTREAM = Join-Path $work 'WinLtfs-1.2.0'
$env:LTEXP_WRITER_PATH = $PSScriptRoot
$env:LTEXP_WRITER_TEST = if ($WithFileDriver) { '1' } else { '0' }
$env:MSYSTEM = 'MINGW64'
Write-Host "Building WinLtfs writer in $work"
& (Join-Path $PSScriptRoot 'patch.ps1') (Join-Path $env:LTEXP_WRITER_UPSTREAM 'ltfs')
& (Join-Path $MsysRoot 'usr/bin/bash.exe') -lc 'bash "$(cygpath -u "$LTEXP_WRITER_PATH")/build.sh"'
if ($LASTEXITCODE) { throw "Writer build failed. Source and logs are in $work" }
