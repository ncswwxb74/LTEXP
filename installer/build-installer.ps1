[CmdletBinding()]
param([string]$Version = '0.1.0',[string]$NativeDirectory)
$arguments = @{ Installer = $true; Version = $Version }
if ($NativeDirectory) { $arguments.NativeDirectory = $NativeDirectory }
& (Join-Path $PSScriptRoot '../build.ps1') @arguments
