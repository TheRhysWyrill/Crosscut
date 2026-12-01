# Builds the CrossCut MSI from the .NET sources. Run from anywhere:
#   powershell -NoProfile -ExecutionPolicy Bypass -File installer\build.ps1
# The output is installer\CrossCut-<version>-x64.msi.
param(
    [string]$Configuration = 'Release'
)

$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$publish = Join-Path $PSScriptRoot 'publish'
$project = Join-Path $root 'CrossCut.csproj'
$version = (Select-String -Path $project -Pattern '<Version>([^<]+)</Version>').Matches[0].Groups[1].Value

Write-Host "[installer] publishing CrossCut $version"
if (Test-Path $publish) { Remove-Item $publish -Recurse -Force }
dotnet publish $project -c $Configuration -r win-x64 --self-contained true -o $publish
if ($LASTEXITCODE -ne 0) { throw '[installer] dotnet publish failed' }

# FFmpeg sits beside the app in data\ffmpeg, which is the folder the app
# refreshes from Settings and the first place it looks after a user pick.
& (Join-Path $PSScriptRoot 'fetch-ffmpeg.ps1')
$ffmpegOut = Join-Path $publish 'data\ffmpeg'
New-Item -ItemType Directory -Force $ffmpegOut | Out-Null
$vendor = Join-Path $root 'vendor\ffmpeg\win32-x64'
Get-ChildItem $vendor -File | Copy-Item -Destination $ffmpegOut -Force

$wix = Get-Command wix -ErrorAction SilentlyContinue
if (-not $wix) {
    $toolPath = Join-Path $HOME '.dotnet\tools'
    $wix = Join-Path $toolPath $(if ($IsWindows -or $env:OS -eq 'Windows_NT') { 'wix.exe' } else { 'wix' })
    if (-not (Test-Path $wix)) {
        Write-Host '[installer] installing the WiX tool'
        # WiX 5 is the last plain-MIT release; v6 and v7 require a paid
        # maintenance-fee EULA to build anything.
        dotnet tool install --global wix --version 5.*
        if ($LASTEXITCODE -ne 0) { throw '[installer] could not install WiX' }
    }
}

$msi = Join-Path $PSScriptRoot "CrossCut-$version-x64.msi"
Write-Host "[installer] building $msi"
& $wix build (Join-Path $PSScriptRoot 'Package.wxs') -arch x64 -o $msi
if ($LASTEXITCODE -ne 0) { throw '[installer] wix build failed' }

Remove-Item $publish -Recurse -Force
Write-Host "[installer] done: $msi"
