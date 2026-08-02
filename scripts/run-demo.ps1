$ErrorActionPreference = 'Stop'
$project = Join-Path $PSScriptRoot '..\src\NowPlaying.NET.csproj'
dotnet run --project $project --configuration Debug -- --demo
