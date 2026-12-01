# CrossCut — native parity contract

The native app is a rewrite of the Electron app in this repository. "1:1" means
**every behaviour that exists today exists in the native build**, not just the
main workflow. This file is the checklist; a feature is only done when its row
is ticked *and* has a test path.

Statuses: `—` not started, `~` partial, `x` done.

Source of truth for behaviour: the Electron app in `../` (this file's parent's
parent). If the two ever disagree, the Electron app wins until a row is ticked.

---

## A. Process and shell

| ID | Behaviour | Source | Native |
|----|-----------|--------|--------|
| A1 | Standard .exe, double-click launch, no runtime/browser required | `release/` | x |
| A2 | Native window chrome: custom title bar, minimise / maximise / close, maximise state reported to the UI | `electron/main.mjs`, `src/components/TitleBar` | x |
| A3 | Single-instance lock; a second launch focuses the existing window instead of starting another | `main.mjs:451` | x |
| A4 | Window bounds, state and last-monitor restored across launches | `main.mjs` (`window-state`) | x |
| A5 | Quit guard: closing while jobs run asks first | `QuitModal.tsx`, `main.mjs` | x |
| A6 | App icon, taskbar grouping, AppUserModelID | `main.mjs:36` | x |
| A7 | No local HTTP port, no web server, no loopback listener | — (new requirement) | x |
| A8 | Data lives in a `data` folder beside the exe, never in `%APPDATA%` (deliberate difference: Electron used `%APPDATA%`) | `main.mjs:12` | x |
| A9 | One-time migration of the old `Cutwright` data folder | `main.mjs:18` | x |

## B. FFmpeg runtime

| ID | Behaviour | Source | Native |
|----|-----------|--------|--------|
| B1 | Bundled `vendor/ffmpeg/win32-x64` used by default, resolved relative to the exe | `server/bin.mjs` | x |
| B2 | User can point at a different FFmpeg folder in Settings | `SettingsModal.tsx`, `config.mjs` | x |
| B3 | Tool check: ffmpeg + ffprobe presence and version, surfaced in Settings | `bin.mjs`, `/api/settings/refresh-tools` | x |
| B4 | Hardware capability probe: NVENC, QSV, AMF, AV1 | `/api/settings/refresh-tools`, `Tools.hardware` | x |
| B5 | Encoder availability map driving preset gating | `Tools.encoders` | x |
| B6 | FFmpeg update check against gyan.dev release version | `server/ffmpeg-update.mjs` | x |
| B7 | FFmpeg update download + install into the app data folder, with progress | `ffmpeg-update.mjs` | x |

## C. Media inspection

| ID | Behaviour | Source | Native |
|----|-----------|--------|--------|
| C1 | ffprobe JSON probe → full `MediaInfo` (duration, size, bitrate, format, start time) | `server/probe.mjs`, `types.ts` | x |
| C2 | Video stream detail: codec, profile, WxH, pixfmt, fps + real fps, bitrate, frame count, rotation | `probe.mjs` | x |
| C3 | Colour metadata: colour space, transfer, primaries, range; HDR flagging | `probe.mjs`, `src/hdr.ts` | x |
| C4 | Audio stream detail: codec, sample rate, channels, layout, bitrate, language | `probe.mjs` | x |
| C5 | Chapter extraction; subtitle count; stream count | `probe.mjs` | x |
| C6 | Multi-track detection: every audio track listed with index, codec, channels, language, title | `probe.mjs` | x |
| C7 | Audio-only and image inputs recognised and handled | `MediaInfo.isAudioOnly/isImage` | ~ |
| C8 | Keyframe listing for a source, drawn on the timeline, with a snap chip that lands cuts on them | `/api/keyframes`, `Timeline.tsx` | x |
| C9 | Reject / explain unreadable files instead of failing silently | `/api/probe` | x |

## D. Project model

| ID | Behaviour | Source | Native |
|----|-----------|--------|--------|
| D1 | A project is an ordered list of clips; each clip tiles the timeline in sequence | `src/timeline.ts` | x |
| D2 | A project is a partition into fragments, each kept or cut, each with an optional label | `src/project.ts` | x |
| D3 | Fragment operations: split at playhead, keep, cut out, cut previous, invert all, append | `project.ts` | x |
| D4 | Per-fragment audio override (`track:<index>`) | `Segment.audio` | x |
| D5 | Removing / reordering clips remaps fragments so the project stays gap-free | `remapSegments` | x |
| D6 | Markers, and removing a marker | `App.tsx` | x |
| D7 | Undo / redo over cut operations | `App.tsx` | x |
| D8 | Clear every cut and marker in one action | `Ctrl+C` handler | x |
| D9 | Projects saved as JSON (clips, fragments, audio tracks, per-source tracks, export config) | `server/projects.mjs` | x |
| D10 | Project list: create, open, rename, delete, duplicate | `ProjectsPanel.tsx` | x |
| D11 | Reopen last project at launch (opt-in setting) | `AppSettings.reopenLastProject` | x |
| D12 | Per-recording cut list remembered by path in `cutlists.json` (the client writes it; the Electron build never reads it back) | `/api/cutlists` | x |
| D13 | Never copy or move source media; projects only reference paths | `ShortcutsModal` copy | x |

## E. Playback

| ID | Behaviour | Source | Native |
|----|-----------|--------|--------|
| E1 | Video + audio preview of the project timeline, playing across clip joins | `Player.tsx` | x |
| E2 | Play / pause with Space; buffering state shown | `Player.tsx` | x |
| E3 | Frame step back/forward, Shift for one second | `,` `.` | x |
| E4 | Playback rates 0.25 – 3.0 (9 steps) | `PLAYBACK_RATES` | x |
| E5 | Scrub bar with drag, current time and remaining time | `Player.tsx` | x |
| E6 | Frame-accurate seeking to an arbitrary time | `Player.tsx` | x |
| E7 | Audio track switching for the preview | `/api/media/audiotrack`, `TrackPicker.tsx` | x |
| E8 | Volume / mute | `Player.tsx` | x |
| E9 | Fullscreen / cinema display of the preview | `Player.tsx` | x |
| E10 | HEVC 1440p60 playback (the actual capture format) | — | x |

## F. Timeline

| ID | Behaviour | Source | Native |
|----|-----------|--------|--------|
| F1 | Ruler with adaptive tick spacing | `Timeline.tsx`, `TimelineScrollbar.tsx` | x |
| F2 | Filmstrip thumbnails per clip | `/api/media/filmstrip` | x |
| F3 | Audio waveform per clip | `/api/media/waveform` | x |
| F4 | Kept vs cut fragments visually distinct, with labels | `Timeline.tsx` | x |
| F5 | Playhead, click-to-seek, drag-to-scrub | `Timeline.tsx` | x |
| F6 | Zoom: scroll at pointer, `+`/`−` steps, `0` fits project | `Timeline.tsx` | x |
| F7 | Drag a fragment edge to move the cut | `Timeline.tsx` | x |
| F8 | Horizontal scrollbar; `Alt+←/→` shifts a tenth of the view | `TimelineScrollbar.tsx` | x |
| F9 | Markers rendered and selectable; Delete removes the selection | `Timeline.tsx` | x |
| F10 | Clip boundaries and offsets visible; multi-clip projects readable | `Timeline.tsx` | x |

## G. Cutting and export

| ID | Behaviour | Source | Native |
|----|-----------|--------|--------|
| G1 | Lossless cut: stream copy on keyframe boundaries, exact and instant | `tasks.mjs` `cut` | x |
| G2 | Smart render: re-encode only the frames around each cut, copy the rest | `tasks.mjs` `cut` | x |
| G3 | Re-encode: full transcode with chosen preset/quality | `tasks.mjs` `cut` | x |
| G4 | Concat: several files into one, ordered, with matching-parameter checks | `concatFiles` | x |
| G5 | Remux / container change without re-encoding | presets `copy-*` | x |
| G6 | Mux: replace or add an audio track without touching video | `tasks.mjs` `mux` | x |
| G7 | Audio modes: each recording's own track, first, all, both (one job per track), specific track, copy, transcode, none | `ExportConfig.audioMode`, `batch.ts` | x |
| G8 | Loudness normalisation | `loudnorm` option, preset `loudnorm-mp4` | x |
| G9 | Faststart: MP4 index moved to the front | `ExportConfig.faststart` | x |
| G10 | Keep extras: subtitles and chapters copied into an MKV | `ExportConfig.keepExtras` | x |
| G11 | Transitions at joins: dip / blur / wipe; scope every join, ends only, or both; configurable seconds | `ExportConfig.transition*` | x |
| G12 | Slice output: none, into N parts, or by N minutes | `sliceMode` | x |
| G13 | Scale and frame-rate overrides | `ExportOptions.scale/fps` | x |
| G14 | Hardware encoder selection per export, with software fallback | `ExportOptions.hardware` | x |
| G15 | Output as one file or one file per fragment | `ExportConfig.output` | x |
| G16 | Name template with tokens, and an output folder override | `ExportConfig.nameTemplate/outDir` | x |
| G17 | Presets: 40+ across Video (H.264, H.265, AV1, VP9, ProRes, ProRes 4444, DNxHR, hardware H.264, GIF), Remux (MP4, MKV, MOV, TS), Audio (MP3, AAC, WAV, FLAC, Opus, extract), Stills (JPEG, PNG), Utility (loudnorm) | `server/presets.mjs` | x |
| G18 | Quality semantics per preset family: CRF, ProRes profile, target size, or none | `Preset.qualityKind` | x |
| G19 | Batch export: many configurations queued at once | `src/batch.ts`, `/api/queue/batch` | x |
| G20 | Export writes only what is kept; cut fragments never reach the file | `tasks.mjs` | x |

