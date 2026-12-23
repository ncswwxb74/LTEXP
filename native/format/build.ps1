param([string]$MsysRoot = 'C:\msys64', [string]$SourceZip)
$ErrorActionPreference = 'Stop'
$work = Join-Path ([IO.Path]::GetTempPath()) ('LTEXP-format-' + [guid]::NewGuid().ToString('N'))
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
$env:LTEXP_FORMAT_UPSTREAM = Join-Path $work 'WinLtfs-1.2.0'
$env:LTEXP_FORMAT_PATH = $PSScriptRoot
$env:MSYSTEM = 'MINGW64'
Write-Host "Building WinLtfs formatter in $work"
$configure = Join-Path $env:LTEXP_FORMAT_UPSTREAM 'ltfs/configure.ac'
$text = [IO.File]::ReadAllText($configure)
$old = 'FUSE_MODULE_LIBS="-L$winfsp_dir/lib -lwinfsp-x64"'
if ([regex]::Matches($text,[regex]::Escape($old)).Count -ne 1) { throw 'Unexpected WinLtfs linker flags.' }
[IO.File]::WriteAllText($configure, $text.Replace($old, 'FUSE_MODULE_LIBS=""'))
& (Join-Path $MsysRoot 'usr/bin/bash.exe') -lc 'bash "$(cygpath -u "$LTEXP_FORMAT_PATH")/build.sh"'
if ($LASTEXITCODE) { throw "Formatter build failed. Source and logs are in $work" }
