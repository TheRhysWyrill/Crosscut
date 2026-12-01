# Third-party notices

## FFmpeg / ffprobe

CrossCut bundles an FFmpeg build from <https://www.gyan.dev/ffmpeg/builds/>
("release essentials", static, GPLv3). It is distributed unmodified.

- FFmpeg project: <https://ffmpeg.org> — licensed under the GNU General Public
  License version 3.
- libx264: <https://code.videolan.org/videolan/x264> — GPLv2+.
- libx265: <https://bitbucket.org/multicoreware/x265_git> — GPLv2.

The full licence text and a source offer ship with the binaries in the app's
`data/ffmpeg` folder (`LICENSE.txt`, `NOTICE.txt`). Corresponding source:

- <https://www.gyan.dev/ffmpeg/builds/#sources>
- <https://git.ffmpeg.org/ffmpeg.git>

FFmpeg is a trademark of Fabrice Bellard, originator of the FFmpeg project.

## Runtime libraries

The native build uses the .NET 8 runtime and Windows Presentation Foundation,
which are distributed under the MIT licence. The Windows Desktop runtime is
bundled inside the single-file `CrossCut.exe` by the self-contained publish.
