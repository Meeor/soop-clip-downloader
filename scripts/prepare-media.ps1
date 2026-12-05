param(
  [Parameter(Mandatory)][string]$MediaDirectory,
  [Parameter(Mandatory)][string]$Destination
)
$ErrorActionPreference = 'Stop'
$media = (Resolve-Path -LiteralPath $MediaDirectory).Path
$folder = [System.IO.Path]::GetDirectoryName([System.IO.Path]::GetFullPath($Destination))
[System.IO.Directory]::CreateDirectory($folder) | Out-Null
$files = @('ffmpeg.exe','ffprobe.exe')
$hashes = @{}
foreach ($name in $files) {
  $file = Join-Path $media $name
  if (!(Test-Path -LiteralPath $file -PathType Leaf)) { throw "Missing media tool: $name" }
  $hashes[$name] = (Get-FileHash -Algorithm SHA256 -LiteralPath $file).Hash
}
$partial = "$Destination.$([guid]::NewGuid().ToString('N')).tmp"
try {
  $archive = [IO.Compression.ZipFile]::Open($partial, 'Create')
  try {
    foreach ($name in $files) {
      [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archive, (Join-Path $media $name), $name) | Out-Null
    }
    $writer = [IO.StreamWriter]::new($archive.CreateEntry('sha256.json').Open())
    try { $writer.Write(($hashes | ConvertTo-Json -Compress)) } finally { $writer.Dispose() }
  } finally { $archive.Dispose() }
  [IO.File]::Move([IO.Path]::GetFullPath($partial), [IO.Path]::GetFullPath($Destination), $true)
} finally {
  if (Test-Path -LiteralPath $partial) { Remove-Item -LiteralPath $partial }
}

