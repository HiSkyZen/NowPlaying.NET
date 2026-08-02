$ErrorActionPreference = 'Stop'
$project = Join-Path $PSScriptRoot '..\src\NowPlaying.NET.csproj'
$output = Join-Path $PSScriptRoot '..\publish\win-x64'

if (Test-Path $output) {
    Remove-Item $output -Recurse -Force
}

# Framework-dependent deployment intentionally avoids bundling the entire .NET
# runtime. Install the .NET 8 ASP.NET Core Runtime once on the target PC.
dotnet publish $project `
  --configuration Release `
  --runtime win-x64 `
  --self-contained false `
  -p:UseAppHost=true `
  -p:PublishSingleFile=false `
  -p:PublishReadyToRun=false `
  -p:PublishTrimmed=false `
  -p:DebugType=None `
  -p:DebugSymbols=false `
  --output $output

Get-ChildItem $output -Filter '*.pdb' -ErrorAction SilentlyContinue | Remove-Item -Force

$looseWebRoot = Join-Path $output 'wwwroot'
if (Test-Path $looseWebRoot) {
    throw "Publish validation failed: loose wwwroot directory was emitted at $looseWebRoot"
}
Write-Host "Published framework-dependent tray application to $output"
