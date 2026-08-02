$ErrorActionPreference = 'Stop'
$project = Join-Path $PSScriptRoot '..\src\NowPlaying.NET.csproj'
$output = Join-Path $PSScriptRoot '..\publish\win-x64-self-contained'

if (Test-Path $output) {
    Remove-Item $output -Recurse -Force
}

# Optional portable build. This is substantially larger because it includes
# the .NET and ASP.NET Core runtimes.
dotnet publish $project `
  --configuration Release `
  --runtime win-x64 `
  --self-contained true `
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
Write-Host "Published self-contained tray application to $output"
