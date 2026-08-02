#Requires -RunAsAdministrator
[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
$registryPath = 'HKLM:\SOFTWARE\Microsoft\Windows\Windows Error Reporting\LocalDumps\NowPlaying.NET.exe'

if (Test-Path $registryPath) {
    Remove-Item -Path $registryPath -Recurse -Force
}

Write-Host 'WER LocalDumps disabled for NowPlaying.NET.exe'
