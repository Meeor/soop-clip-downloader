$ErrorActionPreference = 'Stop'
dotnet build (Join-Path $PSScriptRoot '../SOOPClipDownloader.slnx') -c Release -m:1
if ($LASTEXITCODE -ne 0) { throw "dotnet build failed: $LASTEXITCODE" }

