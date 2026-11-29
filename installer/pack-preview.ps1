#Requires -Version 7.0
[CmdletBinding()]
param(
    [ValidatePattern('^\d+\.\d+\.\d+(\.\d+)?$')][string]$Version = '0.1.0',
    [string]$PublishDirectory,
    [string]$ReaderDirectory = (Join-Path $PSScriptRoot '../native/headless/out'),
    [string]$WriterDirectory = (Join-Path $PSScriptRoot '../native/writer/out'),
    [string]$Iscc,
    [string]$OutputDirectory = (Join-Path $PSScriptRoot 'Output')
)
$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).Path
$artifacts = [IO.Path]::Combine($repo, 'artifacts')
. (Join-Path $repo 'native/writer/package-guard.ps1')
$writerRuntime = (Resolve-Path -LiteralPath $WriterDirectory).Path
Assert-ProductionWriterRuntime $writerRuntime

function Test-Publication([string]$Path) {
    $required = @('LTEXP.exe', 'LTEXP.dll', 'LTEXP.deps.json', 'LTEXP.runtimeconfig.json',
        'LTEXP.Archive.exe', 'LTEXP.Archive.dll', 'LTEXP.Archive.deps.json',
        'LTEXP.Archive.runtimeconfig.json', 'coreclr.dll', 'hostfxr.dll', 'Microsoft.UI.Xaml.dll',
        'App.xbf', 'MainWindow.xbf', 'LTEXP.pri')
    foreach ($name in $required) {
        if (!(Test-Path -LiteralPath (Join-Path $Path $name) -PathType Leaf)) { return $false }
        if ((Get-Item -LiteralPath (Join-Path $Path $name)).Length -eq 0) { return $false }
    }
    return $true
}

function Assert-X64Pe([string]$Path) {
    $stream = [IO.File]::OpenRead($Path)
    try {
        $reader = [IO.BinaryReader]::new($stream)
        if ($reader.ReadUInt16() -ne 0x5a4d) { throw "Invalid executable header in $Path" }
        $stream.Position = 0x3c
        $stream.Position = $reader.ReadUInt32()
        if ($reader.ReadUInt32() -ne 0x4550 -or $reader.ReadUInt16() -ne 0x8664) {
            throw "Expected Windows x64 PE at $Path"
        }
    } finally { $stream.Dispose() }
}

function Assert-Runtime([string]$Path, [string[]]$Required) {
    foreach ($name in $Required) {
        $file = Join-Path $Path $name
        if (!(Test-Path -LiteralPath $file -PathType Leaf)) { throw "Missing runtime file $file" }
        Assert-X64Pe $file
    }
}

if (!$PublishDirectory) {
    if (Test-Path -LiteralPath $artifacts -PathType Container) {
        $PublishDirectory = Get-ChildItem -LiteralPath $artifacts -Directory |
            Where-Object { Test-Publication $_.FullName } |
            Sort-Object -Property @{ Expression = { (Get-Item -LiteralPath (Join-Path $_.FullName 'LTEXP.exe')).LastWriteTimeUtc }; Descending = $true },
                @{ Expression = { $_.LastWriteTimeUtc }; Descending = $true } |
            Select-Object -First 1 -ExpandProperty FullName
    }
    if (!$PublishDirectory) { throw "No complete desktop and archive CLI publication under $artifacts." }
}
$publication = (Resolve-Path -LiteralPath $PublishDirectory).Path
if (!(Test-Publication $publication)) { throw "Incomplete desktop and archive CLI publication at $publication" }
$readerRuntime = (Resolve-Path -LiteralPath $ReaderDirectory).Path
Assert-Runtime $publication @('LTEXP.exe', 'LTEXP.Archive.exe', 'coreclr.dll', 'hostfxr.dll', 'Microsoft.UI.Xaml.dll')
Assert-Runtime $readerRuntime @('ltexp-headless.exe', 'libltfs.dll', 'libdriver-ltotape-win.dll', 'libdriver-file.dll')
Assert-Runtime $writerRuntime @('ltexp-write.exe', 'libltfs.dll', 'libdriver-ltotape-win.dll')
if (!$Iscc) { $Iscc = (Get-Command ISCC.exe -ErrorAction SilentlyContinue).Source }
if (!$Iscc) { $Iscc = Join-Path ([Environment]::GetFolderPath('ProgramFilesX86')) 'Inno Setup 6/ISCC.exe' }
if (!(Test-Path -LiteralPath $Iscc -PathType Leaf)) { throw 'Supply the path to Inno Setup 6 ISCC.exe with -Iscc.' }
$Iscc = (Resolve-Path -LiteralPath $Iscc).Path

