#Requires -RunAsAdministrator
[CmdletBinding()]
param(
    [string]$DumpFolder = "$env:LOCALAPPDATA\NowPlaying.NET\Dumps"
)

$ErrorActionPreference = 'Stop'
$registryPath = 'HKLM:\SOFTWARE\Microsoft\Windows\Windows Error Reporting\LocalDumps\NowPlaying.NET.exe'

New-Item -ItemType Directory -Path $DumpFolder -Force | Out-Null
New-Item -Path $registryPath -Force | Out-Null
New-ItemProperty -Path $registryPath -Name DumpFolder -PropertyType ExpandString -Value $DumpFolder -Force | Out-Null
New-ItemProperty -Path $registryPath -Name DumpCount -PropertyType DWord -Value 5 -Force | Out-Null
New-ItemProperty -Path $registryPath -Name DumpType -PropertyType DWord -Value 2 -Force | Out-Null

Write-Host "WER full dumps enabled for NowPlaying.NET.exe"
Write-Host "Dump folder: $DumpFolder"