## H. Queue

| ID | Behaviour | Source | Native |
|----|-----------|--------|--------|
| H1 | Job queue with configurable concurrency | `server/queue.mjs` | x |
| H2 | Start / pause / resume, cancel one, cancel all, clear finished | `/api/queue/*` | x |
| H3 | Reorder queued jobs | `/api/queue/reorder` | x |
| H4 | Live progress per job, plus overall counts | `/api/events` (SSE) | x |
| H5 | Per-job log, viewable after the fact | `JobLog.tsx` | x |
| H6 | Job states: queued, running, done, error, canceled, interrupted | `JobStatus` | x |
| H7 | Interrupted jobs survive a quit and can be resumed | `resume-interrupted` | x |
| H8 | Queue persisted to disk across launches | `queue.mjs` | x |
| H9 | Outputs registered with path, size, duration and sync report | `Job.outputs` | x |
| H10 | Reveal an output in Explorer, or open it | `shell:reveal` | x |
| H11 | Queue panel expands / collapses, state remembered | `queueOpen` | x |
| H12 | Failed jobs report the real FFmpeg error, not a generic one | `proc.mjs` | x |

## I. Tools beyond cutting

| ID | Behaviour | Source | Native |
|----|-----------|--------|--------|
| I1 | Analyse: silence detection, speech segments, black frames, scene changes, with suggestions | `tasks.mjs` `analyze`, `AnalyzePanel.tsx` | x |
| I2 | Proxy generation for heavy sources | `proxy` | — |
| I3 | Waveform extraction as a job | `waveformJob` | x |
| I4 | Verify output: probe the result and compare, report sync delta | `verifyOutput` | x |
| I5 | Sync compare: video vs audio duration delta with an ok/not verdict | `compareSync`, `SyncPanel.tsx` | x |
| I6 | Highlights: scan a capture into 20–60 s windows badged Rock solid / Shaky / Heavy dip | `server/highlights.mjs`, `HighlightsPanel.tsx` | x |
| I7 | Highlights: MangoHud overlay detected and excluded from scoring | `overlayRegion`, `detectOverlayWidth` | x |
| I8 | Highlights: still picture excluded; stalls treated as stalls | `FROZEN_DELTA`, `STALL_MS` | x |
| I9 | Highlights: batch export vertical shorts, `fit` (blurred fill) and `crop` layouts | `shortFilter` | x |
| I10 | Highlights: strip lifted, scaled to 1080, pinned at y=168 over a drawbox backing | `shortFilter` | x |
| I11 | Highlights: scan cached per file, reusable | cache key in `highlights.mjs` | x |
| I12 | Highlights: thumbnails per window, select all / none | `HighlightsPanel.tsx` | x |

## J. Settings and appearance

| ID | Behaviour | Source | Native |
|----|-----------|--------|--------|
| J1 | FFmpeg folder, output folder, projects folder, concurrency, last-used folder | `AppSettings` | x |
| J2 | Hardware preference, default for new exports | `AppSettings.hardware` | x |
| J3 | Accent colour from a preset palette plus a custom picker | `SettingsModal.tsx`, `src/theme.ts` | x |
| J4 | Settings persisted to disk and applied at launch | `server/config.mjs` | x |
| J5 | "Where things live" summary of data paths | `SettingsModal.tsx` | x |
| J6 | Light / dark presentation matching the current app | `styles.css` | x |

## K. Shell features

| ID | Behaviour | Source | Native |
|----|-----------|--------|--------|
| K1 | Native file dialogs: open media, open multiple files, pick a directory, pick an FFmpeg folder | `preload.cjs` | x |
| K2 | Drag-and-drop media onto the window, anywhere | `App.tsx` | x |
| K3 | External links open in the default browser; in-app navigation blocked | `main.mjs:433` | x |
| K4 | Reveal file / open file in the shell | `shell:*` IPC | x |
| K5 | About modal with version and credits ("CrossCut is made by Rhys Wyrill.") | `AboutModal.tsx` | x |
| K6 | Shortcuts reference, opened with `?`, and shown automatically on first run | `ShortcutsModal.tsx`, `seenTour` | x |
| K7 | Update check, download, and "restart to install" prompt | `electron-updater` | x |
| K8 | Quit screen: donation/support prompt in packaged builds only, suppressed by env var | `main.mjs:56`, `donation.ts` | x |

## L. Keyboard (all of it)

| ID | Keys | Action |
|----|------|--------|
| L1 | Space | Play / pause |
| L2 | `,` `.` | Frame back / forward (Shift = one second) |
| L3 | M or L | Split fragment at playhead |
| L4 | D | Cut out selected fragment |
| L5 | S | Keep selected fragment |
| L6 | F | Cut the fragment before the selected one |
| L7 | I | Invert all kept / cut |
| L8 | Delete | Remove selected marker |
| L9 | Home / End | Project start / end |
| L10 | Alt+Home / Alt+End | Start / end of the recording under the playhead |
| L11 | Alt+← / Alt+→ | Scroll a tenth of the view |
| L12 | `+` / `−` | Zoom in / out |
| L13 | 0 | Fit whole project |
| L14 | Ctrl+Z / Ctrl+Shift+Z | Undo / redo |
| L15 | Ctrl+S | Save project |
| L16 | Ctrl+C | Clear every cut and marker |
| L17 | ? | Shortcut reference |

## M. Tabs and navigation

| ID | Behaviour | Source |
|----|-----------|--------|
| M1 | Tab strip: Cuts, Projects, Export, Highlights | `TABS` | x |
| M5 | Same visual language as the Electron window: palette, type scale, control styling, 54px top bar, 234px clip rail, 356px inspector, 48px transport, queue bar | `src/styles.css`, `src/App.tsx` | x |
| M2 | Overflow menu: Convert, Join, Analyse, Sync | `MORE_TABS` | x |
| M3 | Empty states for every panel | each panel | x |
| M4 | Busy / running states that block conflicting actions | `App.tsx` | x |

---

## Definition of done for a row

1. The native app does the thing.
2. It was exercised without the Electron app running.
3. If it produces a file, the file was probed and the result inspected.
4. If it is a shortcut, the key was actually pressed.
5. Any deliberate difference is written below with a reason.

## Deliberate differences

| Area | Difference | Why |
|------|------------|-----|
| A7 | No local HTTP server; engine runs in-process | The reason for the rewrite |
| D9 | Project file format | Same folder, same name-based files and the same field names as the Electron build, so either app can open the other's projects. `tracks` round-trips but stays empty until per-source audio picking lands (D4, E7). |
| H8 | Queue stored in `queue-native.json`, not `queue.json` | Both builds can run side by side without rewriting each other's job list |
| J3 | The custom accent opens the Windows colour dialog | WPF has no in-page colour input; the palette and the stored value are the same. |
| K5 | The About credits read "CrossCut is made by Rhys Wyrill." with no repository link | Repository rule: the credits sentence is the whole credit. |
| K8 | "Packaged" means a Release build (`PACKAGED` is defined there) | There is no electron-builder packaging step in a native exe. `CROSSCUT_NO_DONATION=1` still suppresses the card. |
| K7 | The "ready to install" prompt is the About panel's `Restart and install X` button | Electron asks with a separate message box as well. The feed, the download, the checksum and the closing hand-off to the setup are the same; a second modal on top of About would be the only difference. |
| I2 | No preview-proxy job | The proxy existed only so the browser `<video>` element could play heavy recordings. The native player uses Media Foundation directly and reads the source file as it is, so there is nothing to proxy and the user never sees the feature. |
| K1 | The FFmpeg picker chooses the folder, not `ffmpeg.exe` itself | Win32's file dialog cannot return a folder and its folder dialog cannot return a file, so one dialog cannot offer both as Electron's does. The setting is a folder, and the Electron bridge strips `ffmpeg.exe` back to one anyway. |
| C7 | A still picture is refused with a reason instead of being added as a clip | The Electron probe flags `isImage`, but nothing reads the flag: the clip lands on the timeline with the zero length an image reports and cannot be cut or exported. Refusing it says what happened instead of quietly doing nothing. Audio-only sources are fully handled. |

---

## Verification log

### Analyse, Convert, Join, Sync and Verify, 2026-12-01

The last four tabs behind the More menu are now real panels. `Core/Tools.cs` ports
the four jobs from `server/tasks.mjs` — `analyze` (silencedetect / blackdetect /
`select=gt(scene,…)` with the speech complement and suggestions), `concatFiles`
(copy when the streams match, re-encode and pad to the first file otherwise),
`mux` (video stream-copied, audio copied, trimmed or atempo-stretched, with the
drift comparison) and `verifyOutputJob` (decode every frame and report what the
decoder complains about) — and each is a queue job type, so concurrency, cancel,
retry, the log and persistence all apply without a second runner.

