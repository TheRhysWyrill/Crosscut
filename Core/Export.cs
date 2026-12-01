using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json.Serialization;

namespace CrossCut.Core;

/// <summary>How the audio and video line up in a finished file.</summary>
public sealed class SyncReport
{
    public double Duration { get; set; }
    public double VideoDuration { get; set; }
    public double AudioDuration { get; set; }
    public double DeltaMs { get; set; }
    public bool Ok { get; set; }
    public long Size { get; set; }
}

/// <summary>
/// One progress report from an export: how far along it is, which step it is on,
/// how fast that step is running and how long it still needs. The queue shows the
/// speed and the estimate the way the Electron panel does.
/// </summary>
public sealed class ExportProgress
{
    public double Fraction { get; set; }
    public string Stage { get; set; } = "";
    public string Speed { get; set; } = "";
    public double Eta { get; set; }
}

/// <summary>One file an export run produced.</summary>
public sealed class ExportResult
{
    public string Path { get; set; } = "";
    public long Size { get; set; }
    public double Duration { get; set; }
    public SyncReport? Sync { get; set; }
}

/// <summary>
/// One export run, serialisable so the queue can survive a restart. Mirrors the
/// parameters `server/tasks.mjs` receives for a `cut` job.
/// </summary>
public sealed class ExportRequest
{
    public string Name { get; set; } = "";
    public List<ClipRef> Clips { get; set; } = new();
    public double Duration { get; set; }
    public List<Segment> Segments { get; set; } = new();
    public List<AudioTrack> AudioTracks { get; set; } = new();
    public string Mode { get; set; } = "lossless";
    public string Preset { get; set; } = "h264-mp4";
    public string Container { get; set; } = "mp4";
    public string OutDir { get; set; } = "";
    public string NameTemplate { get; set; } = "{name}";
    public string AudioTrack { get; set; } = "first";
    public Dictionary<string, int> ClipTracks { get; set; } = new();
    public bool Faststart { get; set; }
    public bool KeepExtras { get; set; }
    /// <summary>Write over a file of the same name rather than adding (2).</summary>
    public bool Overwrite { get; set; }
    public string Transition { get; set; } = "none";
    public string TransitionScope { get; set; } = "both";
    public double TransitionSeconds { get; set; } = 0.5;
    public string Output { get; set; } = "single";
    public ExportOptions Options { get; set; } = new();
}

/// <summary>A range of one recording that reaches the file.</summary>
public sealed class SourcePiece
{
    public string Path { get; set; } = "";
    public double Start { get; set; }
    public double End { get; set; }
    public double TimelineStart { get; set; }
    public string Label { get; set; } = "";
    /// <summary>Per-fragment audio override: `track:&lt;index&gt;` or empty.</summary>
    public string Audio { get; set; } = "";

    [JsonIgnore] public double Length => Math.Max(0, End - Start);

    public SourcePiece Snapshot() => new()
    {
        Path = Path, Start = Start, End = End, TimelineStart = TimelineStart, Label = Label, Audio = Audio,
    };
}

/// <summary>Builds and runs the FFmpeg work for a queued export.</summary>
public static class Exporter
{
    public static List<SourcePiece> ResolvePieces(ExportRequest request)
    {
        var pieces = new List<SourcePiece>();
        var clips = request.Clips.Where(c => c.Path.Length > 0).ToList();
        if (clips.Count == 0) return pieces;

        foreach (var segment in request.Segments)
        {
            var cursor = 0d;

            foreach (var clip in clips)
            {
                var clipStart = cursor;
                var clipEnd = cursor + clip.Duration;
                cursor = clipEnd;

                var from = Math.Max(segment.Start, clipStart);
                var to = Math.Min(segment.End, clipEnd);
                if (to - from <= Project.Epsilon) continue;

                pieces.Add(new SourcePiece
                {
                    // A clip's offset is where its timeline range starts inside the file.
                    Path = clip.Path,
                    Start = clip.Offset + (from - clipStart),
                    End = clip.Offset + (to - clipStart),
                    TimelineStart = from,
                    Label = segment.Label,
                    Audio = segment.Audio,
                });
            }
        }

        return pieces;
    }

    /// <summary>The stream map for an audio mode such as `first`, `all` or `track:2`.</summary>
    public static string? AudioMap(string track, IReadOnlyList<AudioTrack> tracks)
    {
        if (track == "none") return null;
        if (track == "all") return "0:a?";

        var raw = track.StartsWith("track:", StringComparison.Ordinal) ? track["track:".Length..] : track;
        if (int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var index) && index >= 0)
        {
            var position = tracks.ToList().FindIndex(t => t.Index == index);
            return position >= 0 ? $"0:a:{position}" : $"0:{index}?";
        }

