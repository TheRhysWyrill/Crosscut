# Downloads the GPL "release essentials" FFmpeg that ships with the app into
# vendor/ffmpeg/win32-x64. build.ps1 calls this when the folder is missing.
# The binaries are too large for the repository, so they are never committed.
# gyan.dev is tried first; when it is down, the same builds come from Gyan
# Doshi's GitHub release mirror (GyanD/codexffmpeg).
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

function Save-Url([string]$Uri, [string]$OutFile) {
    Invoke-WebRequest -Uri $Uri -OutFile $OutFile -UseBasicParsing -MaximumRedirection 10
}

$downloaded = $false
$source = 'https://www.gyan.dev/ffmpeg/builds/ffmpeg-release-essentials.zip'

# Primary: gyan.dev. It answers bursts of requests with 503, so retry with a
# growing pause before giving up on it.
$primary = $source
for ($attempt = 1; $attempt -le 3 -and -not $downloaded; $attempt++) {
    try {
        Write-Host "[ffmpeg] downloading the release build from gyan.dev (attempt $attempt)"
        Save-Url $primary $zip
        $downloaded = $true
    } catch {
        Write-Host "[ffmpeg] gyan.dev attempt $attempt failed: $($_.Exception.Message)"
        if ($attempt -lt 3) { Start-Sleep -Seconds (10 * $attempt) }
    }
}

# Fallback: the same release builds are published on GitHub by the FFmpeg
# Windows build maintainer.
if (-not $downloaded) {
    Write-Host '[ffmpeg] gyan.dev is unavailable, trying the GitHub mirror'
    try {
        $headers = @{ 'User-Agent' = 'CrossCut-Installer' }
        $release = Invoke-RestMethod -Uri 'https://api.github.com/repos/GyanD/codexffmpeg/releases/latest' -Headers $headers
        $asset = $release.assets | Where-Object { $_.name -like '*-essentials_build.zip' } | Select-Object -First 1
        if (-not $asset) { throw 'the latest release has no essentials_build.zip asset' }
        Write-Host "[ffmpeg] downloading $($asset.name)"
        Save-Url $asset.browser_download_url $zip
        $source = $asset.browser_download_url
        if ($asset.digest -and $asset.digest.StartsWith('sha256:')) {
            $want = $asset.digest.Substring(7).ToLowerInvariant()
            $got = (Get-FileHash -Path $zip -Algorithm SHA256).Hash.ToLowerInvariant()
            if ($got -ne $want) { throw "checksum mismatch: expected $want, got $got" }
            Write-Host '[ffmpeg] checksum OK'
        }
        $downloaded = $true
    } catch {
        Write-Host "[ffmpeg] GitHub mirror failed: $($_.Exception.Message)"
    }
}

if (-not $downloaded) {
    throw '[ffmpeg] could not download FFmpeg from gyan.dev or its GitHub mirror'
}

if (Test-Path $extract) { Remove-Item $extract -Recurse -Force }
Expand-Archive -Path $zip -DestinationPath $extract -Force

$bin = Get-ChildItem $extract -Recurse -Directory -Filter 'bin' |
    Where-Object { Test-Path (Join-Path $_.FullName 'ffmpeg.exe') } |
    Select-Object -First 1
if (-not $bin) { throw '[ffmpeg] the archive did not contain ffmpeg.exe' }

New-Item -ItemType Directory -Force $Target | Out-Null
Copy-Item (Join-Path $bin.FullName 'ffmpeg.exe') $Target -Force
Copy-Item (Join-Path $bin.FullName 'ffprobe.exe') $Target -Force

$root = $bin.Parent.FullName
foreach ($name in 'LICENSE.txt', 'LICENSE') {
    $legal = Join-Path $root $name
    if (Test-Path $legal) { Copy-Item $legal (Join-Path $Target 'LICENSE.txt') -Force; break }
}
$notice = Join-Path $root 'NOTICE.txt'
if (Test-Path $notice) {
    Copy-Item $notice (Join-Path $Target 'NOTICE.txt') -Force
} elseif (-not (Test-Path (Join-Path $Target 'NOTICE.txt'))) {
    # The GitHub mirror ships no NOTICE.txt, so write the same source offer.
    @(
        'Bundled FFmpeg for CrossCut'
        ''
        "Build:      $source"
        "Version:    $(Split-Path -Leaf $root)"
        ''
        'This build contains FFmpeg and ffprobe, licensed under the GNU General'
        'Public License version 3 (see LICENSE.txt). It is a static GPL build.'
        ''
        'Corresponding source code:'
        '  https://www.gyan.dev/ffmpeg/builds/#sources'
        '  https://git.ffmpeg.org/ffmpeg.git'
        '  https://code.videolan.org/videolan/x264'
        '  https://bitbucket.org/multicoreware/x265_git'
        ''
        'FFmpeg is a trademark of Fabrice Bellard, originator of the FFmpeg project.'
    ) | Set-Content (Join-Path $Target 'NOTICE.txt')
}

Remove-Item $zip -Force
Remove-Item $extract -Recurse -Force
Write-Host "[ffmpeg] ready in $Target"