`Controls/PresetPicker` is the shared `PresetControls.tsx` row (grouped format
list, note, resolution/frame rate, CRF or ProRes or GIF width, encoder speed,
hardware encoder, audio bitrate/stream, loudness); Convert and Join embed it.
Import groups the format list the way `optgroup` does. Analyse's buttons write
their segments into the project's cut list through the same `PushUndo` /
`Project.Normalize` / `AfterEdit` path as every other cut operation. The queue's
done rows gained the Electron panel's ✓ action, which queues a verify job for that
output, and verify rows read `no decode errors · audio in sync`.

Throwaway console harness (deleted afterwards) against synthetic FFmpeg media:

| Check | Result |
|-------|--------|
| Silence scan of a 6 s clip (3 s silence, then a tone) | one silence `0.00–3.00`, one speech block ending past 5.5 s, progress reported |
| Black scan of black/testsrc/black | `0.00–2.00`, `4.00–5.97` |
| Scene scan of testsrc → smptebars at 2 s | one change at `2.00` |
| Join two 3 s H.264 files, strategy auto | chose `copy`; 6.023 s output; both files joined |
| Join the same files, strategy encode | 6.000 s output, re-encoded |
| Join with strategy copy on mismatched sizes | refused, message says to use Encode mode |
| Compare a 3 s video with an 8 s audio file | drift `+5.000 s`, ratio `2.667`, suggestion says Stretch |
| Mux copy into MKV | video still h264, duration 8.03 s (the longer audio) |
| Mux trim into MP4 | 3.000 s, cut at the last video frame |
| Mux stretch at 8/3 | 3.028 s, audio fitted to the video |
| Verify a clean export | 0 decode errors, sync report attached |
| Verify a file with 4 KB overwritten mid-stream | `9 decode errors · first at 00-00-00-000 · [aac] channel element…` |

The real window was then rendered off screen at 1600×960 with the four panels
open (Convert with three files, Join with three files and Encode mode, Analyse
with a real silence scan behind it, Sync after a drift compare) and the PNGs
inspected. That found and fixed: a duplicated "Format" label above the preset
combo, encoder lists empty because the panel was built before the FFmpeg probe
finished (the pickers are refreshed after it), and file rows starting mid-word
when a path was shortened. `smoke.ps1` still reports ALIVE/CLOSED and the build
has no warnings.

Not exercised by hand: the Analyse apply buttons (Keep speech only, Trim head
and tail, Mark silences/black, Split into chapters) against a live project, the
folder and file pickers, the Convert and Join queue buttons end to end, the Sync
keep-original-audio checkbox, and the queue's ✓ verify button. Those paths share
the edit, dialog and queue code the earlier sections exercised.

### Window shell restyle, 2026-12-01

The window was rebuilt from `src/styles.css` and the `App.tsx` markup: 54px top bar
with the app mark, project name and `LOSSLESS VIDEO EDITOR` line; a 234px clip rail;
the stage with its radial-gradient player, 48px transport (frame steps, timecode,
volume, rate) and timeline; a 356px inspector with the four tabs and the More menu;
and the foldable queue bar. The palette is the stylesheet's own
(`#0b0c0f` / `#13151a` / `#f0a33c` …), buttons, inputs, selects, checkboxes, sliders,
scrollbars and tabs are templated to match, and the accent's darker and 14% shades
are derived the way `color-mix` does.

Checked by rendering the real window off screen to PNG at 1500×900
(`RenderTargetBitmap` of the window content, throwaway harness, deleted afterwards)
with `V:\.Is It Playable\Need for Speed Underground 2.mp4` open, on the Cuts, Export
and Projects tabs. That found and fixed:

| Problem | Fix |
|---------|-----|
| Preset combo showed `CrossCut.Core.Preset` | `Preset.ToString()` returns the label |
| No fragments on the timeline until the first edit | `OpenPathAsync` sets `Timeline.Segments` |
| Queue strip vanished when folded | it keeps the 30px bar and the summary |
| Combo values overflowed their border | the template clips its content |
| Clip rows had no part-number pill | rail rows match the Electron markup |

Not visible in an offscreen render and therefore unverified: the video surface
itself, hover/focus states, the popups behind the combo boxes and More menu, and
the window at other DPI settings. `smoke.ps1` still reports ALIVE/CLOSED.

### Markers, Settings, About, Shortcuts and the quit screen, 2026-12-01

Markers are the Electron build's model: a marker is an internal fragment
boundary, so adding one splits the fragment, deleting one joins its neighbours
(keeping either side's kept state, label and audio), and moving one moves the
cut. The timeline paints them as a blue rule with a pennant (`#7fb2ff`, white
when selected); the Cuts panel has Add marker (M), Delete marker, Clear markers
and Reset, and every fragment row now carries an editable `HH:MM:SS:FF` field on
both sides plus an editable label — the ProjectPanel markup.

The Settings window is the whole of SettingsModal.tsx: FFmpeg folder with
Browse and Re-scan plus the live tool report and hardware tags, export folder,
parallel jobs, the eight accent swatches with a custom picker, the project
folder (with the folder actually in use shown under it) and the reopen toggle.
Saving applies the accent live, moves concurrency to the queue, re-scans FFmpeg
when its folder changed, and detaches an open project from its old record when
the project folder moved. Shortcuts (?), the first-run welcome, About (click the
brand mark) and the quit screen are in-app modals over a `rgba(4,5,7,0.68)`
backdrop, not message boxes.

Throwaway harness (deleted afterwards), against
`V:\.Is It Playable\Need for Speed Underground 2.mp4`:

| Check | Result |
|-------|--------|
| Add marker at 10 s on a 0–30 s fragment | marker index 0, two kept fragments, the left half keeps its id |
| Add a second at 20 s | marker index 1; marker times `[10, 20]` |
| Add a marker 1 ms from the edge | refused (`-1`) instead of making a sliver |
| Move the first marker to 15 s | both neighbouring edges land on 15 s |
| Move it past the neighbour | clamped inside |
| Delete a marker between a cut and a kept fragment | one fragment, kept, left label kept, markers `[20]` |
| Clear cuts | one fragment covering the clip |
| Timecode | `65.5 s @60` → `00:01:05:30`, parses back; `2:05`, `12.5`, junk → 0 |
| Window with two markers | 3 fragments / 2 markers, drawn at 5:00 and 10:00, the second white |
| Quit dialog, then its Close CrossCut button | window closed (`IsLoaded` false) |

Rendered off screen at 1500×900 and inspected: the Cuts tab with two markers
and the three fragment rows, Settings, the shortcuts reference, About and the
quit screen. That found and fixed: fragment rows clipped their one-line text,
the shortcuts steps did not wrap, a second per-row toggle button, an empty
label field with no placeholder, and a duplicate custom swatch preview.

A real `WM_CLOSE` against the built exe left the window open (the quit screen
intercepted it), which is the guard doing its job.

Not exercised by hand: pressing Add marker / Delete marker / Clear markers in
the window, dragging a marker, the Delete key, the accent swatches and the
Windows colour dialog, Re-scan, the folder pickers, Save, the first-run welcome
(that settings file already has `seenTour`), the support card (Release-only),
and any DPI other than 96.

### Projects and cut lists, 2026-12-01

A throwaway harness drove `Project.Save/Load/List/Delete`, `Project.ConfigFrom/ConfigTo`
and `Cutlists.Save` against a temporary projects folder, and inspected every file
they wrote:

| Case | Result |
|------|--------|
| Save a project named `My: Project?` | writes `My Project.json`, never an id-named file |
| Rename, then save again | the old file is removed; one `Renamed.json` remains |
| Save as copy | `Renamed (2).json` with a new id; the original is untouched |
| A third project with a taken name | `Renamed (3).json`; all three records survive with unique ids |
| Load by id | finds the record and its 6 s of kept fragments |
| Export block round trip | mode, preset, container, name template, audio mode, slice parts and every option read back |
| Electron-shaped export block (`quality: null`, `container: "auto"`) | reads back instead of falling back to defaults |
| Save with a preset that has no quality | no `quality` key is written (a NaN would have thrown) |
| Delete | removes only that record; `Load` then returns null |
| Cut list | `cutlists.json` in the data folder, keyed by the recording path, `{segments, duration, updatedAt}`, camelCase segments |
| Empty cut list | forgets the path |
| Missing projects folder | created on demand |

GUI: the window opened and closed cleanly (`smoke.ps1`, ALIVE 139 MB), and a
temporary saved project in the folder was listed at start-up — the row builder,
the meta line and the export-config parse all ran without throwing. Not exercised
by hand: pressing Save/Load/Delete, ticking a project into the batch, and the
reopen-at-launch path (needs a saved project and a relaunch).

### Export engine, 2026-12-01

A throwaway harness drove `Batch.BuildJobs` and `Exporter.RunAsync` against
`V:\.Is It Playable\Need for Speed Underground 2.mp4` (2560×1440, 60 fps, HEVC,
1260 s) with a 40 s timeline keeping 0–4 s and 6–12 s (10 s of kept material in
two fragments, 4–6 s and 12–40 s cut). Every produced file was probed back:

| Case | Result |
|------|--------|
| Lossless copy | 10.027 s, 13.33 MB, sync ok |
| H.264 MP4, CRF 30, scaled to 720p | 10.021 s, 1280×720, sync ok |
| H.265 MP4, CRF 32, 720p | 10.021 s, 1280×720, sync ok |
| Smart render (source-matched HEVC) | 10.021 s, 2560×1440, sync ok |
| Dip to black, 0.5 s, both scopes | 9.521 s (one join loses the overlap), 1280×720 |
| Soft wipe, 0.5 s, joins only | 9.521 s, 1280×720 |
| One file per fragment | 4 s + 6 s, named `Harness-01/02` |
| MP3 320 | 10.032 s, no video stream |
| Animated GIF, 320 px, 10 fps | 10 s, 320×180 |
| PNG sequence | 609 frames over both spans |
| Slice into 2 parts | 5.021 s + 5.000 s |
| Remux MKV (copy) | 10.062 s, 2560×1440, streams copied |
| Encoder choice | `none`/`auto` → libx264, `nvenc` → h264_nvenc |

Queue engine in the same harness: three jobs at concurrency 2 → all `Done` with
one output each; `queue-native.json` written with concurrency and job states;
cancel moved a queued job to `Canceled`; retry requeued it; clear removed the
finished jobs and kept the queued one.

Not covered by that harness: the GUI itself (panel wiring, buttons, drag and
drop), ProRes/DNxHR/AV1/VP9/WAV/FLAC/Opus/JPEG presets, blur transitions, timed
slicing, loudness normalisation, subtitle/chapter carry-over, and an actual
NVENC encode.

### Export speed, 2026-12-02

A lossless export was slower than the Electron build (3m27s against 2m13s for the
same project). Two things cost the time. The keyframe snap listed every keyframe in
the recording: `KeyframeBeforeAsync` passed its window's *span* where
`ScanKeyframesAsync` expects the window's *end*, so the stretch came out negative
and the scan silently widened to the whole file — 86.8 s on a 66-minute capture,
and still running after five minutes on a 6-hour one. An inverted window is now
refused rather than read whole, and the call passes a real start and end.

Measured on the user's own project (`V:\.TRW\#1140 Gone Home.mp4`, one kept span
58.0–4036.99 s, 5,400,899,687 bytes written):