$output = [IO.Path]::GetFullPath($OutputDirectory)
$leaf = "LTEXP-$Version-setup.exe"
$setup = Join-Path $output $leaf
$manifest = Join-Path $output "LTEXP-$Version-setup.payload.json"
if ((Test-Path -LiteralPath $setup) -or (Test-Path -LiteralPath $manifest)) { throw "Preview output already exists for $Version at $output" }
foreach ($path in @($publication, $readerRuntime, $writerRuntime)) {
    if (Get-ChildItem -LiteralPath $path -Recurse -Force | Where-Object { $_.Attributes -band [IO.FileAttributes]::ReparsePoint } | Select-Object -First 1) {
        throw "Reparse points in packaging source $path"
    }
}
$tempRoot = [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetTempPath())
$temp = Join-Path $tempRoot ('LTEXP-pack-preview-' + [guid]::NewGuid().ToString('N'))
$stage = Join-Path $temp 'payload'
$compiled = Join-Path $temp 'compiled'
New-Item -ItemType Directory -Path $stage, $compiled | Out-Null
try {
    Get-ChildItem -LiteralPath $publication -Force | Where-Object Name -notin @('headless', 'writer', 'out-test') | ForEach-Object {
        Copy-Item -LiteralPath $_.FullName -Destination $stage -Recurse -Force
    }
    Copy-Item -LiteralPath $readerRuntime -Destination (Join-Path $stage 'headless') -Recurse
    Copy-Item -LiteralPath $writerRuntime -Destination (Join-Path $stage 'writer') -Recurse
    foreach ($name in @('LICENSE', 'THIRD-PARTY-NOTICES.md')) {
        Copy-Item -LiteralPath (Join-Path $repo $name) -Destination $stage -Force
    }
    $licenseStage = Join-Path $stage 'licenses'
    New-Item -ItemType Directory -Path $licenseStage -Force | Out-Null
    Get-ChildItem -LiteralPath (Join-Path $repo 'licenses') -Force | ForEach-Object {
        Copy-Item -LiteralPath $_.FullName -Destination $licenseStage -Recurse -Force
    }
    $testDirectory = Get-ChildItem -LiteralPath $stage -Recurse -Directory -Force |
        Where-Object Name -eq 'out-test' | Select-Object -First 1
    if ($testDirectory) { throw "Unexpected test runtime in preview payload $($testDirectory.FullName)" }
    $files = @(Get-ChildItem -LiteralPath $stage -Recurse -File -Force | Sort-Object FullName)
    $legacy = $files | Where-Object Name -Match '(?i)winfsp|^ltfs\.exe$|^ltog\.exe$'
    if ($legacy) { throw "Unexpected legacy package file $($legacy[0].FullName)" }
    Write-Host "Desktop and archive CLI publication $publication"
    Write-Host "Read helper runtime $readerRuntime"
    Write-Host "Write helper runtime $writerRuntime"
    $inventory = foreach ($file in $files) {
        [ordered]@{ path = [IO.Path]::GetRelativePath($stage, $file.FullName); length = $file.Length;
            sha256 = (Get-FileHash -LiteralPath $file.FullName).Hash }
    }
    & $Iscc /Qp "/DAppVersion=$Version" "/DDistribution=$stage" "/O$compiled" (Join-Path $PSScriptRoot 'LTEXP.iss') | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "ISCC failed with exit code $LASTEXITCODE." }
    $built = Join-Path $compiled $leaf
    if (!(Test-Path -LiteralPath $built -PathType Leaf)) { throw "ISCC did not produce $built" }
    $record = [ordered]@{
        version = $Version
        setupSha256 = (Get-FileHash -LiteralPath $built).Hash
        source = [ordered]@{ publication = $publication; reader = $readerRuntime; writer = $writerRuntime }
        files = @($inventory)
    }
    New-Item -ItemType Directory -Path $output -Force | Out-Null
    [IO.File]::Copy($built, $setup, $false)
    $manifestStream = [IO.File]::Open($manifest, [IO.FileMode]::CreateNew)
    try {
        $bytes = [Text.Encoding]::UTF8.GetBytes(($record | ConvertTo-Json -Depth 5))
        $manifestStream.Write($bytes)
    } finally { $manifestStream.Dispose() }
    [pscustomobject]@{ Installer = $setup; Manifest = $manifest; Sha256 = $record.setupSha256; FileCount = $files.Count }
} finally {
    $resolved = (Resolve-Path -LiteralPath $temp).Path
    if ((Split-Path -Parent $resolved) -ieq $tempRoot -and (Split-Path -Leaf $resolved) -match '^LTEXP-pack-preview-[0-9a-f]{32}$') {
        Remove-Item -LiteralPath $resolved -Recurse -Force
    }
}