        return "0:a:0?";
    }

    /// <summary>The extension a lossless copy keeps, so odd streams survive.</summary>
    public static string LosslessExt(string sourcePath)
    {
        var ext = Path.GetExtension(sourcePath).TrimStart('.').ToLowerInvariant();
        return ext switch
        {
            "mp4" or "m4v" or "mov" => "mp4",
            "mkv" or "webm" => "mkv",
            "ts" or "m2ts" or "mts" => "ts",
            "mp3" or "m4a" or "wav" or "flac" or "ogg" or "opus" or "aac" or "mka" or "wma" => ext,
            _ => "mkv",
        };
    }

    private static string OutputDir(ExportRequest request)
    {
        if (!string.IsNullOrWhiteSpace(request.OutDir)) return request.OutDir;

        var source = request.Clips.FirstOrDefault()?.Path ?? "";
        if (File.Exists(source)) return Path.GetDirectoryName(source) ?? AppPaths.Data;
        return AppPaths.Ensure(Path.Combine(AppPaths.Data, "exports"));
    }

    /// <summary>The name asked for, kept as it is when the overwrite option is on.</summary>
    private static string Target(string path, bool overwrite) => overwrite ? path : UniquePath(path);

    private static string UniquePath(string path)
    {
        if (!File.Exists(path)) return path;
        var dir = Path.GetDirectoryName(path) ?? "";
        var stem = Path.GetFileNameWithoutExtension(path);
        var ext = Path.GetExtension(path);
        for (var i = 2; ; i++)
        {
            var candidate = Path.Combine(dir, $"{stem} ({i}){ext}");
            if (!File.Exists(candidate)) return candidate;
        }
    }

    private static string Seconds(double value) =>
        value.ToString("0.000", CultureInfo.InvariantCulture);

    /// <summary>
    /// Cuts out everything that is not kept. Lossless copies the streams; the
    /// other modes encode each kept range with the chosen preset and join them.
    /// </summary>
    /// <summary>
    /// Runs FFmpeg and, on failure, reports what FFmpeg itself said rather than a
    /// generic line. `failureMessage` is kept as the last resort only.
    /// </summary>
    private static async Task RunFfmpegAsync(
        string arguments,
        Action<string>? log,
        CancellationToken ct)
    {
        var tail = new List<string>();
        var exit = await Ffmpeg.RunAsync(arguments, line =>
        {
            lock (tail)
            {
                tail.Add(line);
                if (tail.Count > 400) tail.RemoveAt(0);
            }

            log?.Invoke(line);
        }, ct);

        if (exit == 0) return;

        string message;
        lock (tail) message = ToolUtil.Failure(tail);
        throw new InvalidOperationException(message);
    }

    public static async Task<List<ExportResult>> RunAsync(
        ExportRequest request,
        IProgress<ExportProgress>? progress,
        Action<string>? log,
        CancellationToken ct)
    {
        if (!Ffmpeg.Ready) throw new InvalidOperationException("FFmpeg is not set up.");

        var pieces = ResolvePieces(request);
        if (pieces.Count == 0) throw new InvalidOperationException("Nothing is kept, so there is nothing to export.");

        // A transition cannot blend copied frames, so a lossless export that asks
        // for one takes the encoding path instead of dropping it.
        var lossless = request.Mode == "lossless" && TransitionKind(request, pieces.Count) is null;
        var ext = lossless
            ? LosslessExt(pieces[0].Path)
            : (request.Container.Length > 0 ? request.Container : Presets.Get(request.Preset).Ext);

        var dir = AppPaths.Ensure(OutputDir(request));
        var results = new List<ExportResult>();

        var baseName = request.Name.Length > 0 ? request.Name : Path.GetFileNameWithoutExtension(pieces[0].Path);
        var presetInfo = Presets.Get(request.Preset);

        // A transition only rebuilds the split second around each cut. Lossless
        // exports keep copying the bulk of every range and encode just those
        // moments, exactly as `cutWithTransitions` does in the Electron build, so
        // a transitioned export runs at copy speed instead of re-encoding the
        // whole recording.
        if (!lossless && request.Mode == "lossless" && request.Output != "separate" &&
            TransitionKind(request, pieces.Count) is { } mix)
            return await RunTransitionExportAsync(request, pieces, mix, ext, dir, baseName, progress, log, ct);

        // GIFs and image sequences cannot be joined with the concat demuxer, so
        // they run as one graph over every kept span.
        if (!lossless && request.Output != "separate" && presetInfo.Family is "gif" or "imageseq")
            return await RunStillGraphAsync(request, pieces, presetInfo, dir, baseName, progress, log, ct);

        // One file per fragment: no join pass at all.
        if (request.Output == "separate" && !lossless)
        {
            var built = ArgsFor(request, pieces[0].Path, request.Faststart, log);
            var total = pieces.Sum(p => p.Length);
            var done = 0d;

            for (var i = 0; i < pieces.Count; i++)
            {
                var piece = pieces[i];
                var pattern = request.NameTemplate.Replace("{label}", piece.Label, StringComparison.OrdinalIgnoreCase);
                var name = Batch.ApplyTemplate(pattern, baseName, piece.Label, (i + 1).ToString("D2"), piece.TimelineStart);
                var partExt = built.Ext.Length > 0 ? built.Ext : ext;
                var file = Target(Path.Combine(dir, $"{name}.{partExt}"), request.Overwrite);

                var partProgress = progress;
                var baseline = done;
                var audioMap = PieceAudioMap(piece, request);
                var args = BuildEncodeArgs(piece, file, built, audioMap, request.KeepExtras, false, false, 0);

                log?.Invoke($"fragment {i + 1}/{pieces.Count}: {piece.Start:0.###}–{piece.End:0.###}s → {Path.GetFileName(file)}");
                await RunFfmpegAsync(args, line => Report(partProgress, line, baseline, total, piece.Length,
                    $"fragment {i + 1}/{pieces.Count}", log), ct);

                done += piece.Length;
                progress?.Report(new ExportProgress
                {
                    Fraction = Math.Clamp(done / total, 0, 0.97),
                    Stage = $"fragment {i + 1}/{pieces.Count}",
                });

                var info = await ProbeQuiet(file);
                results.Add(new ExportResult
                {
                    Path = file,
                    Size = new FileInfo(file).Length,
                    Duration = info?.Duration ?? piece.Length,
                    Sync = SyncOf(info, new FileInfo(file).Length),
                });
            }

            progress?.Report(new ExportProgress { Fraction = 1, Stage = "done" });
            return results;
        }

        var output = Target(Path.Combine(dir, $"{Batch.ApplyTemplate(request.NameTemplate, baseName, "", "", 0)}.{ext}"), request.Overwrite);
        var work = AppPaths.Ensure(Path.Combine(AppPaths.Cache, $"cut-{Guid.NewGuid():n}"));
        var parts = new List<string>();
        // Smart render writes copied pieces as Matroska parts beside encoded ones,
        // which is what lets the join carry two parameter-set families.
        var mixedSpans = false;
        // A fragment becomes a chapter, so the marks follow the pieces actually
        // written: a lossless cut may snap back to a keyframe, and a blend at a
        // join shortens the two pieces either side of it.
        var written = new List<SourcePiece>();
        var totalDuration = pieces.Sum(p => p.Length);
        var wrote = 0d;

        try
        {
            if (lossless)
            {
                // A copied span can only begin on a video keyframe. Any other start
                // either drags in the frames of the previous keyframe (a 1 s cut at
                // 1 s came out 2 s long) or leaves the parts misaligned on the join,
                // so each part starts at the keyframe at or before the cut. The
                // lookup reads a window around the cut, never the whole recording:
                // a whole-file scan is minutes of demuxing on a long capture.
                async Task<SourcePiece> SnapAsync(SourcePiece piece)
                {
                    var snap = await Probe.KeyframeBeforeAsync(piece.Path, piece.Start, ct);
                    if (snap is null || piece.Start - snap.Value < 0.001) return piece;

                    log?.Invoke($"cut start {piece.Start:0.###}s is not on a keyframe · started at {snap:0.###}s instead");
                    return new SourcePiece
                    {
                        Path = piece.Path,
                        Start = snap.Value,
                        End = piece.End,
                        TimelineStart = piece.TimelineStart,
                        Label = piece.Label,
                        Audio = piece.Audio,
                    };
                }

                // One piece is the whole export: write it straight to the output
                // instead of dropping a copy of it in the cache and copying again.
                var direct = pieces.Count == 1;

                for (var i = 0; i < pieces.Count; i++)
                {
                    var piece = await SnapAsync(pieces[i]);
                    written.Add(piece);
                    var part = direct ? output : Path.Combine(work, $"part-{i:D4}.{ext}");
                    parts.Add(part);

                    log?.Invoke($"cut {i + 1}/{pieces.Count}: {piece.Start:0.###}–{piece.End:0.###}s");
                    var baseline = wrote;
                    await RunFfmpegAsync(
                        BuildCopyArgs(piece, part, PieceAudioMap(piece, request), request.KeepExtras, ext),
                        line => Report(progress, line, baseline, totalDuration, piece.Length,
                            $"Cutting piece {i + 1}/{pieces.Count}", log),
                        ct);

                    wrote += piece.Length;
                }
            }
            else
            {
                var transitions = TransitionKind(request, pieces.Count);

                // A blended join needs matching frames on both sides. A lossless
                // copy cannot blend, so choosing a transition there encodes the
                // pieces from the source instead of silently dropping it.
                var built = transitions is not null && request.Mode == "lossless"
                    ? SmartArgs(pieces[0].Path, ext, request.Faststart)
                    : ArgsFor(request, pieces[0].Path, request.Faststart, log);

                if (transitions is not null && request.Mode == "lossless")
                    log?.Invoke("a transition cannot blend copied frames · encoding this export from the source");

                if (transitions is not null)
                {
                    var plan = PlanTransitions(pieces, transitions, request.TransitionScope,
                        Math.Clamp(request.TransitionSeconds, 0.1, 3));
                    written.AddRange(plan.Pieces);

                    log?.Invoke($"{transitions} transitions across {plan.Chunks.Count} join(s)");

                    // The same stage wording the Electron export uses, so a log or
                    // a queue row reads the same in both builds.
                    var cutStage = transitions switch
                    {
                        "blur" => "Blurring each cut",
                        "wipe" => "Wiping each cut",
                        _ => "Fading each cut",
                    };

                    var order = new List<string>();
                    for (var i = 0; i < plan.Pieces.Count; i++)
                    {
                        var piece = plan.Pieces[i];
                        if (piece.Length <= 0.02) continue;

                        var part = Path.Combine(work, $"part-{i:D4}.{ext}");
                        parts.Add(part);
                        order.Add(part);

                        var fadeIn = i == 0 && plan.FadeIn > 0;
                        var fadeOut = i == plan.Pieces.Count - 1 && plan.FadeOut > 0;
                        var audioMap = PieceAudioMap(piece, request);

                        var baseline = wrote;
                        await RunFfmpegAsync(
                            BuildEncodeArgs(piece, part, built, audioMap, request.KeepExtras, fadeIn, fadeOut,
                                fadeIn || fadeOut ? Math.Max(plan.FadeIn, plan.FadeOut) : 0),
                            line => Report(progress, line, baseline, totalDuration, piece.Length,
                                $"{cutStage} · piece {i + 1}/{plan.Pieces.Count}", log),
                            ct);

                        wrote += Math.Max(0.1, piece.Length - plan.FadeIn - plan.FadeOut);

                        if (i < plan.Chunks.Count && plan.Chunks[i] is { } chunk)
                        {
                            var chunked = Path.Combine(work, $"join-{i:D4}.{ext}");
                            parts.Add(chunked);
                            order.Add(chunked);

                            var chunkAudio = PieceAudioMap(chunk.From, request);
                            await RunFfmpegAsync(
                                BuildTransitionArgs(chunk, chunked, built, chunkAudio, transitions),
                                line => Report(progress, line, baseline, totalDuration, chunk.Seconds,
                                    $"{cutStage} {i + 1}/{plan.Chunks.Count}", log),
                                ct);
                        }
                    }

                    // The concat demuxer follows the order of the list, not the array above.
                    parts = order;
                }
                else
                {
                    var direct = pieces.Count == 1;
                    // Smart render copies a piece whose cut already sits on a video
                    // keyframe and encodes only the ones that do not, exactly as
                    // `copyAllowed` does in `server/tasks.mjs`, so a cut list made
                    // on keyframes still exports at copy speed.
                    var smart = request.Mode == "smart" && !request.KeepExtras;
                    var partExt = direct ? ext : smart ? "mkv" : ext;
                    var firstAudio = pieces.Count > 0 ? PieceAudioMap(pieces[0], request) : null;

                    for (var i = 0; i < pieces.Count; i++)
                    {
                        var piece = pieces[i];
                        written.Add(piece);
                        var part = direct ? output : Path.Combine(work, $"part-{i:D4}.{partExt}");
                        parts.Add(part);

                        var audioMap = PieceAudioMap(piece, request);
                        var copy = smart && audioMap == firstAudio &&
                                   await StartsOnKeyframeAsync(piece.Path, piece.Start, ct);
                        if (copy) mixedSpans = true;

                        var stage = copy
                            ? $"Copying piece {i + 1}/{pieces.Count}"
                            : $"Rendering piece {i + 1}/{pieces.Count}";
                        var baseline = wrote;
                        await RunFfmpegAsync(
                            copy
                                ? BuildCopyArgs(piece, part, audioMap, false, partExt)
                                : BuildEncodeArgs(piece, part, built, audioMap, request.KeepExtras, false, false, 0),
                            line => Report(progress, line, baseline, totalDuration, piece.Length, stage, log),
                            ct);

                        log?.Invoke($"piece {i + 1}/{pieces.Count}: {piece.Start:0.###}–{piece.End:0.###}s · " +
                                    (copy ? "copy" : "re-encode"));

                        wrote += piece.Length;
                        progress?.Report(new ExportProgress
                        {
                            Fraction = Math.Clamp(wrote / totalDuration, 0, 0.9),
                            Stage = stage,
                        });
                    }
                }
            }

            if (parts.Count == 1)
            {
                // A single piece was written straight to the output path.
                if (!string.Equals(parts[0], output, StringComparison.OrdinalIgnoreCase))
                    File.Copy(parts[0], output, overwrite: true);

                // Faststart rewrites the file to put its index first; a single
                // copied fragment never went through the join pass that does it.
                if (request.Faststart && ext is "mp4" or "mov")
                {
                    var remux = Path.Combine(work, "faststart." + ext);
                    var remuxExit = await Ffmpeg.RunAsync(
                        $"-hide_banner -y -i \"{output}\" -map 0 -c copy -movflags +faststart \"{remux}\"", Sink(log), ct);
                    if (remuxExit == 0) File.Copy(remux, output, overwrite: true);
                }
            }
            else
            {
                progress?.Report(new ExportProgress
                {
                    Fraction = 0.96,
                    Stage = lossless ? "Joining pieces (copy)" : "Joining parts",
                });

                var listFile = Path.Combine(work, "parts.txt");
                var listing = new StringBuilder();
                foreach (var part in parts)
                    listing.AppendLine($"file '{part.Replace("\\", "/").Replace("'", "'\\''")}'");
                await File.WriteAllTextAsync(listFile, listing.ToString(), ct);

                var faststart = request.Faststart && (ext == "mp4" || ext == "mov") ? "-movflags +faststart " : "";
                // Default stream selection keeps one audio track; `all` asks for
                // every one of them, so the join has to map them all explicitly.
                var joinMaps = "-map 0:v:0? -map 0:a?" + (request.KeepExtras && ext == "mkv" ? " -map 0:s?" : "");
                // A smart render that copied some pieces carries two parameter-set
                // families in one MP4 track, so the tag has to allow in-band sets.
                var joinTag = "";
                if (mixedSpans && ext is "mp4" or "mov")
                {
                    var joinCodec = (await ProbeQuiet(pieces[0].Path))?.Video?.Codec ?? "";
                    if (string.Equals(joinCodec, "hevc", StringComparison.OrdinalIgnoreCase))
                        joinTag = "-tag:v hev1 ";
                }

                var joinArgs =
                    $"-hide_banner -y -f concat -safe 0 -i \"{listFile}\" {joinMaps} -c copy {joinTag}{faststart}\"{output}\"";

                var joinTail = new List<string>();
                var joinExit = await Ffmpeg.RunAsync(joinArgs, line =>
                {
                    lock (joinTail)
                    {
                        joinTail.Add(line);
                        if (joinTail.Count > 400) joinTail.RemoveAt(0);
                    }

                    Sink(log)?.Invoke(line);
                }, ct);

                if (joinExit != 0)
                {
                    if (lossless)
                        throw new InvalidOperationException(
                            "Those fragments do not share the same stream parameters. Use smart render or re-encode.");

                    string message;
                    lock (joinTail) message = ToolUtil.Failure(joinTail);
                    throw new InvalidOperationException(message);
                }
            }

            // Subtitles are copied with each piece, but the concat pass drops the
            // chapter list, so the fragments are written back as chapters here.
            if (request.KeepExtras && ext == "mkv")
                await WriteChaptersAsync(output, written.Count > 0 ? written : pieces, work, log, ct);

            progress?.Report(new ExportProgress { Fraction = 1, Stage = "done" });

            var probed = await ProbeQuiet(output);
            var size = new FileInfo(output).Length;
            var sync = SyncOf(probed, size);
            WarnAboutOutput(sync, request.Faststart, ext, output, log);
            results.Add(new ExportResult
            {
                Path = output,
                Size = size,
                Duration = probed?.Duration ?? totalDuration,
                Sync = sync,
            });

            return results;
        }
        finally
        {
            try
            {
                if (Directory.Exists(work)) Directory.Delete(work, recursive: true);
            }
            catch
            {
                // Temp files are cleaned on the next run if they are still held.
            }
        }
    }

    /// <summary>
    /// Names each kept fragment as a chapter in the finished MKV, the way the
    /// Electron export does when subtitles and chapters are kept.
    /// </summary>
    private static async Task WriteChaptersAsync(
        string output,
        IReadOnlyList<SourcePiece> pieces,
        string work,
        Action<string>? log,
        CancellationToken ct)
    {
        if (pieces.Count == 0) return;

        var meta = new StringBuilder(";FFMETADATA1\n");
        var cursor = 0d;
        var written = 0;

        for (var i = 0; i < pieces.Count; i++)
        {
            var piece = pieces[i];
            if (piece.Length <= 0.02) continue;

            var start = (long)Math.Round(cursor * 1000);
            var end = (long)Math.Round((cursor + piece.Length) * 1000);
            cursor += piece.Length;
            written++;

            var title = piece.Label.Length > 0 ? piece.Label : $"Fragment {i + 1}";
            meta.Append("[CHAPTER]\nTIMEBASE=1/1000\n");
            meta.Append($"START={start}\nEND={Math.Max(start + 1, end)}\n");
            meta.Append($"title={title.Replace("=", " ").Replace("\n", " ")}\n");
        }

        if (written == 0) return;

        var chapterFile = Path.Combine(work, "chapters.txt");
        var remuxed = Path.Combine(work, "chaptered.mkv");
        await File.WriteAllTextAsync(chapterFile, meta.ToString(), ct);

        var exit = await Ffmpeg.RunAsync(
            $"-hide_banner -y -i \"{output}\" -i \"{chapterFile}\" -map 0 -map_metadata 1 -map_chapters 1 -c copy \"{remuxed}\"",
            null, ct);

        if (exit == 0 && File.Exists(remuxed)) File.Copy(remuxed, output, overwrite: true);
        else log?.Invoke("Could not write the chapter list into the MKV");
    }

    // ---- transitions over copied footage ----------------------------------

    /// <summary>A chunk of the transition export: a copied span or a rebuilt one.</summary>
    private sealed class FxChunk
    {
        /// <summary>copy · fill · dip · blur · wipe.</summary>
        public string Type { get; init; } = "copy";
        /// <summary>in or out, for a dip to black.</summary>
        public string Mode { get; init; } = "";
        public SourcePiece From { get; init; } = new();
        public SourcePiece? To { get; init; }
        /// <summary>The length of a blend, which eats into both sides.</summary>
        public double Seconds { get; init; }
    }

    private static SourcePiece Slice(SourcePiece piece, double start, double end) => new()
    {
        Path = piece.Path,
        Start = start,
        End = end,
        TimelineStart = piece.TimelineStart,
        Label = piece.Label,
        Audio = piece.Audio,
    };

    /// <summary>Consecutive pieces from the same kept segment form one group.</summary>
    private static List<List<SourcePiece>> GroupPieces(List<SourcePiece> pieces)
    {
        var groups = new List<List<SourcePiece>>();
        foreach (var piece in pieces)
        {
            if (groups.Count == 0 || groups[^1][0].Label != piece.Label) groups.Add(new List<SourcePiece>());
            groups[^1].Add(piece);
        }

        return groups;
    }

    /// <summary>
    /// Port of `transitionPlan` from `server/tasks.mjs`: every join gets a blend
    /// or a pair of dips, the opening and closing frames dip through black, and
    /// the copies give up exactly the spans the transitions cover.
    /// </summary>
    private static List<FxChunk> PlanTransitionChunks(List<List<SourcePiece>> groups, string kind, double seconds, string scope)
    {
        var d = Math.Max(0.1, seconds);
        var fadeStart = scope is "ends" or "both";
        var fadeJoins = scope is "joins" or "both";
        var overlapping = kind is "blur" or "wipe";
        var last = groups.Count - 1;

        static double GroupLength(List<SourcePiece> group) => Math.Max(0, group.Sum(piece => piece.Length));

        var joinLength = new double[groups.Count];
        for (var index = 1; index <= last; index++)
        {
            var prev = groups[index - 1];
            var next = groups[index];
            var prevTail = prev[^1];
            var nextHead = next[0];
            joinLength[index] = fadeJoins
                ? new[] { d, GroupLength(prev) / 2, GroupLength(next) / 2, prevTail.Length, nextHead.Length }.Min()
                : 0;
        }

        var chunks = new List<FxChunk>();
        for (var index = 0; index < groups.Count; index++)
        {
            var group = groups[index];
            var isFirst = index == 0;
            var isLast = index == last;
            var headPiece = group[0];
            var tailPiece = group[^1];
            var head = isFirst
                ? fadeStart ? Math.Min(d, Math.Min(GroupLength(group) / 2, headPiece.Length)) : 0
                : joinLength[index];
            var tail = isLast
                ? fadeStart ? Math.Min(d, Math.Min(GroupLength(group) / 2, tailPiece.Length)) : 0
                : joinLength[index + 1];

            // The head of a join dissolves from the previous recording's tail; an
            // end has nothing to dissolve with, so it always dips from black.
            if (head > 0.02)
            {
                if (!isFirst && overlapping)
                {
                    var prevTail = groups[index - 1][^1];
                    chunks.Add(new FxChunk
                    {
                        Type = kind,
                        Seconds = head,
                        From = Slice(prevTail, prevTail.End - head, prevTail.End),
                        To = Slice(headPiece, headPiece.Start, headPiece.Start + head),
                    });
                }
                else
                {
                    chunks.Add(new FxChunk
                    {
                        Type = "dip",
                        Mode = "in",
                        From = Slice(headPiece, headPiece.Start, headPiece.Start + head),
                    });
                }
            }

            for (var pieceIndex = 0; pieceIndex < group.Count; pieceIndex++)
            {
                var piece = group[pieceIndex];
                var start = piece.Start + (pieceIndex == 0 ? head : 0);
                var end = piece.End - (pieceIndex == group.Count - 1 ? tail : 0);
                if (end - start > 0.02)
                    chunks.Add(new FxChunk { Type = "copy", From = Slice(piece, start, end) });
            }

            // A dip fades out here; a blur or wipe join fades out as the next group's mix.
            if (tail > 0.02 && (!overlapping || isLast))
            {
                chunks.Add(new FxChunk
                {
                    Type = "dip",
                    Mode = "out",
                    From = Slice(tailPiece, tailPiece.End - tail, tailPiece.End),
                });
            }
        }

        return chunks;
    }

    /// <summary>
    /// The two notes `report()` writes into the Electron export log: an A/V drift
    /// warning, and the reminder that an MP4 without Faststart keeps its index at
    /// the end of the file.
    /// </summary>
    private static void WarnAboutOutput(SyncReport? sync, bool faststart, string ext, string output, Action<string>? log)
    {
        if (log is null) return;
        if (sync is { AudioDuration: > 0, Ok: false })
            log($"WARNING: audio/video durations differ by {sync.DeltaMs:0} ms in {Path.GetFileName(output)}");
        if (!faststart && ext is "mp4" or "mov")
            log("MP4 index left at the end of the file (no rewrite pass). Turn on Faststart in Export for instant web playback.");
    }

    /// <summary>
    /// Whether a cut already sits on a video keyframe, which is what lets smart
    /// render copy that piece instead of encoding it. Same 0.12 s tolerance
    /// `isOnKeyframe` uses in `server/probe.mjs`.
    /// </summary>
    private static async Task<bool> StartsOnKeyframeAsync(string path, double time, CancellationToken ct)
    {
        if (time <= 0.001) return true;
        var key = await Probe.KeyframeBeforeAsync(path, time, ct);
        return key is not null && Math.Abs(key.Value - time) <= 0.12;
    }

    /// <summary>
    /// Port of `alignCopyChunks`: a copied span has to begin on a keyframe, or its
    /// first frames reference pictures that are not in the file. Anything before
    /// that keyframe is re-encoded instead, so the cut keeps its exact length.
    /// </summary>
    private static async Task<List<FxChunk>> AlignCopyChunksAsync(List<FxChunk> chunks, CancellationToken ct)
    {
        var aligned = new List<FxChunk>();
        foreach (var chunk in chunks)
        {
            if (chunk.Type != "copy" || chunk.From.Start <= 0.001)
            {
                aligned.Add(chunk);
                continue;
            }

            var start = chunk.From.Start;
            var end = chunk.From.End;
            var key = await Probe.KeyframeAfterAsync(chunk.From.Path, start, ct);
            if (key is null)
            {
                aligned.Add(chunk);
            }
            else if (key.Value <= start + 0.02)
            {
                aligned.Add(new FxChunk { Type = "copy", From = Slice(chunk.From, key.Value, end) });
            }
            else if (key.Value < end - 0.05)
            {
                aligned.Add(new FxChunk { Type = "fill", From = Slice(chunk.From, start, key.Value) });
                aligned.Add(new FxChunk { Type = "copy", From = Slice(chunk.From, key.Value, end) });
            }
            else
            {
                aligned.Add(new FxChunk { Type = "fill", From = Slice(chunk.From, start, end) });
            }
        }

        return aligned;
    }

    /// <summary>The audio stream a map such as `0:a:1` selects, as `a:1`.</summary>
    private static string AudioStreamSpec(string map)
    {
        if (map.StartsWith("0:a:", StringComparison.Ordinal)) return "a" + map[3..];
        if (map.StartsWith("0:", StringComparison.Ordinal)) return map[2..].TrimEnd('?');
        return "a:0";
    }

    /// <summary>
    /// How far before a span the decoder is started. AAC needs the frame before
    /// the seek point to reconstruct the first one: seeking straight at a span and
    /// taking its audio puts about a frame (21 ms) of garbage at the seam, which is
    /// the click heard at every cut. Starting half a second early and trimming to
    /// the exact sample leaves the decoder warm by the time the span begins.
    /// </summary>
    private const double AudioPreroll = 0.5;

    private static string AudioFilter(double offset, double duration, string? fade)
    {
        var chain = new StringBuilder();
        // Timestamps are reset twice: the trim keeps the primed stream's own clock,
        // and the pad-and-cut below counts from zero, so duration is exact.
        chain.Append($"asetpts=PTS-STARTPTS,atrim=start={Seconds(offset)}:duration={Seconds(duration)},asetpts=PTS-STARTPTS");
        if (fade is not null) chain.Append($",afade=t={fade}:st=0:d={Seconds(duration)}");
        chain.Append($",apad,atrim=0:{Seconds(duration)}");
        return chain.ToString();
    }

    /// <summary>
    /// The audio half of a span, written as PCM beside its video chunk. PCM has no
    /// encoder priming delay, so the join pass can splice the spans sample to
    /// sample and encode AAC once. The extraction is sample-exact: the decoder is
    /// primed half a second early and the span is trimmed by its own timestamps,
    /// otherwise the first AAC frame after a seek is wrong and pops at the seam.
    /// </summary>
    private static string FxSpanAudioArgs(FxChunk chunk, string wav, double rate, int channels, string map, string? fade)
    {
        var length = Math.Max(0.02, chunk.From.Length);
        var anchor = Math.Max(0, chunk.From.Start - AudioPreroll);
        var offset = chunk.From.Start - anchor;
        var args = new StringBuilder();
        args.Append($"-hide_banner -y -ss {Seconds(anchor)} -t {Seconds(offset + length + 0.05)} -i \"{chunk.From.Path}\" ");
        args.Append($"-map {map} -vn -sn -dn -af \"{AudioFilter(offset, length, fade)}\" ");
        args.Append($"-c:a pcm_s24le -ar {rate} -ac {channels} \"{wav}\"");
        return args.ToString();
    }

    /// <summary>
    /// The audio half of a blur or wipe: both sides are primed early and trimmed
    /// to the blend's own span, then crossfaded exactly as the video is.
    /// </summary>
    private static string FxOverlapAudioArgs(FxChunk chunk, string wav, double rate, int channels, string audioMap)
    {
        var d = Math.Max(0.02, chunk.Seconds);
        var spec = AudioStreamSpec(audioMap);
        var anchorA = Math.Max(0, chunk.From.Start - AudioPreroll);
        var offsetA = chunk.From.Start - anchorA;
        var anchorB = Math.Max(0, chunk.To!.Start - AudioPreroll);
        var offsetB = chunk.To.Start - anchorB;
        var graph = new StringBuilder();
        graph.Append($"[0:{spec}]asetpts=PTS-STARTPTS,atrim=start={Seconds(offsetA)}:duration={Seconds(d)},asetpts=PTS-STARTPTS[a];");
        graph.Append($"[1:{spec}]asetpts=PTS-STARTPTS,atrim=start={Seconds(offsetB)}:duration={Seconds(d)},asetpts=PTS-STARTPTS[b];");
        graph.Append($"[a][b]acrossfade=d={Seconds(d)}:c1=tri:c2=tri,apad,atrim=0:{Seconds(d)}[aud]");
        var args = new StringBuilder();
        args.Append($"-hide_banner -y -ss {Seconds(anchorA)} -t {Seconds(offsetA + d + 0.05)} -i \"{chunk.From.Path}\" ");
        args.Append($"-ss {Seconds(anchorB)} -t {Seconds(offsetB + d + 0.05)} -i \"{chunk.To.Path}\" ");
        args.Append($"-filter_complex \"{graph}\" -map \"[aud]\" -vn -sn -dn ");
        args.Append($"-c:a pcm_s24le -ar {rate} -ac {channels} \"{wav}\"");
        return args.ToString();
    }

    private const string SpanTsOpts = "-muxdelay 0 -muxpreload 0 -avoid_negative_ts make_zero -f mpegts ";

    private static string FxCopyArgs(FxChunk chunk, string part, double fps)
    {
        var length = Math.Max(0.02, chunk.From.Length);
        var frames = Math.Max(1, (int)Math.Round(length * (fps > 0 ? fps : 30)));
        var args = new StringBuilder();
        // Frame count rather than a duration: a copied span that overshoots by a
        // frame duplicates pictures at the next seam and the decoder trips over
        // the overlapping timestamps.
        args.Append($"-hide_banner -y -ss {Seconds(chunk.From.Start)} -i \"{chunk.From.Path}\" ");
        args.Append($"-frames:v {frames} -t {Seconds(length)} -map 0:v:0 -an -sn -dn -c copy ");
        args.Append(SpanTsOpts);
        args.Append($"\"{part}\"");
        return args.ToString();
    }

    /// <summary>The source-matched encoder plus the source colour tags, as `chunkEncoder` builds them.</summary>
    private static string FxEncoder(PresetArgs built, string source, double fps)
    {
        var args = new StringBuilder();
        args.Append(string.Join(' ', built.V) + " ");
        args.Append(ColorArgs(source));
        args.Append($"-r {Math.Max(1, (int)Math.Round(fps > 0 ? fps : 30))} -fps_mode cfr ");
        return args.ToString();
    }

    private static string FxChunkArgs(FxChunk chunk, string part, PresetArgs built, double fps, string? fade)
    {
        var length = Math.Max(0.02, chunk.From.Length);
        var args = new StringBuilder();
        args.Append($"-hide_banner -y -ss {Seconds(chunk.From.Start)} -t {Seconds(length)} -i \"{chunk.From.Path}\" ");
        args.Append("-map 0:v:0 -an ");
        if (fade is not null) args.Append($"-vf \"fade=t={fade}:st=0:d={Seconds(length)}\" ");
        args.Append(FxEncoder(built, chunk.From.Path, fps));
        args.Append("-sn -dn ");
        args.Append(SpanTsOpts);
        args.Append($"\"{part}\"");
        return args.ToString();
    }

    /// <summary>
    /// Blends the two sides of a join: a blur dissolve, or a soft wipe that
    /// travels across the frame with a feathered edge.
    /// </summary>
    private static string FxOverlapArgs(FxChunk chunk, string part, PresetArgs built, string kind, double fps)
    {
        var d = Math.Max(0.02, chunk.Seconds);
        var rate = Math.Max(1, (int)Math.Round(fps > 0 ? fps : 30));
        var sigma = 12;
        var blur = kind == "blur" ? $",gblur=sigma={sigma}" : "";
        var blend = kind == "wipe" ? "smoothleft" : "fade";

        var graph = new StringBuilder();
        graph.Append($"[0:v]fps={rate},setsar=1,format=yuv420p{blur},setpts=PTS-STARTPTS[a];");
        graph.Append($"[1:v]fps={rate},setsar=1,format=yuv420p{blur},setpts=PTS-STARTPTS[b];");
        graph.Append($"[a][b]xfade=transition={blend}:duration={Seconds(d)}:offset=0[v]");

        var args = new StringBuilder();
        args.Append($"-hide_banner -y -ss {Seconds(chunk.From.Start)} -t {Seconds(d)} -i \"{chunk.From.Path}\" ");
        args.Append($"-ss {Seconds(chunk.To!.Start)} -t {Seconds(d)} -i \"{chunk.To.Path}\" ");
        args.Append($"-filter_complex \"{graph}\" -map \"[v]\" -an ");
        args.Append(FxEncoder(built, chunk.From.Path, fps));
        args.Append("-sn -dn ");
        args.Append(SpanTsOpts);
        args.Append($"\"{part}\"");
        return args.ToString();
    }

    /// <summary>One continuous stream from the spans' PCM pieces, spliced sample to sample.</summary>
    private static string AudioConcatGraph(int count)
    {
        if (count == 1) return "[1:a]anull[aout]";
        var labels = new StringBuilder();
        for (var index = 0; index < count; index++) labels.Append($"[{index + 1}:a]");
        return $"{labels}concat=n={count}:v=0:a=1[aout]";
    }

    private static string EscapeConcatPath(string file) =>
        Path.GetFullPath(file).Replace("\\", "/").Replace("'", "'\\''");

    /// <summary>
    /// Port of `cutWithTransitions` from `server/tasks.mjs`. Only the split second
    /// around each cut is re-encoded; every other span is a straight copy. The
    /// spans are written as MPEG-TS because that carries its own VPS/SPS/PPS:
    /// joining a re-encoded blend with copied MP4 footage in one file makes the
    /// decoder apply the blend's parameter sets to the copied footage, which
    /// corrupts every frame after the first transition.
    /// </summary>
    private static async Task<List<ExportResult>> RunTransitionExportAsync(
        ExportRequest request,
        List<SourcePiece> pieces,
        string kind,
        string ext,
        string dir,
        string baseName,
        IProgress<ExportProgress>? progress,
        Action<string>? log,
        CancellationToken ct)
    {
        var seconds = Math.Clamp(request.TransitionSeconds, 0.1, 3);
        var chunks = await AlignCopyChunksAsync(
            PlanTransitionChunks(GroupPieces(pieces), kind, seconds, request.TransitionScope), ct);
        if (chunks.Count == 0) throw new InvalidOperationException("Nothing is kept, so there is nothing to export.");

        var first = pieces[0];
        var info = await Probe.ReadAsync(first.Path, ct);
        var fps = info.Video is { } video && (video.RFps > 0 || video.Fps > 0) ? (video.RFps > 0 ? video.RFps : video.Fps) : 30;
        var audioRate = info.Audio is { SampleRate: > 0 } rate ? rate.SampleRate : 48000;
        var audioChannels = info.Audio is { Channels: > 0 } channels ? channels.Channels : 2;
        var hasAudio = info.Audio is not null;
        var isHevc = string.Equals(info.Video?.Codec, "hevc", StringComparison.OrdinalIgnoreCase);

        var encoders = new Dictionary<string, PresetArgs>();
        PresetArgs Encoder(string source)
        {
            if (!encoders.TryGetValue(source, out var built))
            {
                built = SmartArgs(source, "ts", false);
                encoders[source] = built;
            }

            return built;
        }

        var total = chunks.Sum(chunk => chunk.Type is "blur" or "wipe" ? chunk.Seconds : Math.Max(0.02, chunk.From.Length));
        var work = AppPaths.Ensure(Path.Combine(AppPaths.Cache, $"fx-{Guid.NewGuid():n}"));
        var output = Target(Path.Combine(dir, $"{Batch.ApplyTemplate(request.NameTemplate, baseName, "", "", 0)}.{ext}"), request.Overwrite);
        var spans = new List<string>();
        var wavs = new List<string?>();
        var lengths = new List<double>();
        var copied = 0;
        var reencoded = 0;
        var totalSpans = chunks.Count;

        try
        {
            for (var i = 0; i < totalSpans; i++)
            {
                ct.ThrowIfCancellationRequested();
                var chunk = chunks[i];
                var part = Path.Combine(work, $"piece-{i:D4}.ts");
                var wav = hasAudio ? Path.Combine(work, $"piece-{i:D4}.wav") : null;
                var length = chunk.Type is "blur" or "wipe" ? Math.Max(0.02, chunk.Seconds) : Math.Max(0.02, chunk.From.Length);
                var audioMap = PieceAudioMap(chunk.From, request);

                string args;
                string stage;
                string? audioFade = null;
                if (chunk.Type == "copy")
                {
                    copied++;
                    stage = $"Copying piece {i + 1}/{totalSpans}";
                    args = FxCopyArgs(chunk, part, fps);
                }
                else if (chunk.Type == "fill")
                {
                    reencoded++;
                    stage = $"Re-encoding piece {i + 1}/{totalSpans}";
                    args = FxChunkArgs(chunk, part, Encoder(chunk.From.Path), fps, null);
                }
                else if (chunk.Type is "blur" or "wipe")
                {
                    reencoded++;
                    stage = chunk.Type == "blur" ? "Blurring each cut" : "Wiping each cut";
                    args = FxOverlapArgs(chunk, part, Encoder(chunk.From.Path), chunk.Type, fps);
                }
                else
                {
                    reencoded++;
                    stage = "Fading each cut";
                    audioFade = chunk.Mode == "out" ? "out" : "in";
                    args = FxChunkArgs(chunk, part, Encoder(chunk.From.Path), fps, audioFade);
                }

                var baseline = lengths.Sum();
                await RunFfmpegAsync(args, line => Report(progress, line, baseline, total, length, stage, log), ct);

                // Audio is taken on its own, primed ahead of the span. Riding on the
                // video command's seek would leave the first AAC frame at each seam
                // unreconstructed, which is audible as a pop.
                if (wav is not null)
                {
                    var wavArgs = chunk.Type is "blur" or "wipe"
                        ? FxOverlapAudioArgs(chunk, wav, audioRate, audioChannels, audioMap ?? "0:a:0?")
                        : FxSpanAudioArgs(chunk, wav, audioRate, audioChannels, audioMap ?? "0:a:0?", audioFade);
                    await RunFfmpegAsync(wavArgs, line => Sink(log)?.Invoke(line), ct);
                }

                spans.Add(part);
                wavs.Add(wav);
                lengths.Add(length);
            }

            // Each entry's planned length is declared, otherwise the demuxer
            // offsets the next span by whatever the previous file really measured.
            var listFile = Path.Combine(work, "list.txt");
            var listing = new StringBuilder();
            for (var i = 0; i < spans.Count; i++)
            {
                listing.AppendLine($"file '{EscapeConcatPath(spans[i])}'");
                listing.AppendLine($"duration {Seconds(lengths[i])}");
            }

            await File.WriteAllTextAsync(listFile, listing.ToString(), ct);

            progress?.Report(new ExportProgress { Fraction = 0.96, Stage = "Joining the cut with its transitions" });

            // The join is one long pass with nothing else to show, so FFmpeg's own
            // clock is asked for and turned into 96% → 99.9% as it copies.
            var joinTotal = lengths.Sum();
            void JoinLine(string line)
            {
                Sink(log)?.Invoke(line);

                var at = ParseTimestamp(line);
                if (at is null || joinTotal <= 0) return;
                progress?.Report(new ExportProgress
                {
                    Fraction = 0.96 + 0.039 * Math.Clamp(at.Value / joinTotal, 0, 1),
                    Stage = "Joining the cut with its transitions",
                    Speed = ParseSpeed(line),
                    Eta = EtaFor(at.Value, joinTotal, line),
                });
            }

            var join = new StringBuilder();
            join.Append($"-hide_banner -stats -stats_period 0.5 -y -f concat -safe 0 -i \"{listFile}\" ");
            if (hasAudio)
            {
                foreach (var wav in wavs) join.Append($"-i \"{wav}\" ");
                join.Append($"-filter_complex \"{AudioConcatGraph(spans.Count)}\" ");
            }

            join.Append("-map 0:v:0? ");
            if (hasAudio) join.Append("-map \"[aout]\" ");
            join.Append("-sn -dn -c:v copy " + (hasAudio ? "" : "-an "));
            // One encoder for the whole cut, so the joins are sample-continuous.
            // Windows' own AAC encoder runs at about twice the speed of the bundled
            // one, so it is asked for first; the bundled one covers machines where
            // it is missing.
            var audioEncoder = $"-c:a aac_mf -b:a 256k -ar {audioRate} -ac {audioChannels} ";
            var tail = new StringBuilder("-avoid_negative_ts make_zero ");
            if (ext is "mp4" or "mov")
            {
                if (isHevc) tail.Append("-tag:v hev1 ");
                tail.Append("-video_track_timescale 90000 ");
                if (request.Faststart) tail.Append("-movflags +faststart ");
            }

            if (ext == "mkv") tail.Append("-f matroska ");

            try
            {
                await RunFfmpegAsync(join + audioEncoder + tail + $"\"{output}\"", JoinLine, ct);
            }
            catch (InvalidOperationException) when (hasAudio)
            {
                log?.Invoke("System audio encoder unavailable, using the bundled one (slower on long exports)");
                try
                {
                    if (File.Exists(output)) File.Delete(output);
                }
                catch
                {
                    // The join rewrites the output anyway.
                }

                await RunFfmpegAsync(
                    join + $"-c:a aac -b:a 256k -ar {audioRate} -ac {audioChannels} " + tail + $"\"{output}\"",
                    JoinLine, ct);
            }

            var flavour = kind == "blur" ? "Blur dissolves" : kind == "wipe" ? "Soft wipes" : "Fades to black";
            var points = chunks.Count(chunk => chunk.Type is "dip" or "blur" or "wipe");
            log?.Invoke($"{flavour} baked into {points} point{(points == 1 ? "" : "s")} · {copied} span{(copied == 1 ? "" : "s")} copied untouched");
            if (chunks.Any(chunk => chunk.Type == "fill"))
                log?.Invoke("Frames before the next keyframe were re-encoded so the cuts stay exact");

            progress?.Report(new ExportProgress { Fraction = 1, Stage = "done" });

            var probed = await ProbeQuiet(output);
            var size = new FileInfo(output).Length;
            var sync = SyncOf(probed, size);
            WarnAboutOutput(sync, request.Faststart, ext, output, log);
            return new List<ExportResult>
            {
                new()
                {
                    Path = output,
                    Size = size,
                    Duration = probed?.Duration ?? lengths.Sum(),
                    Sync = sync,
                },
            };
        }
        finally
        {
            try
            {
                if (Directory.Exists(work)) Directory.Delete(work, recursive: true);
            }
            catch
            {
                // Temp files are cleaned on the next run if they are still held.
            }
        }
    }

    /// <summary>
    /// Writes an animation or a still sequence from every kept span in a single
    /// pass: trim each input, concat them, then palette or encode the result.
    /// </summary>
    private static async Task<List<ExportResult>> RunStillGraphAsync(
        ExportRequest request,
        List<SourcePiece> pieces,
        Preset preset,
        string dir,
        string baseName,
        IProgress<ExportProgress>? progress,
        Action<string>? log,
        CancellationToken ct)
    {
        var built = Presets.Build(request.Preset, request.Options, false);
        var total = pieces.Sum(p => p.Length);
        var gif = preset.Family == "gif";

        var args = new StringBuilder("-hide_banner -y ");
        for (var i = 0; i < pieces.Count; i++)
        {
            var piece = pieces[i];
            args.Append($"-ss {Seconds(piece.Start)} -t {Seconds(piece.Length)} -i \"{piece.Path}\" ");
        }

        var graph = new StringBuilder();
        for (var i = 0; i < pieces.Count; i++)
        {
            var chain = new List<string>();

            if (gif)
            {
                chain.Add($"fps={Math.Max(1, built.GifFps)}");
                chain.Add($"scale={Math.Max(120, built.GifWidth)}:-1:flags=lanczos");
            }
            else
            {
                if (!string.IsNullOrWhiteSpace(request.Options.Scale) && request.Options.Scale != "source" &&
                    int.TryParse(request.Options.Scale, NumberStyles.Any, CultureInfo.InvariantCulture, out var height))
                    chain.Add($"scale=-2:{Math.Max(2, height)}:flags=lanczos");
                if (!string.IsNullOrWhiteSpace(request.Options.Fps) && request.Options.Fps != "source")
                    chain.Add($"fps={request.Options.Fps}");
            }

            chain.Add("setpts=PTS-STARTPTS");
            graph.Append($"[{i}:v]{string.Join(',', chain)}[v{i}];");
        }

        var labels = string.Concat(Enumerable.Range(0, pieces.Count).Select(i => $"[v{i}]"));
        graph.Append($"{labels}concat=n={pieces.Count}:v=1:a=0[c]");

        if (gif)
        {
            graph.Append(";[c]split[a][b];[a]palettegen=stats_mode=diff[p];[b][p]paletteuse=dither=bayer:bayer_scale=3[v]");
        }

        var name = Batch.ApplyTemplate(request.NameTemplate, baseName, "", "", 0);
        var target = gif
            ? Target(Path.Combine(dir, $"{name}.gif"), request.Overwrite)
            : Path.Combine(dir, $"{name}-%04d.{preset.Ext}");

        args.Append($"-filter_complex \"{graph}\" -map \"[{(gif ? "v" : "c")}]\" ");
        args.Append(gif ? "-loop 0 -an " : $"-c:v {(preset.Ext == "png" ? "png" : "mjpeg")} -f image2 ");
        args.Append($"\"{target}\"");

        log?.Invoke($"{preset.Label}: {pieces.Count} span(s)");

        await RunFfmpegAsync(
            args.ToString(),
            line =>
            {
                var seconds = ParseTimestamp(line);
                if (seconds is null || total <= 0) return;
                progress?.Report(new ExportProgress
                {
                    Fraction = Math.Clamp(seconds.Value / total, 0, 0.95),
                    Stage = preset.Label,
                    Speed = ParseSpeed(line),
                    Eta = EtaFor(seconds.Value, total, line),
                });
            },
            ct);

        progress?.Report(new ExportProgress { Fraction = 1, Stage = "done" });

        if (gif)
        {
            var probed = await ProbeQuiet(target);
            var size = new FileInfo(target).Length;
            return new List<ExportResult>
            {
                new() { Path = target, Size = size, Duration = probed?.Duration ?? total, Sync = SyncOf(probed, size) },
            };
        }

        var frameDir = Path.GetDirectoryName(target) ?? dir;
        var stem = Path.GetFileNameWithoutExtension(target).Replace("%04d", "");
        var frames = Directory.EnumerateFiles(frameDir, $"{stem}*.{preset.Ext}").ToList();
        return new List<ExportResult>
        {
            new()
            {
                Path = frameDir,
                Size = frames.Sum(f => new FileInfo(f).Length),
                Duration = total,
                Sync = null,
            },
        };
    }

    private static async Task<MediaInfo?> ProbeQuiet(string path)
    {
        try
        {
            return await Probe.ReadAsync(path);
        }
        catch
        {
            return null;
        }
    }

    private static SyncReport? SyncOf(MediaInfo? info, long size)
    {
        if (info is null) return null;

        var video = info.Video?.Duration ?? 0;
        var audio = info.Audio?.Duration ?? 0;
        var delta = (video - audio) * 1000;

        return new SyncReport
        {
            Duration = info.Duration,
            VideoDuration = video,
            AudioDuration = audio,
            DeltaMs = audio > 0 && video > 0 ? delta : 0,
            Ok = audio <= 0 || video <= 0 || Math.Abs(delta) <= 120,
            Size = size,
        };
    }

    private static void Report(IProgress<ExportProgress>? progress, string line,
        double baseline, double total, double stepTotal, string stage, Action<string>? log)
    {
        // Every FFmpeg line goes on the job, the way `proc.mjs` feeds `ctx.log`,
        // minus the redraw of the progress meter itself.
        if (log is not null && !ProgressNoise(line)) log(line);

        var seconds = ParseTimestamp(line);
        if (seconds is null || total <= 0) return;
        progress?.Report(new ExportProgress
        {
            Fraction = Math.Clamp((baseline + seconds.Value) / total, 0, 0.97),
            Stage = stage,
            Speed = ParseSpeed(line),
            Eta = EtaFor(seconds.Value, stepTotal, line),
        });
    }

    /// <summary>
    /// FFmpeg's `speed=4.53x`, as written on the line, or empty before it says.
    /// </summary>
    public static string ParseSpeed(string line)
    {
        var index = line.LastIndexOf("speed=", StringComparison.Ordinal);
        if (index < 0) return "";

        var span = line[(index + 6)..].Trim();
        var end = span.IndexOfAny(new[] { 'x', ' ' });
        if (end > 0) span = span[..end];

        return double.TryParse(span, NumberStyles.Any, CultureInfo.InvariantCulture, out var speed) && speed > 0
            ? span + "x"
            : "";
    }

    /// <summary>
    /// How long the current step still needs: the seconds it has left at the rate
    /// FFmpeg is running, the same estimate `proc.mjs` computes for its ETA.
    /// </summary>
    private static double EtaFor(double seconds, double stepTotal, string line)
    {
        if (stepTotal <= 0) return 0;

        var speed = ParseSpeed(line);
        if (speed.Length < 2) return 0;
        if (!double.TryParse(speed[..^1], NumberStyles.Any, CultureInfo.InvariantCulture, out var rate)) return 0;
        if (rate <= 0) return 0;

        return Math.Max(0, (stepTotal - Math.Min(stepTotal, seconds)) / rate);
    }

    /// <summary>Lines FFmpeg rewrites many times a second, which only crowd a log.</summary>
    private static bool ProgressNoise(string line) =>
        line.Trim().Length == 0 ||
        line.StartsWith("size=", StringComparison.Ordinal) ||
        (line.StartsWith("frame=", StringComparison.Ordinal) &&
         !line.Contains("video:", StringComparison.Ordinal));

    private static Action<string>? Sink(Action<string>? log) =>
        log is null ? null : line =>
        {
            if (!ProgressNoise(line)) log(line);
        };

    private static string? PieceAudioMap(SourcePiece piece, ExportRequest request)
    {
        if (piece.Audio.Length > 0) return AudioMap(piece.Audio, request.AudioTracks);
        if (request.AudioTrack == "clip")
        {
            if (request.ClipTracks.TryGetValue(piece.Path, out var position))
                return AudioMap($"track:{request.AudioTracks.ElementAtOrDefault(position)?.Index ?? position}", request.AudioTracks);
            return "0:a:0?";
        }

        // The track picked for a recording on the timeline is the track the user
        // hears while cutting, so it wins over the "first track" default. An
        // export that quietly fell back to track 1 was simply the wrong audio.
        if (request.AudioTrack is "first" or "" &&
            request.ClipTracks.TryGetValue(piece.Path, out var picked) &&
            request.AudioTracks.ElementAtOrDefault(0)?.Index != picked)
            return AudioMap($"track:{picked}", request.AudioTracks);

        return AudioMap(request.AudioTrack, request.AudioTracks);
    }

    private static string BuildCopyArgs(SourcePiece piece, string part, string? audioMap, bool keepExtras, string ext)
    {
        var extras = keepExtras && ext == "mkv";
        // The caller has already snapped the start back to a video keyframe, so the
        // seek lands on one and the copy is the exact span asked for. Without that
        // snap, an input-side seek keeps everything from the previous keyframe (a
        // 1 s cut at 1 s came out 2 s long) and the parts no longer line up.
        var args = $"-hide_banner -y -ss {Seconds(piece.Start)} -i \"{piece.Path}\" -t {Seconds(piece.Length)} " +
                   "-map 0:v:0? ";

        if (audioMap is not null) args += $"-map {audioMap} ";
        args += extras ? "-map 0:s? " : "-sn ";
        args += extras ? "-map_chapters 0 " : "-dn -map_chapters -1 ";
        args += "-c copy -avoid_negative_ts make_zero ";
        if (extras) args += "-c:s copy ";
        args += $"\"{part}\"";
        return args;
    }

    private static string BuildEncodeArgs(SourcePiece piece, string part, PresetArgs built,
        string? audioMap, bool keepExtras, bool fadeIn, bool fadeOut, double fadeSeconds)
    {
        if (built.Family == "gif")
        {
            var width = Math.Max(120, built.GifWidth);
            var fps = Math.Max(1, built.GifFps);
            return $"-hide_banner -y -ss {Seconds(piece.Start)} -i \"{piece.Path}\" -t {Seconds(piece.Length)} " +
                   $"-filter_complex \"[0:v]fps={fps},scale={width}:-1:flags=lanczos,split[a][b];" +
                   "[a]palettegen=stats_mode=diff[p];[b][p]paletteuse=dither=bayer:bayer_scale=3[v]\" " +
                   $"-map \"[v]\" -loop 0 -an \"{part}\"";
        }

        var args = new StringBuilder();
        args.Append($"-hide_banner -y -ss {Seconds(piece.Start)} -i \"{piece.Path}\" -t {Seconds(piece.Length)} ");
        args.Append("-map 0:v:0? ");
        if (audioMap is not null) args.Append($"-map {audioMap} ");
        else args.Append("-an ");

        var extras = keepExtras && built.Ext == "mkv";
        if (extras) args.Append("-map 0:s? ");
        args.Append(extras ? "-map_chapters 0 " : "-sn -dn -map_chapters -1 ");

        var filters = new List<string>(built.VideoFilter);
        if (fadeIn && fadeSeconds > 0)
            filters.Add($"fade=t=in:st=0:d={Seconds(fadeSeconds)}");
        if (fadeOut && fadeSeconds > 0)
            filters.Add($"fade=t=out:st={Seconds(Math.Max(0, piece.Length - fadeSeconds))}:d={Seconds(fadeSeconds)}");

        if (filters.Count > 0) args.Append($"-vf \"{string.Join(',', filters)}\" ");

        args.Append(string.Join(' ', built.V) + " ");

        // Still images and GIFs are SDR by construction, so they keep no tags.
        if (built.Family != "imageseq") args.Append(ColorArgs(piece.Path));

        args.Append(string.Join(' ', built.A) + " ");

        if (fadeIn || fadeOut)
        {
            var fade = fadeIn
                ? $"afade=t=in:st=0:d={Seconds(fadeSeconds)}"
                : $"afade=t=out:st={Seconds(Math.Max(0, piece.Length - fadeSeconds))}:d={Seconds(fadeSeconds)}";
            args.Append($"-af \"{fade}\" ");
        }

        if (extras) args.Append("-c:s copy ");
        args.Append(string.Join(' ', built.Container) + " ");
        args.Append($"\"{part}\"");
        return args.ToString();
    }

    private static readonly Dictionary<string, double> FpsCache = new();

    private static double SourceFps(string path)
    {
        if (FpsCache.TryGetValue(path, out var cached)) return cached;

        double fps = 30;
        try
        {
            var info = Probe.ReadAsync(path).GetAwaiter().GetResult();
            var video = info.Video;
            if (video is not null && (video.RFps > 0 || video.Fps > 0)) fps = video.RFps > 0 ? video.RFps : video.Fps;
        }
        catch
        {
            // Fall back to 30 fps; the transition still plays.
        }

        FpsCache[path] = fps;
        return fps;
    }

    private static readonly Dictionary<string, string> ColorCache = new();

    /// <summary>
    /// Colour tags carried over from the source. A re-encode that drops them is
    /// how HDR comes back as washed-out SDR.
    /// </summary>
    private static string ColorArgs(string source)
    {
        if (!ColorCache.TryGetValue(source, out var cached))
        {
            var info = Probe.ReadAsync(source).GetAwaiter().GetResult();
            var video = info.Video;
            var bits = new StringBuilder();
            if (video is not null)
            {
                if (video.ColorPrimaries.Length > 0) bits.Append($"-color_primaries {video.ColorPrimaries} ");
                if (video.ColorTransfer.Length > 0) bits.Append($"-color_trc {video.ColorTransfer} ");
                if (video.ColorSpace.Length > 0) bits.Append($"-colorspace {video.ColorSpace} ");
                if (video.ColorRange.Length > 0) bits.Append($"-color_range {video.ColorRange} ");
            }

            cached = bits.ToString();
            ColorCache[source] = cached;
        }

        return cached;
    }

    // ---- transitions -------------------------------------------------------

    /// <summary>
    /// Smart render keeps the source codec: only the frames are re-encoded, so
    /// the copied and encoded spans still join into one file.
    /// </summary>
    private static PresetArgs SmartArgs(string source, string ext, bool faststart)
    {
        var info = ProbeQuiet(source).GetAwaiter().GetResult();
        var codec = info?.Video?.Codec ?? "";
        var audioCodec = info?.Audio?.Codec ?? "";
        var tenBit = (info?.Video?.PixFmt ?? "").Contains("10", StringComparison.Ordinal);

        var built = new PresetArgs { Ext = ext, Family = "smart" };

        switch (codec)
        {
            case "hevc":
                built.V.AddRange(new[] { "-c:v", "libx265", "-preset", "veryfast", "-crf", "20" });
                break;
            case "av1":
                built.V.AddRange(new[] { "-c:v", "libsvtav1", "-preset", "10", "-crf", "28" });
                break;
            case "vp9":
                built.V.AddRange(new[] { "-c:v", "libvpx-vp9", "-crf", "30", "-b:v", "0", "-row-mt", "1", "-deadline", "good", "-cpu-used", "5" });
                break;
            default:
                built.V.AddRange(new[] { "-c:v", "libx264", "-preset", "veryfast", "-crf", "18" });
                break;
        }

        built.V.AddRange(new[] { "-pix_fmt", tenBit ? "yuv420p10le" : "yuv420p" });

        if (audioCodec.Length > 0)
            built.A.AddRange(new[] { "-c:a", audioCodec == "mp3" ? "libmp3lame" : "aac", "-b:a", "256k" });
        else
            built.A.Add("-an");

        if (ext is "mp4" or "mov")
        {
            if (faststart) built.Container.AddRange(new[] { "-movflags", "+faststart" });
            built.Container.AddRange(new[] { "-video_track_timescale", "90000" });
        }

        built.Notes.Add("source-matched re-encode");
        return built;
    }

    private static PresetArgs ArgsFor(ExportRequest request, string source, bool faststart, Action<string>? log = null)
    {
        var built = request.Mode == "smart"
            ? SmartArgs(source, request.Container, faststart)
            : Presets.Build(request.Preset, request.Options, faststart);

        // `ffmpeg -encoders` lists NVENC, QSV and AMF whatever hardware is in the
        // machine, so a listed encoder can still refuse to start. One frame tells
        // the truth; if it fails the export takes the software path instead of
        // dying halfway through a long job.
        var hardware = HardwareEncoder(built);
        if (hardware is not null && !EncoderUsable(hardware))
        {
            log?.Invoke($"{hardware} is listed but cannot encode on this machine · using the software encoder");
            var options = request.Options.Clone();
            options.Hardware = "none";
            built = request.Mode == "smart"
                ? SmartArgs(source, request.Container, faststart)
                : Presets.Build(request.Preset, options, faststart);
        }

        return built;
    }

    /// <summary>Which hardware encoder the preset arguments ask for, if any.</summary>
    private static string? HardwareEncoder(PresetArgs built)
    {
        for (var i = 0; i < built.V.Count - 1; i++)
        {
            if (built.V[i] != "-c:v") continue;
            var name = built.V[i + 1];
            if (name.EndsWith("_nvenc", StringComparison.OrdinalIgnoreCase) ||
                name.EndsWith("_qsv", StringComparison.OrdinalIgnoreCase) ||
                name.EndsWith("_amf", StringComparison.OrdinalIgnoreCase))
                return name;
        }

        return null;
    }

    private static readonly Dictionary<string, bool> EncoderUsableCache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Encodes one black frame through the encoder to see if it really works.</summary>
    private static bool EncoderUsable(string encoder)
    {
        lock (EncoderUsableCache)
        {
            if (EncoderUsableCache.TryGetValue(encoder, out var known)) return known;
        }

        var code = Ffmpeg.RunAsync(
            $"-hide_banner -nostdin -f lavfi -i color=c=black:s=320x180:r=30:d=0.2 -frames:v 1 " +
            $"-c:v {encoder} -pix_fmt yuv420p -f null -",
            null,
            CancellationToken.None).GetAwaiter().GetResult();

        lock (EncoderUsableCache) EncoderUsableCache[encoder] = code == 0;
        return code == 0;
    }

    private static string? TransitionKind(ExportRequest request, int pieceCount)
    {
        if (request.Transition is not ("dip" or "blur" or "wipe")) return null;
        if (pieceCount == 0) return null;

        // Smart render and lossless both re-encode the pieces when a transition
        // asks for it, so only an encode preset that cannot build new frames is
        // refused here.
        if (request.Mode == "encode")
        {
            var built = Presets.Build(request.Preset, request.Options, false);
            if (built.Family is "copy" or "loudnorm" or "audio" or "imageseq" or "gif") return null;
        }

        if (request.TransitionScope == "joins" && pieceCount < 2) return null;
        return request.Transition;
    }

    private sealed class TransitionChunk
    {
        public SourcePiece From { get; init; } = new();
        public SourcePiece To { get; init; } = new();
        public double Seconds { get; init; }
    }

    private sealed class TransitionPlan
    {
        public List<SourcePiece> Pieces { get; } = new();
        public List<TransitionChunk?> Chunks { get; } = new();
        public double FadeIn { get; set; }
        public double FadeOut { get; set; }
    }

    /// <summary>
    /// Splits the join spans out of the pieces so a blended chunk can be built
    /// from the same source frames, leaving everything else untouched.
    /// </summary>
    private static TransitionPlan PlanTransitions(List<SourcePiece> pieces, string kind, string scope, double seconds)
    {
        var plan = new TransitionPlan();
        var fadeJoins = scope is "joins" or "both";
        var fadeEnds = scope is "ends" or "both";

        foreach (var piece in pieces) plan.Pieces.Add(piece.Snapshot());

        for (var i = 0; i < plan.Pieces.Count - 1; i++)
        {
            var current = plan.Pieces[i];

            if (!fadeJoins || current.Length < seconds * 2 + 0.2)
            {
                plan.Chunks.Add(null);
                continue;
            }

            var next = plan.Pieces[i + 1];
            if (next.Length < seconds * 2 + 0.2)
            {
                plan.Chunks.Add(null);
                continue;
            }

            var chunk = new TransitionChunk
            {
                From = new SourcePiece
                {
                    Path = current.Path,
                    Start = Math.Max(current.Start, current.End - seconds),
                    End = current.End,
                    Label = current.Label,
                    Audio = current.Audio,
                },
                To = new SourcePiece
                {
                    Path = next.Path,
                    Start = next.Start,
                    End = Math.Min(next.End, next.Start + seconds),
                    Label = next.Label,
                    Audio = next.Audio,
                },
                Seconds = seconds,
            };

            current.End -= seconds;
            next.Start += seconds;
            plan.Chunks.Add(chunk);
        }

        if (fadeEnds) plan.FadeIn = plan.FadeOut = seconds;
        return plan;
    }

    private static string BuildTransitionArgs(TransitionChunk chunk, string part, PresetArgs built, string? audioMap, string kind)
    {
        var d = Math.Max(0.02, chunk.Seconds);
        // A wipe travels across the frame with a feathered edge ("wipe soft").
        var mix = kind == "wipe" ? "smoothleft" : "fade";
        var sigma = 12;
        var blur = kind == "blur" ? $",gblur=sigma={sigma}" : "";
        var rate = Math.Max(1, Math.Round(SourceFps(chunk.From.Path)));

        var graph = new StringBuilder();
        graph.Append($"[0:v]fps={rate},setsar=1,format=yuv420p{blur},setpts=PTS-STARTPTS[a];");
        graph.Append($"[1:v]fps={rate},setsar=1,format=yuv420p{blur},setpts=PTS-STARTPTS[b];");
        graph.Append($"[a][b]xfade=transition={mix}:duration={Seconds(d)}:offset=0[v]");

        if (audioMap is not null)
        {
            var spec = audioMap.StartsWith("0:a:", StringComparison.Ordinal)
                ? "a" + audioMap[3..]
                : audioMap.StartsWith("0:", StringComparison.Ordinal)
                    ? audioMap[2..].TrimEnd('?')
                    : "a:0";

            graph.Append($";[0:{spec}][1:{spec}]acrossfade=d={Seconds(d)}:c1=tri:c2=tri,apad,atrim=0:{Seconds(d)}[aud]");
        }

        var args = new StringBuilder();
        args.Append($"-hide_banner -y -ss {Seconds(chunk.From.Start)} -t {Seconds(d)} -i \"{chunk.From.Path}\" ");
        args.Append($"-ss {Seconds(chunk.To.Start)} -t {Seconds(d)} -i \"{chunk.To.Path}\" ");
        args.Append($"-filter_complex \"{graph}\" -map \"[v]\" ");
        args.Append(audioMap is not null ? "-map \"[aud]\" " : "-an ");
        args.Append(string.Join(' ', built.V) + " ");
        args.Append("-c:a aac -b:a 192k ");
        args.Append(string.Join(' ', built.Container) + " ");
        args.Append($"-t {Seconds(d)} \"{part}\"");
        return args.ToString();
    }

    /// <summary>Reads FFmpeg's `time=00:00:12.34` progress stamp, in seconds.</summary>
    public static double? ParseTimestamp(string line)
    {
        var index = line.IndexOf("time=", StringComparison.Ordinal);
        if (index < 0) return null;

        var span = line[(index + 5)..].Trim();
        var end = span.IndexOf(' ');
        if (end > 0) span = span[..end];

        var parts = span.Split(':');
        if (parts.Length != 3) return null;

        if (!double.TryParse(parts[0], NumberStyles.Any, CultureInfo.InvariantCulture, out var hours)) return null;
        if (!double.TryParse(parts[1], NumberStyles.Any, CultureInfo.InvariantCulture, out var minutes)) return null;
        if (!double.TryParse(parts[2], NumberStyles.Any, CultureInfo.InvariantCulture, out var seconds)) return null;

        return hours * 3600 + minutes * 60 + seconds;
    }
}