| Step | Before | After |
|------|--------|-------|
| Keyframe snap (windowed) | 66.9 s | 0.66 s |
| Copy 5.4 GB to the output | 10.2 s at 716x | 10.2 s at 716x |
| Whole export | 3m34s | 11.0 s |
| Electron, same job | 2m13s | — |

A one-piece export is written straight to its output path instead of through the
cache, and the queue row now carries FFmpeg's `speed=` and a per-step "45s left"
estimate the way the Electron panel does.

### Audio and transitions, 2026-12-02

Two export bugs, both reproduced by running the exporter on the user's own file:

- The track picked beside a recording on the timeline — the one the preview plays
  — never reached the export unless the audio menu said "Each recording's own
  track". The menu defaults to "Track 1", which maps FFmpeg's first audio stream,
  so a recording cut with track 2 exported track 1. `PieceAudioMap` now lets the
  recording's own pick win over that default, and picking a track on the timeline
  moves the export menu to the matching track ("each recording's own track" when
  the recordings disagree).
- Transitions were only built in Encode mode: Smart and Lossless returned null
  from `TransitionKind` and said nothing, so a chosen fade, wipe or blur was
  silently dropped. Smart now re-encodes the pieces with the source-matched
  preset, and a lossless export that asks for a transition encodes from the
  source instead of copying, which the job log states.

Harness on `V:\.TRW\#1140 Gone Home.mp4`, two 10 s kept spans, 0.5 s dip:

| Case | Before | After |
|------|--------|-------|
| Encode, dip | 19.521 s, "dip transitions across 1 join(s)" | unchanged |
| Smart, dip | 20.021 s, no transition | 19.521 s, applied |
| Lossless, dip | 20.032 s, no transition | 19.521 s, applied over copied footage |
| Lossless, track 2 picked, menu on "Track 1" | source track 1's audio | source track 2's audio (md5 match) |

### Smart render copies what it can, 2026-12-02

Smart render re-encoded every piece. In `server/tasks.mjs` it does not: `copyAllowed`
asks whether the cut already sits on a video keyframe (`isOnKeyframe`, 0.12 s) and
`renderPiece` copies that piece instead of encoding it, so a cut list made on
keyframes exports at copy speed with the smart preset. That path is now ported:
a piece is copied when its start is within 0.12 s of a keyframe and it keeps the
export's own audio track, and encoded with the source-matched preset otherwise.
Copied pieces are written as Matroska parts beside the encoded ones and the join
asks for `-tag:v hev1` when the source is HEVC — the tag that lets one MP4 track
carry two parameter-set families, as `hevcTagArgs` notes.

Measured on the same 66-minute 1440p60 HEVC file, 60 one-minute cuts (59 joins):

| Cut starts | Pieces | Wall |
|------------|--------|------|
| On keyframes (2 s GOP) | 60 copied | **55 s** at 555x |
| Off keyframes | 60 re-encoded | 48 s for 3 s of kept footage |

Output from the copy run: `hev1`, Main profile, 2560×1440 60 fps, 3601.7 s (the
0.12 s seek allowance per copied piece is the same drift the Electron build has),
−27 ms A/V drift, no decoder errors in 11 s windows either side of joins at 55 s
and 1195 s.

The rest of the Electron cache housekeeping is in too (`server/media.mjs`):
`pruneCaches` keeps 6,000 timeline stills and 4,000 waveform reads, and
`sweepTemp` clears per-export span folders older than three hours. Both run off
the startup path and work inside the folders this build already uses.

The encoder picker now reads the way `PresetControls.tsx` does — Automatic,
Software (best quality), NVIDIA NVENC, Intel Quick Sync, AMD AMF — instead of the
raw `auto`/`none`/`nvenc` keys, and the redo tooltip names Ctrl+Y as well as
Ctrl+Shift+Z, both of which already worked.

### Transitions over copied footage, 2026-12-02

A lossless export that asked for a transition re-encoded every kept frame, which
is why a one-hour cut list estimated fifty minutes where the Electron build
finished in 2m16s. CrossCut now runs the same pass as `cutWithTransitions` in
`server/tasks.mjs`: each kept range is planned as chunks, only the split second
around a cut (and the run-up to the next keyframe) is encoded, and everything
else is a stream copy.

- Every span is written as MPEG-TS. Joining an encoded blend with copied MP4
  footage in one file makes the decoder apply the blend's parameter sets to the
  copied footage, which corrupts every frame after the first transition.
- Audio is taken per span as 24-bit PCM and spliced sample to sample in the join,
  so one AAC encoder covers the cut. Windows' own `aac_mf` is tried first, the
  bundled `aac` is the fallback. Each span's audio is extracted on its own, half a
  second before the span, and trimmed to the exact sample: seeking straight at a
  span leaves the first AAC frame unreconstructed, which is audible as a pop at
  every seam (see below).
- Spans whose start falls inside a GOP get a `fill` chunk: the frames up to the
  next keyframe are encoded, so the cut keeps its exact length instead of
  snapping back to the previous keyframe.
- A dip is a fade-out chunk plus a fade-in chunk, so it does not shorten the
  cut; a blur or wipe overlaps the two sides, so the result is 0.5 s shorter per
  join at a 0.5 s transition.

Measured on `V:\.TRW\#1140 Gone Home.mp4` (4040 s, 2560×1440 HEVC 60 fps, AAC
48 kHz stereo) with one kept span per recording-minute across the whole file, so
the plan carries as many joins as a real cut list:

| Case | Kept | Joins | Spans | Spans copied | Wall |
|------|------|-------|-------|--------------|------|
| Lossless, dip | 60 min | 59 | 240 | 120 | 5m10s |
| Lossless, blur | 8 min | 59 | 181 | 60 | 4m10s |
| Lossless, dip | 24 min | 7 | 32 | 8 | 1m15s |
| Lossless, blur | 24 min | 7 | 25 | 8 | 51 s |

Per join the pass costs about two chunk encodes; the rest of the timeline copies
at 600–700x realtime, which is the Electron figure for the same work. Every
output was probed and frame-checked:

| Check | Result |
|-------|--------|
| Output length, 60 min dip | 3600.000 s against 3600 expected, 0 s drift |
| Output length, 8 min blur | 450.517 s against 450.5 expected (59 × 0.5 s overlap) |
| A/V sync | `ok`, 0 ms (dip) and −17 ms (blur) |
| Frame at each dip join | mean luma 16/255 (limited-range black) at 60.00 s, 120.00 s, 180.00 s, 3540.00 s; 19.8 one tenth of a second before and 16.6 after, so the fade is really in the file |
| Frame at each blur join | `blurdetect` 18–24 against 3.9 mid-cut |
| Decoder errors | none in a 15 s decode window on either side of a dip, or a 4 s window either side of a blur |

The export panel's transition hint says the same thing: the split second either
side of each point is re-encoded, everything else is still copied.

### The click at every seam, 2026-12-02

A transitioned export popped at each seam. The splice was not the problem — the
PCM spans were already sample-continuous — the decode was: `-ss` straight at a
span start (a keyframe, for a copied span) gives AAC no frame to overlap with, so
about one frame (21 ms) at the head of every span came out wrong. The joiner then
played that garbage against the previous span's clean tail.

Measured on the shipped job (`#1140 Gone Home`, one kept span, wipe, 0.5 s): the
first copied span begins at source 60.0 s, which is 1.586 s into the output. The
exported samples differed from a continuous decode by up to 12,000 (37% FS) at
that sample, settling over one AAC frame. With half a second of decoder pre-roll
and an `atrim` back to the exact sample the same comparison is 38 (0.1% FS), i.e.
encoder noise.

