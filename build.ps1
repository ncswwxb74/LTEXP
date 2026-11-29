[CmdletBinding()]
param([ValidateSet('Debug','Release')][string]$Configuration = 'Release',[switch]$Test,[switch]$Installer,[string]$NativeDirectory,[string]$WriterDirectory,[string]$Version = '0.1.0')
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'native/writer/package-guard.ps1')
if ($Version -notmatch '^\d+\.\d+\.\d+(\.\d+)?$') { throw 'Use a numeric version, for example 0.1.0.' }
$dotnet = (Get-Command dotnet -ErrorAction Stop).Source
if (-not (& $dotnet --list-sdks)) { $dotnet = Join-Path $env:USERPROFILE '.dotnet\dotnet.exe' }
function Invoke-Dotnet { & $dotnet @args; if ($LASTEXITCODE -ne 0) { throw "dotnet failed ($LASTEXITCODE)" } }
$dest = Join-Path $PSScriptRoot ('artifacts\publish-' + [guid]::NewGuid().ToString('N'))
$resolvedWriter = $null
if ($WriterDirectory) {
    $resolvedWriter = (Resolve-Path -LiteralPath $WriterDirectory).Path
    Assert-ProductionWriterRuntime $resolvedWriter
}
Push-Location $PSScriptRoot
try {
    if ($Test) {
        foreach ($proj in (Get-ChildItem tests -Recurse -Filter '*.csproj' | Sort-Object FullName)) { Invoke-Dotnet run --project $proj.FullName -c $Configuration }
    }
    if ($Test) {
        Invoke-Dotnet build archive/Cli/LTEXP.Archive.csproj -c $Configuration
        & (Join-Path $PSScriptRoot 'tests/ArchiveCli.ps1') -DotNet $dotnet -Configuration $Configuration
        Invoke-Dotnet run --project desktop/tests/Desktop.Tests.csproj -c $Configuration -- (Join-Path $PSScriptRoot "desktop/tests/Fixture/bin/$Configuration/net8.0")
    }
    Invoke-Dotnet publish desktop/LTEXP.Desktop.csproj -c $Configuration -r win-x64 '-p:Platform=x64' -o $dest
    Invoke-Dotnet publish archive/Cli/LTEXP.Archive.csproj -c $Configuration -r win-x64 --self-contained true -o $dest
    if ($NativeDirectory) {
        $native = (Resolve-Path -LiteralPath $NativeDirectory).Path
        if (Get-ChildItem $native -Recurse -File | Where-Object Name -match 'winfsp|^ltfs\.exe$') { throw 'Select a headless-only runtime directory.' }
        Copy-Item -LiteralPath $native -Destination (Join-Path $dest 'headless') -Recurse
    }
    if ($resolvedWriter) {
        $writer = $resolvedWriter
        if (!(Test-Path (Join-Path $writer 'ltexp-write.exe'))) { throw 'Missing headless writer executable.' }
        if (Get-ChildItem $writer -Recurse -File | Where-Object Name -match 'winfsp|^ltfs\.exe$') { throw 'Select a headless-only writer runtime.' }
        Copy-Item -LiteralPath $writer -Destination (Join-Path $dest 'writer') -Recurse
    }
    Copy-Item LICENSE,THIRD-PARTY-NOTICES.md -Destination $dest
    Copy-Item licenses -Destination $dest -Recurse
    if ($Installer) {
        $compiler = (Get-Command ISCC.exe -ErrorAction SilentlyContinue).Source
        if (-not $compiler) { $compiler = Join-Path ([Environment]::GetFolderPath('ProgramFilesX86')) 'Inno Setup 6\ISCC.exe' }
        & $compiler "/DAppVersion=$Version" "/DDistribution=$dest" 'installer\LTEXP.iss'
        if ($LASTEXITCODE -ne 0) { throw 'Installer compilation failed.' }
    }
    Write-Host "LTEXP output: $dest"
} finally { Pop-Location }

