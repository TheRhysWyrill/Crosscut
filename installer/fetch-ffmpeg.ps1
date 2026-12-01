# Downloads the GPL "release essentials" FFmpeg that ships with the app into
# vendor/ffmpeg/win32-x64. build.ps1 calls this when the folder is missing.
# The binaries are too large for the repository, so they are never committed.
param(
    [string]$Target = (Join-Path $PSScriptRoot '..\vendor\ffmpeg\win32-x64')
)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'

if (Test-Path (Join-Path $Target 'ffmpeg.exe')) {
    Write-Host "[ffmpeg] already present in $Target"
    exit 0
}

$zip = Join-Path $env:TEMP 'crosscut-ffmpeg.zip'
$extract = Join-Path $env:TEMP 'crosscut-ffmpeg'

Write-Host '[ffmpeg] downloading the release build'
Invoke-WebRequest -Uri 'https://www.gyan.dev/ffmpeg/builds/ffmpeg-release-essentials.zip' -OutFile $zip

if (Test-Path $extract) { Remove-Item $extract -Recurse -Force }
Expand-Archive -Path $zip -DestinationPath $extract -Force

$bin = Get-ChildItem $extract -Recurse -Directory -Filter 'bin' |
    Where-Object { Test-Path (Join-Path $_.FullName 'ffmpeg.exe') } |
    Select-Object -First 1
if (-not $bin) { throw '[ffmpeg] the archive did not contain ffmpeg.exe' }

New-Item -ItemType Directory -Force $Target | Out-Null
Copy-Item (Join-Path $bin.FullName 'ffmpeg.exe') $Target -Force
Copy-Item (Join-Path $bin.FullName 'ffprobe.exe') $Target -Force

$legal = Join-Path $bin.Parent.FullName 'LICENSE.txt'
if (Test-Path $legal) { Copy-Item $legal (Join-Path $Target 'LICENSE.txt') -Force }
$notice = Join-Path $bin.Parent.FullName 'NOTICE.txt'
if (Test-Path $notice) { Copy-Item $notice (Join-Path $Target 'NOTICE.txt') -Force }

Remove-Item $zip -Force
Remove-Item $extract -Recurse -Force
Write-Host "[ffmpeg] ready in $Target"
