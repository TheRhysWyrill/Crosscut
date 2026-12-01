# CrossCut

A lightweight desktop video editor built for speed. It opens instantly, sips
memory and disk space, and still handles files that make a full editing suite
crawl.

CrossCut puts several files on one timeline, cuts them without re-encoding,
reorders them, and exports the result as one joined file in a single pass.
Batch encoding (H.264, HEVC, AV1, ProRes, hardware presets), fades, soft wipes,
loudness matching, waveform analysis, chapter splitting and highlight detection
are all built in.

This repository is the native Windows build: a .NET 8 WPF app. The previous
Electron version is kept on the `electron` branch.

Everything runs locally. Nothing is uploaded and no account is needed.

## Install

Download the latest `CrossCut-<version>-x64.msi` from Releases and run it. The
installer is per-user: it needs no administrator prompt and installs into
`%LOCALAPPDATA%\Programs\CrossCut`. It creates a Start menu entry and a desktop
shortcut.

The app keeps all of its state in a `data` folder beside `CrossCut.exe`:
settings, projects, cut lists, queue, caches and the managed FFmpeg. Nothing is
written to `%APPDATA%`; an older `%APPDATA%\CrossCut\data` (or `Cutwright\data`)
folder is copied in once on first launch.

Press `?` at any time for the workflow and the full shortcut list.

## Development

Requires the .NET 8 SDK.

```bash
dotnet build                 # debug build
dotnet run                   # start the app
dotnet publish -c Release -p:DonationPrompt=false -o ../CrossCut-portable
```

The Release build is a single self-contained `CrossCut.exe` for win-x64, so the
result runs on a machine without .NET installed.

The portable publish above leaves the support card out when the app is closed.
The installer build keeps it, exactly as the Electron installer did; set
`CROSSCUT_NO_DONATION=1` to suppress it in any build.

## Installer

```bash
powershell -NoProfile -ExecutionPolicy Bypass -File installer/build.ps1
```

That publishes the Release exe, fetches FFmpeg if `vendor/ffmpeg/win32-x64` is
empty, and builds `installer/CrossCut-<version>-x64.msi` with the WiX toolset
(`dotnet tool install --global wix`). The MSI is a per-user package that
supports in-place upgrades.

The release pipeline in `.github/workflows/release.yml` runs on every push to
`main`: it builds the MSI on a clean Windows runner, writes `SHA256SUMS.txt` and
publishes both to a release tagged with the version in `CrossCut.csproj`.

## FFmpeg

CrossCut ships its own FFmpeg and ffprobe, so a system install is never
required. `installer/fetch-ffmpeg.ps1` downloads the current GPL "release
essentials" build from gyan.dev into `vendor/ffmpeg/win32-x64`; the installer
copies it into the app's `data/ffmpeg` folder. The binaries are not committed
(they are over GitHub's 100 MB per-file limit).

The bundled pair is used first. A folder picked in Settings → FFmpeg,
`FFMPEG_PATH`, the `PATH`, or a known LosslessCut/Shutter Encoder/SolveigMM
install only acts as a fallback if the bundled copy is missing.

Settings → FFmpeg can also refresh it: the app asks gyan.dev for the current
release build, downloads it into `data/ffmpeg` beside the exe and uses it from
the next job onward. The copy inside the installer is never touched, so a
refresh survives reinstalling.

## Licence

CrossCut is licensed under the GPLv3; see [LICENSE](LICENSE). The bundled FFmpeg
builds are also GPLv3, see [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).

## Credits

CrossCut is made by Rhys Wyrill. If it saves you time, there is a donation link
inside the app (top-left logo → About).