| Check | Before | After |
|-------|--------|-------|
| Residual at the 1.586 s seam | 12,873 RMS, 11,306 peak | 38 RMS, 38 peak |
| Largest sample-step residual in the first 3 s | 10,880 at 1.586 s | 463 at 0.829 s (music) |
| Re-encoded / copied / dip spans, tone source | clean | clean (step stays at the tone's own 237) |
| Blur and wipe crossfades | cold start on both inputs | both sides pre-rolled too |
| A/V drift, shipped job | −2 ms | −2 ms |

The extra audio read is the one cost: the shipped job went from 46 s to 61 s on
the same machine (a 66-minute span is decoded twice, once for video copy and once
for its audio). The 60-minute/59-join pass is unaffected in kind, just the same
few seconds of extra decode per kept range.

That cost was measured again on 2026-12-02 and kept. On a 66-minute cut the
transitioned export lands about 16 s behind the copy-only one — roughly a minute
of export per hour of footage, which is the accepted price for a seam that does
not pop. The alternative was tried and dropped: taking a long span's audio on the
video copy's own demuxer, with its first tenth of a second rebuilt from a primed
read and spliced back. It does remove the second read, but it was not reliably
faster here. Warm, the primed audio pass costs about 5.6 s and the extra PCM the
ride-along writes costs about the same; cold, the same job swung between 44 s and
97 s for both variants depending on how much of the 5.5 GB source was still in
page cache. A second read that can be measured is worth more than a splice that
could be slower on a slower disk.

### Queue rows, 2026-12-02

The export meter follows the accent while a job runs, turns green when it finishes
and red when it fails, as `.status-done` and `.status-error` do in `styles.css`.
`ExportProgress` carries the step, the speed and the estimate, `QueueJob` keeps
them, and stage names match `tasks.mjs`: "Cutting piece 1/2", "Fading each cut",
"Wiping each cut", "Blurring each cut", "Joining pieces (copy)", "Joining parts".

A preview-audio read cancelled by a seek or a track switch used to escape the
`async void` refresh handler and surface as "A task was canceled" over the whole
window — more likely while an export kept the disk busy. The handler now treats it
as the routine cancellation it is, and the window-level handler ignores cancel
exceptions instead of interrupting the user with them.

Harness (`Core/Exporter.RunAsync`, 40 s source, 2 s GOP), every output probed back:

| Case | Result |
|------|--------|
| Lossless, one span 3.4–17.9 s | 15.936 s, snapped to 2.0 s, 0.2 s wall |
| Lossless, two spans 3.4–8.1 and 12.2–18.7 s | 12.843 s joined, 0.3 s wall |
| H.264 encode, one span 3–13 s | 10.000 s, 0.4 s wall |

### Highlights, 2026-12-01

`Core/Highlights.cs` is the port of `server/highlights.mjs`: the 320×180 grey
scan, repeat-frame frametimes, overlay band detection and removal, the 20–60 s
window ranking with its three badges, the per-file scan cache, the two vertical
filter graphs and the thumbnail renderer. `QueueJob` gained `Source`,
`ForceScan`, `Short` and `Result`, and `JobQueue` now runs `highlights` and
`short` jobs beside the export jobs, unchanged in concurrency, cancel, retry and
persistence (a finished scan keeps its windows in `queue-native.json` the same
way Electron keeps `job.result`).

Engine runs, with every output probed back:

| Case | Result |
|------|--------|
| Real capture, `V:\.Is It Playable\Need for Speed Underground 2.mp4` (2560×1440, 60 fps, HEVC, 1260 s) | 12 windows — 4 rock solid, 4 shaky, 4 heavy dip; cap 30 fps; overlay detected at x=652, w=1030, h=80; 122 s of still picture left out |
| Same file, scan not forced | previous scan reused from the cache, identical windows and stats |
| Synthetic 1080p60 clip with per-frame noise | cap 60 fps; one solid 20–60 s window reading 60 fps, 60 fps 1% low |
| Synthetic clip with a near-still picture | framerate recovered as 20 fps through the gaps, window still badged solid |
| Vertical `fit` export of a real 60 s window | 1080×1920, 60.00 s, AAC 192k, 38.5 MB |
| Vertical `crop` export | 1080×1920, 57.00 s, AAC 192k |
| `fit` frame inspected | blurred fill above and below, whole frame at full width, MangoHud strip lifted out and pinned at y=168 over its black backing |
| Thumbnail for a window | rendered and cached as a 240 px JPEG |

GUI: the window was rendered off screen to PNG at 1600×1000 with a stubbed scan
result on the real recording. The layout, mode cards, scan and re-scan buttons,
the three stat cards, the frozen-picture line, the three badge groups and four
rows with thumbnails pulled from the actual file all drew correctly.

Not exercised by hand: pressing Scan / Scan again / Export, the All / None and
row checkboxes, the Log button, the queue rows for a scan and a short job, and
the panel's appearance at other DPI settings.

### Window placement, icons, per-fragment audio, keyframe-snapped copies, 2026-12-01

`Core/WindowPlacement.cs` writes `data\window.json` beside the exe (the same
file the Electron build kept in `%APPDATA%\CrossCut\data`)
the Electron build writes (`x`, `y`, `width`, `height`, `maximized`) and clamps
it to the monitors that exist now, so a window dragged off a disconnected screen
comes back. `App.xaml.cs` sets the AppUserModelID `com.crosscut.app` the Electron
`main.mjs` sets, and both the exe and the window use the shipped icon. The Cuts
panel grows a per-fragment audio picker when the source has more than one audio
track, exactly where the Electron panel shows its select: `same as the export`
plus one entry per track, and a switched fragment re-encodes on its own
(`track:<index>` in the request, `PieceAudioMap` per piece).

`Probe.KeyframesAsync` lists video keyframes from the packet flags, and the
lossless exporter now snaps each copied part back to the keyframe at or before
its cut. This fixed a real export bug: with an input-side seek and
`-avoid_negative_ts make_zero`, a 1 s cut at 1 s came out 2 s long and a part
starting at 30 s could carry a whole minute of leading footage, which then
desynced the audio and dragged the join out.

Harness runs, every output probed back:

| Case | Result |
|------|--------|
| Saved rectangle on a live monitor | kept as `200,120 1400x900` |
| Tiny rectangle `320x200` | grown to the 1180×720 minimum |
| Rectangle at `x=60000` | pulled back to `720,232` |
| Rectangle at `x=40000` | clamped to `1920×1032` |
| `window.json` round trip | written and read back as `40,60 1300x780`, original file restored |
| Text file tagged with two chapters and an SRT | 2 chapters read, 1 subtitle stream, 4 streams counted |
| 160×90 clip with two audio tracks, keyframe every 0.5 s | keyframes `0.00, 0.50, 1.00, 1.50` |
| Same clip, fragments 0–1 s (track 1) and 1–2 s (track 2), lossless | 2.023 s, silence measured at `1.02–2.02 s` |
| Lossless cut 0.7–1.2 s (inside a GOP) | log says `started at 0.5s instead`, output 0.720 s |
| Real capture `Need for Speed Underground 2.mp4`, lossless 30–90 s and 200–260 s | 120.021 s, both parts copied |

GUI: the window was rendered off screen at 1500×900 with the real two-track
recording opened through `OpenPathAsync` and a marker at 1 s. Both fragment rows
drew the audio picker reading `same as the export`, and the Audio block listed
`track 1 · aac · 1ch` and `track 2 · aac · 2ch`.

Not exercised by hand: the restored window on a second launch (the save and the
clamp were tested directly, the app was not closed and reopened), taskbar
grouping appearance, choosing another audio track from a fragment picker, and
the keyframe snap on the timeline (C8 is engine-only so far).

### Timeline snap, multi-file open and single instance, 2026-12-01

The rest of the timeline row landed. `Probe.KeyframesAsync` already listed a
source's keyframes; the timeline now draws them as ticks along the bottom of the
clip band, and the zoombar carries the Electron build's `snap` chip. With it on
(default), every dragged time — the playhead, a marker, a fragment edge — sticks
to the playhead, a fragment edge or a keyframe within nine pixels, the rule in
`src/components/Timeline.tsx`. `Core/Snap.cs` holds the arithmetic so the window
and the exporter share it, and the exporter still snaps a copied span back to a
keyframe as a safety net when snap is off.

Opening is now the Electron `openFiles`: the dialog takes several files, the
window accepts a drop of any number, a recording already on the timeline is not
added twice (the playhead jumps to where it starts instead), a file that cannot
be read is reported and skipped, new recordings go on the end and the cut list
extends over them. A second launch of the exe now signals the running copy, which
restores itself from the taskbar and takes the foreground, then exits.

Throwaway harness (deleted afterwards), three synthetic 3 s / 3 s / 2 s clips
with a keyframe every 0.5 s:

| Case | Result |
|------|--------|
| Nearest keyframe inside and outside the tolerance | `0.5` chosen at 0.52; nothing at 0.7 |
| Snap range | candidate at 10.0 wins at 10.4 with a wide tolerance, ignored with a narrow one; a time below the minimum is clamped to it |
| Kept fragment, then a clip appended | one kept fragment `0-25` |
| Cut fragment, then a clip appended | `0-10` cut, `10-25` kept |
| Open a.mp4 + b.mp4 together | 2 clips, 6 s, one kept fragment `0-6`, playhead 0 (empty timeline) |
| Keyframes on the timeline | 12 marks from both clips |
| Snap at 3.48 s | `3.5 s`; 3.2 s stays 3.2 s; with the chip off 3.48 s stays 3.48 s |
| Append c.mp4 | 3 clips, 8 s, one kept fragment `0-8`, playhead `6 s` |
| Open c.mp4 again | still 3 clips, playhead back to `6 s` |
| Second launch against the built exe | first process alive, second exited, one CrossCut process, title `CrossCut` |

The window was rendered off screen at 1500×900 after those calls and inspected:
the clip rail lists the three parts with their time ranges, the band shows the
keyframe ticks, the single kept fragment reads `Kept · 0:08`, the `snap` chip is
ticked and the toast says `c.mp4 is already on the timeline`. That render caught
two real faults, both fixed: the chip's initial checked state fires its handler
while the XAML is still loading (the timeline did not exist yet, and the app
crashed on launch), and the multi-file open switched to the tab id `project`
when the native tab is `projects`, leaving the placeholder panel up.

Not exercised by hand: dropping files on the window with Explorer, picking
several files in the dialog, snap ticks on a real hour-long capture, and the
window actually coming to the front on the second launch (only the process
behaviour was observed).

### Preview playback: audio tracks, rail drag and cinema, 2026-12-01

The preview now matches `Player.tsx` instead of only playing the file's default
audio track. `Core/PreviewAudio.cs` writes the chosen track out in ten-minute
windows into `data\cache\audiotracks` beside the exe, keyed by path, size,
modified time, track and window — the same shape as `/api/media/audiotrack`. An
AAC track is copied, anything else becomes 160k AAC. The transport carries a
microphone button (`TrackPicker`'s list, `Batch.DescribeTrack`'s wording) that
appears only when the recording under the playhead has more than one track; the
choice is stored in `ProjectDoc.Tracks`, which was already part of the saved
project JSON. A second, invisible `MediaElement` plays the pulled-out track, the
picture is muted only once that track is really playing, the 80 ms ticker keeps
the two aligned across seeks, and volume, mute and rate apply to both. Choosing
the first track stops the extra audio and gives the picture its own sound back.

The rail under the timeline now holds the picture while it is dragged and lands
it on release (`holdSeek` in `Player.tsx`), and `F11` / `⤢` / `Esc` give a cinema
view: top bar, rail, inspector, transport, timeline and queue hidden, window
maximised, a hint in the corner, and everything restored on the way out.
`Buffering…` replaces the codec line while the picture stalls.

Four faults were found by exercising it and fixed:

| Fault | Cause |
|-------|-------|
| Play after a seek restarted at the top of the file | `MediaElement` resumes from its own clock, so the playhead is set again right after `Play()` |
| Seeking into another recording landed at 0:00 | the seek was issued before the new source opened; `OnMediaOpened` now repeats it |
| Shift+`,` jumped a frame and Shift+`.` did nothing | the old handler stepped twice for comma and ignored Shift for period; both now step one second, as `App.tsx` does |
| Arrow keys did not step at all, Ctrl+Y did not redo | added, with Shift for one second and Alt+←/→ for panning kept |

Throwaway harness (deleted afterwards), a 12 s two-track H.264/AAC file and an
8 s H.264/MP3 file:

| Case | Result |
|------|--------|
| Two audio tracks probed | `1:aac:eng`, `2:aac:spa` |
| Copy the second AAC track | 12.00 s file, audio only, cache reused on a second call |
| Convert the MP3 track | AAC, 8.00 s |
| Rail drag | playhead `5.000`, picture still `0.000` |
| Rail release | picture lands on `6.000` |
| Track picker with two tracks | visible, starting on `1` |
| Choose track 2 | file written, opened after 200 ms, picture muted, audio at `6.00` with the picture at `6.00` |
| Choose track 1 again | picture unmuted, extra audio cleared, button back to `1` |
| One frame at 30 fps | `0.03333 s` |
| Rate 3.0× then 1.0× | applied to the picture |
| Volume 0.4, then mute | `0.40`, then `0.00` |
| Append a second recording and play from 11.4 s | crossed into clip 1 and the playhead carried on past the join |
| Cinema on | rail `0`, top bar `0`, transport and timeline hidden, maximised, hint shown |
| Cinema off | rail `234`, top bar `54`, bars back, window `Normal` |

The window was rendered off screen at 1500×900 with both recordings and the
second track selected: the transport fits `🎙 2`, `⤢`, `keeps 0:20` and the codec
readout without crowding, and the rail lists both parts with their ranges.

Sound was since confirmed audible on the owner's machine with the second track
selected. Not exercised: switching tracks while playing for longer than a few
seconds, HEVC (E10), a slow enough file to see the buffering line, and any of it
with a real mouse on a non-96 DPI screen.

### Filmstrip and waveform on the timeline, 2026-12-01

The timeline now shows what it is cutting, not just where the cuts are. The row
above the ruler is a strip of stills; the band under the fragments is the
recording's sound. `Core/TimelineCache.cs` does both: one still per cell at
160×90 (drawn `object-fit: cover`, so cells of any width stay undistorted) and
per-bucket peaks decoded to 4 kHz mono through `Ffmpeg.ReadBytesAsync`, the same
windowed reads `filmstrip()` and `waveformWindow()` make in `server/media.mjs`.
Long windows over an hour fall back to 1 kHz so a three-hour project cannot cost
hundreds of megabytes.

Only the visible window is read, once the view has settled for 240 ms, per
recording the window touches; peaks are stitched back onto project time so the
drawing stays aligned with the ruler. Everything lands in
`data\cache\timeline` beside the exe, keyed by file signature, so panning
back over a stretch is instant. The timeline grew from 140 to 210 px to hold the
strip, ruler, clip band, fragments and waveform.

Throwaway harness (deleted afterwards), one 40 s H.264/AAC file:

| Case | Result |
|------|--------|
| One still at 5 s | 160×90, frozen for reuse from another thread |
| Peaks for 20 s in 400 buckets | 400 values, peak `0.129` |
| Same peaks again | identical, from the cache |
| Open the file in the window | 7 stills after 300 ms, waveform of 4000 peaks |
| Still times | inside the 40 s window |
| Zoom to 10 s | strip read again at `0.7, 2.1, 3.6, 5.0, 6.4, 7.9, 9.3` |

Both windows were rendered off screen at 1500×900 and inspected: the strip tiles
across the whole width, the waveform sits under the fragments, and the ruler and
fragment bands keep their places. That render caught one fault, now fixed: the
frame files were written with a `.part` suffix, which FFmpeg cannot map to an
output format, so every still was null until `-f image2` was added.

Not exercised: a real capture's strip and waveform (the harness file is a
synthetic test pattern at 320×180) and waveform detail on speech. The cost of a
fresh strip after a long pan is addressed in the next entry.

