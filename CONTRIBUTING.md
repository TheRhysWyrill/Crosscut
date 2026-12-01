# Contributing to CrossCut

Thanks for wanting to help. CrossCut is a small desktop app, so a short set of
rules keeps it easy to review.

## Before you open a pull request

1. `dotnet build` must pass with no warnings.
2. `powershell -NoProfile -ExecutionPolicy Bypass -File installer/build.ps1`
   must produce an MSI. Run it once when you touch packaging.
3. If you touched anything in `Core/Export.cs` or `Core/Queue.cs`, run one real
   export through the queue and confirm the output plays, keeps its length and
   stays in sync.

## What not to commit

- `vendor/ffmpeg/**` — the binaries are over GitHub's 100 MB file limit and are
  downloaded by `installer/fetch-ffmpeg.ps1`.
- `bin/**`, `obj/**`, `installer/publish/**`, `installer/*.msi` — build output.
- `data/**` — local settings, queue and caches, which live beside the exe.

## Style

- Match the file you are editing: WPF XAML for the UI, plain C# for the core,
  no external UI framework. `Theme/Dark.xaml` is the only place styles live.
- Comments explain why a thing is done, not what the line does.
- Exports must stay single-pass where they already are. If a change makes a
  lossless export re-encode, or adds a second full-file pass, it needs a note in
  the pull request explaining why it is unavoidable.

## Bug reports

Use the bug template and include the job log (queue row → `≡`) if a job failed.
That log has the exact ffmpeg command and its last lines, which is usually
enough to find the problem without the source file.

## Licensing

CrossCut is GPL-3.0-only. By contributing you agree your changes are released
under that licence.
