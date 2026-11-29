[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string]$Destination
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

# Build the user-mode DLL against the same WinFsp release as the signed driver.
$commit = 'ddca7bd5481857a65ba552f643b8776fd070836f'
$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
if (-not (Test-Path -LiteralPath $vswhere)) {
    throw 'Install Visual Studio or Build Tools with Desktop development with C++ and a Windows SDK.'
}
$msbuild = & $vswhere -latest -products '*' -requires Microsoft.Component.MSBuild `
    Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -find 'MSBuild\Current\Bin\MSBuild.exe' |
    Select-Object -First 1
if (-not $msbuild) {
    throw 'MSBuild with the x64 C++ toolset was not found.'
}

$tempRoot = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd('\') + '\'
$source = [IO.Path]::GetFullPath((Join-Path $tempRoot ('ltog-winfsp-' + [guid]::NewGuid())))
if (-not $source.StartsWith($tempRoot, [StringComparison]::OrdinalIgnoreCase)) {
    throw "WinFsp build directory is outside the temporary directory: $source"
}

try {
    & git -c core.autocrlf=false clone --quiet --depth 1 --branch v2.1 https://github.com/winfsp/winfsp.git $source
    if ($LASTEXITCODE -ne 0) { throw 'Could not download the WinFsp source.' }
    $actualCommit = & git -C $source rev-parse HEAD
    if ($LASTEXITCODE -ne 0 -or $actualCommit -ne $commit) {
        throw "Unexpected WinFsp source revision: $actualCommit (expected $commit)."
    }

    & git -C $source apply --whitespace=error (Join-Path $PSScriptRoot 'winfsp-archive.patch')
    if ($LASTEXITCODE -ne 0) { throw 'Could not apply the WinFsp archive patch.' }

    $project = Join-Path $source 'build\VStudio\winfsp_dll.vcxproj'
    & $msbuild $project /nologo /m /v:minimal /p:Configuration=Release /p:Platform=x64 /p:MyTargetPlatformVersion=10.0
    if ($LASTEXITCODE -ne 0) { throw "WinFsp DLL build failed (exit $LASTEXITCODE)." }

    $dll = Join-Path $source 'build\VStudio\build\Release\winfsp-x64.dll'
    Copy-Item -LiteralPath $dll -Destination $Destination -Force
} finally {
    if (Test-Path -LiteralPath $source) {
        Remove-Item -LiteralPath $source -Recurse -Force
    }
}