### Clip order, boundary drags and cheaper stills, 2026-12-01

Recordings can now be reordered and removed from the rail the way `App.tsx`
does it. Each row carries `↑`, `↓` and `✕`, and the clip band on the timeline
takes a drag: press one recording's band, drop it on another's place, and the
drop indicator shows where it will land. `Project.Remap` ports
`remapSegments` — every fragment is carried across by matching recording, then
re-tiled over the new duration — so a cut stays inside its own recording and
the project never gains a gap. The preview follows whatever recording is under
the playhead afterwards, and removing the last recording returns the window to
its empty stage.

The strip of stills got cheaper. Frames are now taken on a fixed grid inside
each recording (`TimelineCache.Grid`, whole numbers of seconds) rather than at
"one per cell of this view", and an extraction already running is shared by any
reader that asks for the same frame. A one-second pan therefore lands on frames
already on disk instead of taking a fresh set.

Two faults were found by exercising it:

| Fault | Cause |
|-------|-------|
| Dragging a fragment boundary *made* a cut instead of moving it | only the dragged side of the boundary was moved, so the gap was filled with a new kept fragment; both sides now move together, and the project's own ends are not draggable, as in `Timeline.tsx` |
| The strip drew fewer stills than the cells it had room for | the grid was rounded up to the next whole second; it is now the nearest step, so a ten-second view at 890 px gets ten stills |

Throwaway harness (deleted afterwards), a 6 s red clip and a 4 s blue clip:

| Case | Result |
|------|--------|
| Remap a 6 s + 4 s project into 4 s + 6 s | `keep 0-4 keep 4-6 cut 6-8 keep 8-10`, kept total 8.00 s |
| Remove the first recording | `keep 0-2 cut 2-4 keep 4-6` |
| Remove them all | no fragments |
| Move the second recording earlier | rail, timeline and preview all read `b.mp4, a.mp4`; the cut moved from 2-4 s to 6-8 s |
| Drag the clip band onto the other's place, then back | order changed both ways |
| Split at 5 s, drag the boundary to 6 s | `keep 0-6 keep 6-10` |
| Drag the other edge back to 3 s | `keep 0-3 keep 3-10` |
| Hit-test the boundary | found as the left fragment's end; the project start found as a start |
| Full 10 s view | 10 stills at `0.5 … 9.5`, both ends covered |
| Pan to 1-9 s | **0 new thumbnails**, 8 stills at `1.5 … 8.5` |
| Remove one, then the last recording | 1 clip of 4 s, then the empty stage with `Nothing loaded` |

