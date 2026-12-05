param(
  [Parameter(Mandatory)][string]$MediaDirectory,
  [string]$Destination = (Join-Path $PSScriptRoot '../artifacts/release'),
  [string[]]$PackageSource = @()
)
$ErrorActionPreference = 'Stop'
$media = (Resolve-Path -LiteralPath $MediaDirectory).Path
$project = Join-Path $PSScriptRoot '../src/App/App.csproj'
$metadata = Join-Path $media 'LICENSE.txt'
if (!(Test-Path -LiteralPath $metadata -PathType Leaf)) { throw 'Supply the license notice for the exact FFmpeg build as LICENSE.txt in MediaDirectory.' }
$bundle = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../artifacts/intermediate/media.zip'))
& (Join-Path $PSScriptRoot 'prepare-media.ps1') -MediaDirectory $media -Destination $bundle
$sources = @()
foreach ($item in $PackageSource) { $sources += @('--source', $item) }
dotnet restore $project -r win-x64 -p:SelfContained=true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true @sources
if ($LASTEXITCODE -ne 0) { throw "dotnet restore failed: $LASTEXITCODE" }
dotnet publish $project -c Release -r win-x64 --self-contained true --no-restore -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:PublishTrimmed=false -p:DebugType=none "-p:MediaBundle=$bundle" -o $Destination
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed: $LASTEXITCODE" }
$exe = Join-Path $Destination 'SOOPClipDownloader.exe'
if (!(Test-Path -LiteralPath $exe -PathType Leaf)) { throw 'EXE missing' }
Copy-Item -LiteralPath (Join-Path $PSScriptRoot '../README.md') -Destination (Join-Path $Destination 'README.txt')
Copy-Item -LiteralPath $metadata -Destination (Join-Path $Destination 'FFmpeg-LICENSE.txt')
$license = Join-Path $Destination 'THIRD-PARTY-LICENSES.txt'
Get-Content -Raw -Encoding utf8 -LiteralPath (Join-Path $PSScriptRoot '../docs/third-party-licenses.md') | Set-Content -Encoding utf8 -LiteralPath $license
foreach ($name in @('ffmpeg','ffprobe')) {
    $file = Join-Path $media "$name.exe"
    (& $file -version) | Add-Content -Encoding utf8 -LiteralPath $license
    "$((Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash)  $name.exe" | Add-Content -Encoding utf8 -LiteralPath $license
}
$package = @($exe, (Join-Path $Destination 'README.txt'), (Join-Path $Destination 'FFmpeg-LICENSE.txt'), $license)
$zip = Join-Path $Destination 'SOOPClipDownloader-win-x64.zip'
Compress-Archive -LiteralPath $package -DestinationPath $zip -CompressionLevel Fastest -Force
Get-FileHash -LiteralPath $exe,$zip -Algorithm SHA256 | ForEach-Object {
  "$($_.Hash)  $([IO.Path]::GetFileName($_.Path))"
} | Set-Content -Encoding ascii (Join-Path $Destination 'SHA256SUMS.txt')

