param([string]$MediaDirectory)
$ErrorActionPreference = 'Stop'
$project = Join-Path $PSScriptRoot '../tests/Tests.csproj'
if ($MediaDirectory) { dotnet run --project $project -c Release -- (Resolve-Path -LiteralPath $MediaDirectory).Path }
else { dotnet run --project $project -c Release }
if ($LASTEXITCODE -ne 0) { throw "Tests failed: $LASTEXITCODE" }