Both states were rendered off screen at 1500×900: the rail shows each recording
with its arrows and remove button (arrows disabled at the ends), the strip is red
for the first recording and blue for the second with the boundary at 6 s, and the
empty state matches the launch window.

Not exercised with a real mouse: dragging a band or a boundary (the control's
hit test and the window's handler were called directly), and reordering while
playing.

### Scrollbar, audio-only inputs and the export options, 2026-12-01

The rail under the timeline gained the two page chevrons `TimelineScrollbar.tsx`
has, disabled at either end of the project, and the focused rail now takes
PageUp / PageDown (`RailControl.Page`), which pages a screen and carries the
playhead with it. `Alt+←/→` and both chevrons share one `MainWindow.ScrollView`
call, so the clamping at both ends is the same clamp.

Audio-only sources are handled end to end: the file opens as a clip, the
timeline draws its waveform and no filmstrip cells, and an audio preset writes
the audio with no video stream. A still picture is refused with its reason (the
probe labels it `isImage`) rather than becoming a zero-length clip — see the
deliberate differences.

The export panel gained the missing Audio stream choice (`Keep as is`,
`Stream copy`, `None`), which is what makes the copy / none audio paths
reachable at all. Four faults were found by running the options against real
files:

| Fault | Cause |
|-------|-------|
| `All tracks in one file` wrote only the first track | the join pass used FFmpeg's default stream selection; it now maps `0:v:0? 0:a?`, plus `0:s?` when extras are kept |
| Faststart dropped every stream but the first of each kind | the faststart remux selected defaults; it now maps `0` |
| Keeping extras copied subtitles but produced no chapters | the concat demuxer carries no chapter list; the finished MKV is now remuxed with one chapter per kept fragment, named from its label |
| An `automatic` hardware preset failed where the GPU cannot encode | `ffmpeg -encoders` lists NVENC / QSV / AMF on every build; one frame is now encoded through the chosen encoder first, and the export falls back to software when it will not start |

Throwaway harness (deleted afterwards) against synthetic media: a 6 s H.264
320×180 clip with two AAC tracks, a 4 s silent clip, a 5 s audio-only file, and
an MKV carrying a subtitle track and two chapters.

| Case | Result |
|------|--------|
| Mux audio into a silent video | one audio track; video still h264 320×180 |
| Mux keeping the original track | two audio tracks; video stream untouched |
| Audio mode `first`, `track:1`, `clip` | one job, one audio track each |
| Audio mode `all` | one file carrying both tracks |
| Audio mode `both` | two jobs, one track each, named `… - audio 01` / `… - audio 02` |
| Audio stream `none` / `copy` | no audio stream / the source aac passed through |
| Loudness normalise | measured at −16 LUFS ±2.5, clearly away from the source level |
| Faststart | `moov` before `mdat`; without it, after |
| Keep extras (MKV) | subtitle stream present, two chapters named from the fragment labels; ignored for MP4 |
| Transitions dip / blur / wipe, 0.5 s | 3.50 s from two 2 s fragments, all three kinds |
| Slice into 3 parts | three ~2.00 s files, numbered names |
| Slice by minutes | two files from 6 s at 0.05 min |
| Scale 120, frame rate 15 | 213×120, 15 fps |
| Encoder software / automatic / family without hardware / unusable NVENC | libx264 / libx264 / libvpx-vp9 / fell back to software and wrote the file |
| One file per fragment | two files, each named from its label |
| Name template and folder | `fidelity - intro - 01.mp4` and `… - outro - 02.mp4` in the chosen folder; a merged export keeps only the project name |
| Every preset (24) | each wrote its file, or a numbered frame folder for the stills; each probed |
| Quality | ProRes 0 vs 4 and GIF 160 vs 480 change the file; DNxHR ignores the value |
| Batch | five jobs from three configurations (both audio, two slices, one file per fragment) all finished |
| Audio-only file | opened as a second clip, waveform drawn, no filmstrip, mp3 export has audio and no video |
| Still picture | refused with “a still picture has no length to cut”; the timeline kept its clips |
| Rail paging | chevrons enable / disable at the ends; `Alt+→` clamps at both ends; PageDown and PageUp move exactly one screen |

The window was rendered off screen at 1600×960 and inspected: the ‹ and › sit
against the rail, the back chevron dim at the project start with the forward one
live.

Not exercised: a physical `Alt+→` or PageDown press (the handlers were called
directly), the Export panel's own combos (the harness built its configurations
the way `ReadConfig` does), and a hardware encoder that actually works — this
machine lists NVENC but the GPU refuses to start it, so the fallback path is
the one that was exercised. `smoke.ps1` still reports ALIVE → CLOSED.

### Queue rows (H1–H11)

Throwaway harness (deleted afterwards) driving the real `JobQueue` and the real
window, with a hand-written `queue-native.json` in place before the queue was
first touched:

| Case | Result |
|------|--------|
| A job stored as `Running`, another as `Queued`, a third finished | loaded as Interrupted / Queued / Done, exactly as the file said |
| Resume interrupted | the interrupted job requeued, ran, and left a real file; the queued one ran too |
| Start with the queue paused | nothing started; Start began the first job |
| Pause mid-run | the job in hand finished, the next stayed Queued |
| Cancel queued / cancel running / cancel all | each dropped its jobs to Canceled and stopped the active FFmpeg process |
| Clear finished | removed done, failed, canceled and interrupted jobs, kept the waiting ones |
| Reorder (queue API and the row's ▴ / ▾) | the list order changed and the runner took the first row first |
| Live progress | samples strictly between 0 and 100 plus 100 at the end; overall counts added up |
| Per-job log | FFmpeg's `Stream mapping` and stage lines kept on the job, written to `queue-native.json`, shown in the log dialog under its job, status and elapsed time |
| Start / Pause button | one button that reads Start disabled with nothing waiting, Pause while running, and Cancel all lights up with it |
| Reveal / verify links and the ≡ log glyph | present on a finished row; the running job's ✕ is disabled instead of hidden |
| Empty strip | "Nothing queued." and where jobs come from |
| Chevron fold | strip collapsed and reopened, `queueOpen` written to settings, a fresh window opened folded |

The panel was rendered off screen at 1600×960 and inspected, folded and with the
interrupted banner showing.

The exporter now puts FFmpeg's own output on the job as `proc.mjs` does
(`onLog: (line) => ctx.log(line)`), skipping only the lines FFmpeg rewrites many
times a second (`frame=`, `size=`), so a job's log reads like the Electron one
without a wall of progress meters.

Not exercised: an Explorer window actually opening (the reveal path is wired and
its buttons are drawn, but the shell was never asked to show one), and a job
that fails with a real FFmpeg error (H12) — the log would now carry the lines,
but a failure was not induced to watch it.

### Legacy data, the waveform job and the release exe, 2026-12-01

Three gaps closed. `AppPaths.MigrateLegacyData` copies `%APPDATA%\Cutwright\data`
(and the older `%APPDATA%\CrossCut\data`, minus its rebuildable cache) into
the app's `data` folder beside the exe once, at startup before anything reads settings, and
never touches a folder that already exists — `main.mjs`'s own rule. The queue
gained a `waveform` job: it probes the recording, decodes the whole file once
into the timeline cache (4000 points, chosen track) and logs the point count, so
concurrency, cancel, retry, the log and the queue panel all apply without a
second runner. Over a single-recording project the zoombar now carries
`build full waveform` past 30 minutes (App.tsx's `MAX_WAVE_SPAN`), says
`reading audio…` while the job runs, and labels the result `overview` past
150 s (`OVERVIEW_SPAN`), when the timeline draws the built file instead of
decoding its window again. The caption's maximise button now flips to Restore
while the window is maximised, as `WindowControls` does.

Engine harness (deleted afterwards) against a real 2000 s, −18 dB sine:

| Case | Result |
|------|--------|
| Old `Cutwright\data` present, app data absent | settings and nested `projects` file copied |
| Old folder present, app data already there | copied nothing and left the newer file alone |
| No old folder | nothing created |
| Overview before any job | none |
| Queue a waveform job and start it | Done, progress 100, log `Waveform overview built with 4000 points` |
| Timeline read of the built overview | 4000 points, peak `0.126` (the source's −18 dB), both immediately and after a reload |
| Same file, another track | a different read, so no overview is found |
| A video with no audio | `Error: This clip has no audio to draw` |

The real window was then driven off screen through the same job on a fresh
recording (so nothing was cached beforehand): the 2000 s view showed the button,
clicking it queued `Waveform · …`, the job finished, the button disappeared and
the zoombar read `overview`; the timeline held 4000 peaks over the whole project
instead of the window read. The window was rendered at 1500×900 and inspected —
the zoombar reads `33:20 0:00 overview` beside the snap chip, the waveform draws
across the whole rail, and the toast says `Reading the full waveform in the
background`.

`dotnet publish -c Release` produces exactly one 66 MB self-contained
`CrossCut.exe`; started from that folder it opened a window titled `CrossCut`
and closed cleanly, with no runtime installed for it. `smoke.ps1` still reports
ALIVE → CLOSED and the Debug build has no warnings.

Not exercised: the maximised glyph flip (the window was never maximised), the
cancel path of a waveform job (it finished in a second), and the taskbar icon
and grouping (both were finished in the next entry).

### Window chrome, app identity and the shell, 2026-12-01

Five rows finished. `App.SetAppIdentity` is now its own step, called first in
`OnStartup`, so the process carries `com.crosscut.app`; the caption's maximise
button flips to Restore both on `StateChanged` and directly from its own click
(a hidden window does not raise the event promptly). `Core/Links.cs` is the one
place shell targets go: `Open` refuses anything that is not http(s), `Reveal`
selects a file (or opens a folder), `OpenPath` hands a path over, and the log
dialog and queue rows now reveal through it instead of a second copy of the
same code. `Core/Pickers.cs` holds the dialogs and Electron's whole
`MEDIA_FILTERS` list — `Video and audio`, `Video`, `Audio`, `All files`, with
every extension `main.mjs` lists — plus the multiple/single choice and the
folder picker; all nine dialog sites use it.

Quiet harness (deleted afterwards), the window shown off screen with no taskbar
button and hidden before any check, no browser and no Explorer window opened:

| Check | Result |
|-------|--------|
| Process app id | `com.crosscut.app` |
| Exe icon resource, window icon | 1 icon in the exe; window icon 512 px |
| Caption starts on Maximise | `□` / “Maximise” |
| Click maximise | window `Maximized`, caption `❐` / “Restore” |
| Click again | window `Normal`, caption `□` |
| Click minimise | window `Minimized` |
| Click close | quit screen shown (`Visible` / `QuitDialog`), not closed |
| Confirm the quit screen | window closed |
| Media dialog | `Multiselect` on the open/convert/join pickers, off for Sync |
| Media filter | all 26 Electron extensions and the four groups present; `All files|*.*` last |
| Folder dialog | starts in the folder it is given |
| `https`/`http` links | accepted and passed to the shell with `UseShellExecute` |
| `file:`/`javascript:` links | refused, nothing launched |
| Default browser | Windows binds `https` to Opera GX's `opera.exe -- “%1”` |
| In-app web surface | none — nothing in the assembly derives from `WebBrowser` |
| Reveal a file | `explorer.exe /select,"…sample.mp4"` |
| Reveal a folder | `explorer.exe "…crosscut-shell-…"` |
| Open a path | the path itself, through the shell |
| Empty reveal/open | refused |

The dialogs themselves were opened for real in the run before this one: the open
media dialog (`Open video or audio`), the export folder dialog (`Where should
exports go?`) and Settings' FFmpeg folder dialog (`Select the folder with
ffmpeg.exe`) were each found as a live `#32770` window in this process and
cancelled through its own Cancel button; every handler returned leaving the
clip list, the output box and the FFmpeg box untouched. The shell checks above
use a launcher seam (`Links.LaunchOverride`) so the exact `ProcessStartInfo` can
be inspected without opening a window; the earlier run also opened Explorer for
`OpenPath` and saw the folder window appear.

Not exercised: dragging or resizing the frameless window by its caption and
edges (WindowChrome's own behaviour), and taskbar grouping by eye — the group
key is the app id that was read back from the running process.

### The last partial rows, 2026-12-01

Fourteen rows were already written and only wanted exercise; one small tidy
came out of the review. The player's buffering handlers are now `ShowBuffering`
rather than two inline lambdas (so the state can be driven without a stalling
file), and three `using` lines left behind by the picker and reveal move are
gone. Everything below ran against the real window, shown off screen and hidden,
with no browser, Explorer window or dialog opened.

| Check | Result |
|-------|--------|
| B2: point Settings at the vendor folder, save | `settings` source, `…\vendor\ffmpeg\win32-x64\ffmpeg.exe` |
| B2: clear the folder, save | back to the bundled copy |
| D1: open a 6 s and a 4 s clip | two clips in order, project 10.00 s, one kept fragment |
| D8: two markers, then Clear | 3 fragments → 1 kept fragment over the whole project |
| D10: save / rename / copy / load / delete | `Session one.json` → `Session two.json` (old file gone) → two records → opens → one left |
| E2: play, then pause | advanced to 2.34 s, stopped at 2.34 s |
| E2: buffering line | `Buffering…` → the codec line again |
| E3: one frame forward and back | 0.03333 s at 30 fps, 2.033 → 2.000 |
| E10: the real 1.7 GB HEVC capture | `hevc 2560×1440 @60`, picture 2560×1440, played to 5.41 s |
| F10: rail rows | `1 a.mp4 0:00 → 0:06` / `2 b.mp4 0:06 → 0:10`, with the timeline boundaries drawn |
| H10: a finished queue row's `reveal` | `explorer.exe /select,"…export.mp4"` |
| J2: preference `nvenc`, refresh the pickers | Convert and Join options both `nvenc` |
| M1: four tabs and four More entries | each shows only its own panel and takes the tab state |
| M3: empty state of every panel | rail, projects (both hints), highlights, analyse, convert, join, sync, queue all say what they are for |
| M4: a running analysis | `Analyse` disabled reading `Analysing… 42%`, enabled again when done |
| M5: chrome | top bar 54, rail 234, inspector 356, transport 48; `#0B0C0F` / `#13151A` |

33 checks, all passing. The timeline stills the capture run pulled are in the
ordinary timeline cache; the harness's temp clips and project folder were
deleted, and settings, window placement and cut lists were restored to their
previous contents.

Not exercised: K8's packaged-only support card (needs a Release build whose quit
screen is looked at) and C7's still-picture refusal, which stays a documented
deliberate difference.

### Updates, a real analysis and a real failure, 2026-12-01

Two services join the app. `Core/FfmpegUpdate.cs` is the port of
`server/ffmpeg-update.mjs`: it reads gyan.dev's release version, downloads and
unpacks the essentials zip with `tar`, and stages both binaries before renaming
them into `data\ffmpeg` beside the exe. `Ffmpeg.LocateAsync` now looks there
after the folder chosen in Settings and before the copy beside the exe, which is
the order `bin.mjs` uses — so B2's "clear the folder and it falls back" now means
the refreshed copy when one exists, then the bundled copy. Settings gained the
Check / Update row and the queue gained a `tool` job, so the download appears
with progress and a log like any other work.

`Core/AppUpdate.cs` reads the project's GitHub release feed (`latest.yml` is not
needed: the API lists the setup asset and its SHA-256 digest), compares it with
the assembly version, downloads and verifies the setup, and hands it to the
shell from About's `Restart and install X` button. Release builds start a check
eight seconds after launch and every six hours, as `main.mjs` does. The six-hour
timer is held in a static field: a timer only passed to `GC.KeepAlive` can be
collected and stop ticking. `Restart and install` closes through the window's
normal quit path rather than an abrupt shutdown, so settings and the queue are
saved and a running encode is stopped the way a manual quit stops it.

`Exporter` no longer throws "FFmpeg could not cut that fragment."; every run keeps
the tail of FFmpeg's own stderr and, on failure, the job's error is
`ToolUtil.Failure`'s answer — the same regex-filtered lines `tasks.mjs` uses.
That helper had existed for Verify and was simply not used by the export paths.

| Check | Result |
|-------|--------|
| a refreshed FFmpeg outranks the bundled one | source `updated`, `…\CrossCut\data\ffmpeg\ffmpeg.exe` |
| B6: gyan.dev feed | `current=9.1 latest=9.1 available=False`, no error |
| B7: scratch data folder stamped `8.0`, real queue job | downloaded ~100 MB, unpacked, installed; `updated=True`, version `9.1-essentials_build-www.gyan.dev` |
| B7: progress and log | percent seen while running; 20 log lines including `Downloaded … of … MB` |
| B7: what landed | `ffmpeg.exe`, `ffprobe.exe`, `version.json` reading `9.1`; both start; the scratch copy is the one in use |
| K8: packaged build | `SupportPrompt` true; `CROSSCUT_NO_DONATION=1` false |
| K8: quit screen | support card `Visible` with it, `Collapsed` without; title "Thanks for using CrossCut" |
| K7: release feed | `Ready: Version 1.1.0 is ready to install`, states `Checking,Downloading,Ready` |
| K7: setup downloaded | `CrossCut-1.1.0-setup.exe`, 141,685,313 bytes, SHA-256 checked against the asset digest |
| K7: install | `Restart and install` handed that exact path to the launcher |
| K7: the close that follows | with a real export running, the window closed through `_allowClose`, settings on disk held a run-only marker, the job turned `Canceled` in `queue-native.json`, and no quit card appeared |
| M4: real analysis | `Analyse silence` on a 2 h silent WAV: job `Running`, button disabled reading `Analysing… 0%`; finished `Done` with 1 silence and 1 log line; button free again |
| H12: real failure | H.264/AAC into WebM: job error is FFmpeg's five-line muxer complaint (`Could not write header … Invalid argument` … `Conversion failed!`), and the log's last entry repeats it after `ERROR:` |

23 checks in the window harness, plus the separate failure harness, all passing.
The M4 run used the real button and a real 2-hour file, not a hand-set job; the
B7 run used the real queue and a real download into a scratch data folder, with
the app's real data folder untouched.

Not exercised: the 141 MB setup was downloaded and checksummed but never run
(it would install over the machine), so the final "Windows runs the installer"
step is the one line behind `Process.Start`; the eight-second and six-hour
automatic checks were left alone (the six-hour timer is held statically, but no
tick was waited for); and the harness ran the app with `PACKAGED` defined rather
than from an installed copy.
