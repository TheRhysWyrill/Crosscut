using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace CrossCut.Core;

// ---------------------------------------------------------------------------
// shared
// ---------------------------------------------------------------------------

/// <summary>A stretch of a recording: what the analysis tools report.</summary>
public sealed class SpanRange
{
    public double Start { get; set; }
    public double End { get; set; }
}

/// <summary>One place the app offers to cut, after an analysis run.</summary>
public sealed class AnalyzeSuggestion
{
    public string Kind { get; set; } = "";
    public double Start { get; set; }
    public double End { get; set; }
    public double Time { get; set; }
    public string Label { get; set; } = "";
}

internal static class ToolUtil
{
    private static readonly Regex ClockLine =
        new(@"time=(\d+):(\d+):(\d+(?:\.\d+)?)", RegexOptions.Compiled);

    public static string Num(double value) => value.ToString("0.###", CultureInfo.InvariantCulture);

    public static double? Clock(string line)
    {
        var match = ClockLine.Match(line);
        if (!match.Success) return null;

        var hours = double.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
        var minutes = double.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture);
        var seconds = double.Parse(match.Groups[3].Value, CultureInfo.InvariantCulture);
        return hours * 3600 + minutes * 60 + seconds;
    }

    /// <summary>What FFmpeg said, rather than a generic failure line.</summary>
    public static string Failure(IReadOnlyList<string> tail)
    {
        var useful = tail
            .Where(line => Regex.IsMatch(line, "error|invalid|failed|could not|cannot|no such|unsupported|not found",
                RegexOptions.IgnoreCase))
            .TakeLast(6)
            .ToList();

        if (useful.Count > 0) return string.Join("\n", useful);
        return tail.Count > 0 ? string.Join("\n", tail.TakeLast(6)) : "ffmpeg exited with an error";
    }

    public static SyncReport SyncOf(MediaInfo info, long size)
    {
        var video = info.Video?.Duration ?? 0;
        var audio = info.Audio?.Duration ?? 0;
        var delta = (video - audio) * 1000;

        return new SyncReport
        {
            Duration = info.Duration,
            VideoDuration = video > 0 ? video : info.Duration,
            AudioDuration = audio,
            DeltaMs = audio > 0 && video > 0 ? Math.Round(delta) : 0,
            Ok = audio <= 0 || video <= 0 || Math.Abs(delta) <= 150,
            Size = size,
        };
    }

    public static string UniquePath(string path)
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

    public static string ResolveOutDir(string requested, string source)
    {
        var dir = !string.IsNullOrWhiteSpace(requested)
            ? requested
            : Settings.Current.OutDir.Trim().Length > 0
                ? Settings.Current.OutDir
                : Path.GetDirectoryName(source) ?? AppPaths.Data;

        return AppPaths.Ensure(dir);
    }

    public static string EscapeConcat(string file) =>
        Path.GetFullPath(file).Replace('\\', '/').Replace("'", "'\\''");

    public static string WriteConcatList(IEnumerable<string> files)
    {
        var path = Path.Combine(Path.GetTempPath(), $"crosscut-concat-{Guid.NewGuid():n}.txt");
        var lines = files.Select(file => $"file '{EscapeConcat(file)}'");
        File.WriteAllText(path, string.Join('\n', lines) + "\n");
        return path;
    }

    public static string Timecode(double seconds)
    {
        var s = Math.Max(0, seconds);
        var h = (int)(s / 3600);
        var m = (int)((s % 3600) / 60);
        var sec = (int)(s % 60);
        var ms = (int)((s % 1) * 1000);
        return $"{h:00}-{m:00}-{sec:00}-{ms:000}";
    }
}

// ---------------------------------------------------------------------------
// analyse: silence / black frames / scene changes
// ---------------------------------------------------------------------------

public sealed class AnalyzeRequest
{
    public string Source { get; set; } = "";
    public string Kind { get; set; } = "silence";
    public double NoiseDb { get; set; } = -35;
    public double MinDuration { get; set; } = 1.5;
    public double Threshold { get; set; } = 0.35;
}

public sealed class AnalyzeResult
{
    public string Kind { get; set; } = "silence";
    public double Duration { get; set; }
    public List<SpanRange> Silences { get; set; } = new();
    public List<SpanRange> Speech { get; set; } = new();
    public List<SpanRange> Black { get; set; } = new();
    public List<double> Scenes { get; set; } = new();
    public List<AnalyzeSuggestion> Suggestions { get; set; } = new();
}

/// <summary>
/// Reads a recording once and reports what is quiet, black or a hard cut.
/// Mirrors `analyze` in `server/tasks.mjs`, including the parse of FFmpeg's own
/// detector log lines.
/// </summary>
public static class Analyzer
{
    public static async Task<AnalyzeResult> RunAsync(
        AnalyzeRequest request,
        IProgress<(double Fraction, string Detail)>? progress,
        Action<string>? log,
        CancellationToken ct)
    {
        if (!File.Exists(request.Source)) throw new InvalidOperationException("Source file is missing");

        var info = await Probe.ReadAsync(request.Source);
        var lines = new List<string>();
        var total = info.Duration;

        string args;
        switch (request.Kind)
        {
            case "silence":
                if (info.Audio is null) throw new InvalidOperationException("No audio stream to analyse");
                args = $"-hide_banner -i \"{request.Source}\" -map 0:a:0 " +
                       $"-af \"silencedetect=noise={ToolUtil.Num(request.NoiseDb)}dB:d={ToolUtil.Num(request.MinDuration)}\" " +
                       "-f null -";
                break;

            case "black":
                args = $"-hide_banner -i \"{request.Source}\" -map 0:v:0? " +
                       $"-vf \"blackdetect=d={ToolUtil.Num(request.MinDuration)}:pix_th=0.10:pic_th=0.98\" " +
                       "-an -f null -";
                break;

            case "scene":
                args = $"-hide_banner -i \"{request.Source}\" -map 0:v:0? " +
                       $"-vf \"select='gt(scene,{ToolUtil.Num(request.Threshold)})',showinfo\" " +
                       "-an -f null -";
                break;

            default:
                throw new InvalidOperationException($"Unknown analysis: {request.Kind}");
        }

        var exit = await Ffmpeg.RunAsync(
            args,
            line =>
            {
                lock (lines) lines.Add(line);

                var at = ToolUtil.Clock(line);
                if (at is null || total <= 0) return;
                progress?.Report((Math.Clamp(at.Value / total, 0, 0.97), "Analysing"));
            },
            ct);

        List<string> captured;
        lock (lines) captured = lines.ToList();

        if (exit != 0 && captured.Count == 0) throw new InvalidOperationException(ToolUtil.Failure(captured));

        var result = new AnalyzeResult { Kind = request.Kind, Duration = info.Duration };

        if (request.Kind == "silence")
        {
            var silences = new List<SpanRange>();
            double? open = null;

            foreach (var line in captured)
            {
                var start = Regex.Match(line, @"silence_start:\s*(-?[\d.]+)");
                var end = Regex.Match(line, @"silence_end:\s*(-?[\d.]+)");

                if (start.Success) open = Math.Max(0, Parse(start.Groups[1].Value));
                if (!end.Success) continue;

                var endTime = Parse(end.Groups[1].Value);
                if (open is not null && endTime > open.Value) silences.Add(new SpanRange { Start = open.Value, End = endTime });
                open = null;
            }

            if (open is not null && info.Duration > open.Value)
                silences.Add(new SpanRange { Start = open.Value, End = info.Duration });

            result.Silences = silences;

            var speech = new List<SpanRange>();
            var cursor = 0d;
            foreach (var silence in silences)
            {
                if (silence.Start > cursor + 0.05) speech.Add(new SpanRange { Start = cursor, End = silence.Start });
                cursor = Math.Max(cursor, silence.End);
            }

            if (cursor < info.Duration) speech.Add(new SpanRange { Start = cursor, End = info.Duration });
            result.Speech = speech;

            var minimum = request.MinDuration > 0 ? request.MinDuration : 1.5;
            result.Suggestions = silences
                .Where(silence => silence.End - silence.Start >= minimum)
                .Select((silence, index) => new AnalyzeSuggestion
                {
                    Kind = "silence",
                    Start = silence.Start,
                    End = silence.End,
                    Label = $"silence {index + 1}",
                })
                .ToList();

            log?.Invoke($"Found {silences.Count} silences, {speech.Count} speech blocks");
        }
        else if (request.Kind == "black")
        {
            var black = new List<SpanRange>();
            double? open = null;

            foreach (var line in captured)
            {
                var start = Regex.Match(line, @"black_start:\s*(-?[\d.]+)");
                var end = Regex.Match(line, @"black_end:\s*(-?[\d.]+)");

                if (start.Success) open = Math.Max(0, Parse(start.Groups[1].Value));
                if (!end.Success) continue;

                if (open is not null)
                    black.Add(new SpanRange { Start = open.Value, End = Parse(end.Groups[1].Value) });
                open = null;
            }

            result.Black = black;
            result.Suggestions = black.Select((entry, index) => new AnalyzeSuggestion
            {
                Kind = "black",
                Start = entry.Start,
                End = entry.End,
                Label = $"black {index + 1}",
            }).ToList();

            log?.Invoke($"Found {black.Count} black spans");
        }
        else
        {
            var scenes = new List<double>();
            foreach (var line in captured)
            {
                var match = Regex.Match(line, @"pts_time:\s*([\d.]+)");
                if (!match.Success) continue;

                var time = Parse(match.Groups[1].Value);
                if (!double.IsFinite(time)) continue;
                if (scenes.Count > 0 && time - scenes[^1] <= 0.05) continue;
                scenes.Add(time);
            }

            result.Scenes = scenes;
            result.Suggestions = scenes.Select(time => new AnalyzeSuggestion
            {
                Kind = "scene",
                Time = time,
                Start = time,
                End = time,
                Label = $"scene @ {time.ToString("0.00", CultureInfo.InvariantCulture)}",
            }).ToList();

            log?.Invoke($"Found {scenes.Count} scene changes");
        }

        progress?.Report((1, "done"));
        return result;
    }

    private static double Parse(string text) =>
        double.TryParse(text, NumberStyles.Any, CultureInfo.InvariantCulture, out var value) ? value : 0;
}

// ---------------------------------------------------------------------------
// mux: merge video and audio, with the drift check
// ---------------------------------------------------------------------------

public sealed class MuxRequest
{
    public string Video { get; set; } = "";
    public string Audio { get; set; } = "";
    public string Sync { get; set; } = "copy";
    public double Offset { get; set; }
    public double Ratio { get; set; } = 1;
    public bool KeepOriginalAudio { get; set; }
    public string Container { get; set; } = "mkv";
    public string Name { get; set; } = "";
    public string OutDir { get; set; } = "";
    public int AudioBitrate { get; set; } = 320;
    public bool Faststart { get; set; }
}

public sealed class SyncComparison
{
    public double VideoDuration { get; set; }
    public double AudioDuration { get; set; }
    public double DriftSeconds { get; set; }
    public long DriftMs { get; set; }
    public long Ppm { get; set; }
    public double SuggestedRatio { get; set; } = 1;
    public string AudioCodec { get; set; } = "";
    public int AudioChannels { get; set; }
    public string Suggestion { get; set; } = "";
}

public static class Muxer
{
    private static readonly HashSet<string> Mp4Audio = new(StringComparer.OrdinalIgnoreCase)
    {
        "aac", "mp3", "ac3", "eac3", "alac",
    };

    public static async Task<SyncComparison> CompareAsync(string video, string audio)
    {
        if (!File.Exists(video) || !File.Exists(audio))
            throw new InvalidOperationException("Pick both a video and an audio source");

        var vInfo = await Probe.ReadAsync(video);
        var aInfo = await Probe.ReadAsync(audio);

        var videoDuration = vInfo.Video?.Duration ?? vInfo.Duration;
        if (!(videoDuration > 0)) videoDuration = vInfo.Duration;
        var audioDuration = aInfo.Audio?.Duration ?? aInfo.Duration;
        var drift = audioDuration - videoDuration;

        return new SyncComparison
        {
            VideoDuration = videoDuration,
            AudioDuration = audioDuration,
            DriftSeconds = drift,
            DriftMs = (long)Math.Round(drift * 1000),
            Ppm = videoDuration > 0 ? (long)Math.Round(drift / videoDuration * 1_000_000) : 0,
            SuggestedRatio = videoDuration > 0 ? audioDuration / videoDuration : 1,
            AudioCodec = aInfo.Audio?.Codec ?? "",
            AudioChannels = aInfo.Audio?.Channels ?? 0,
            Suggestion = Math.Abs(drift) < 0.05
                ? "Lengths match. A straight copy mux will be in sync."
                : $"Audio is {Math.Abs(drift).ToString("0.000", CultureInfo.InvariantCulture)}s " +
                  $"{(drift > 0 ? "longer" : "shorter")}. Use Stretch to remove the drift, or Trim to cut the tail.",
        };
    }

    public static async Task<ExportResult> RunAsync(
        MuxRequest request,
        IProgress<(double Fraction, string Detail)>? progress,
        Action<string>? log,
        CancellationToken ct)
    {
        if (!File.Exists(request.Video)) throw new InvalidOperationException("Video file is missing");
        if (!File.Exists(request.Audio)) throw new InvalidOperationException("Audio file is missing");

        var vInfo = await Probe.ReadAsync(request.Video);
        var aInfo = await Probe.ReadAsync(request.Audio);

        var videoDuration = vInfo.Video?.Duration ?? vInfo.Duration;
        if (!(videoDuration > 0)) videoDuration = vInfo.Duration;
        var audioDuration = aInfo.Audio?.Duration ?? aInfo.Duration;
        var offset = request.Offset;
        var mode = request.Sync.Length > 0 ? request.Sync : "copy";
        var keepOriginal = request.KeepOriginalAudio && vInfo.Audio is not null;

        var ext = (request.Container.Length > 0 ? request.Container : "mkv").ToLowerInvariant();
        var outDir = ToolUtil.ResolveOutDir(request.OutDir, request.Video);
        var stem = request.Name.Trim().Length > 0
            ? request.Name.Trim()
            : $"{Path.GetFileNameWithoutExtension(request.Video)} synced";
        var outPath = ToolUtil.UniquePath(
            Path.Combine(outDir, $"{Project.SafeName(stem, "merged")}.{ext}"));

        var args = new StringBuilder("-hide_banner -y ");
        if (offset != 0) args.Append($"-itsoffset {ToolUtil.Num(offset)} ");
        args.Append($"-i \"{request.Video}\" ");
        if (offset != 0) args.Append($"-itsoffset {ToolUtil.Num(offset)} ");
        args.Append($"-i \"{request.Audio}\" ");

        args.Append("-map 0:v:0 -map 1:a:0 ");
        if (keepOriginal) args.Append("-map 0:a:0 ");

        args.Append("-c:v copy -sn -dn ");

        var bitrate = request.AudioBitrate > 0 ? request.AudioBitrate : 320;

        if (mode == "stretch")
        {
            var measured = audioDuration > 0 && videoDuration > 0 ? audioDuration / videoDuration : 1;
            var ratio = request.Ratio > 0 ? request.Ratio : measured;
            var chain = AtempoChain(ratio);
            var filter = chain.Count > 0
                ? string.Join(',', chain) + ",aresample=async=1:first_pts=0"
                : "aresample=async=1:first_pts=0";

            log?.Invoke($"Stretching audio by {ratio.ToString("0.000000", CultureInfo.InvariantCulture)}× " +
                        $"({(ratio - 1).ToString("0.0000", CultureInfo.InvariantCulture)}) " +
                        $"to match {ToolUtil.Num(videoDuration)}s");
            if (chain.Count == 0) log?.Invoke("Ratio is 1.0 — no stretch needed");

            args.Append($"-filter:a \"{filter}\" -c:a aac -b:a {bitrate}k ");
        }
        else if (mode == "trim")
        {
            args.Append("-c:a copy -shortest ");
            log?.Invoke("Trimming audio to the length of the video");
        }
        else
        {
            var copyable = ext is not ("mp4" or "mov") || Mp4Audio.Contains(aInfo.Audio?.Codec ?? "none");
            if (copyable)
            {
                args.Append("-c:a copy ");
                log?.Invoke("Copying audio stream without re-encoding");
            }
            else
            {
                args.Append($"-c:a aac -b:a {bitrate}k ");
                log?.Invoke($"Audio codec {aInfo.Audio?.Codec} is not valid in .{ext}; encoding AAC instead");
            }
        }

        if (keepOriginal) args.Append("-c:a:1 copy ");

        if (ext is "mp4" or "mov")
        {
            args.Append("-video_track_timescale 90000 ");
            if (request.Faststart) args.Append("-movflags +faststart ");
        }

        args.Append($"\"{outPath}\"");

        var total = Math.Max(videoDuration, audioDuration);
        var tail = new List<string>();
        var exit = await Ffmpeg.RunAsync(
            args.ToString(),
            line =>
            {
                lock (tail)
                {
                    tail.Add(line);
                    if (tail.Count > 400) tail.RemoveAt(0);
                }

                var at = ToolUtil.Clock(line);
                if (at is null || total <= 0) return;
                progress?.Report((Math.Clamp(at.Value / total, 0, 0.97), "Muxing"));
            },
            ct);

        if (exit != 0)
        {
            lock (tail) throw new InvalidOperationException(ToolUtil.Failure(tail));
        }

        progress?.Report((1, "done"));

        var stats = ToolUtil.SyncOf(await Probe.ReadAsync(outPath), new FileInfo(outPath).Length);
        log?.Invoke($"Done · video {stats.VideoDuration.ToString("0.000", CultureInfo.InvariantCulture)}s · " +
                    $"audio {stats.AudioDuration.ToString("0.000", CultureInfo.InvariantCulture)}s · " +
                    $"drift {stats.DeltaMs} ms");

        return new ExportResult
        {
            Path = outPath,
            Size = stats.Size,
            Duration = stats.Duration,
            Sync = stats,
        };
    }

    /// <summary>
    /// `atempo` only accepts 0.5–2 per instance, so a long stretch is chained the
    /// way `atempoChain` does: whole factors first, then the remainder.
    /// </summary>
    public static List<string> AtempoChain(double ratio)
    {
        var parts = new List<string>();
        if (!double.IsFinite(ratio) || ratio <= 0) return parts;

        var r = ratio;
        while (r > 2)
        {
            parts.Add("atempo=2");
            r /= 2;
        }

        while (r < 0.5)
        {
            parts.Add("atempo=0.5");
            r /= 0.5;
        }

        if (Math.Abs(r - 1) > 0.0002)
            parts.Add($"atempo={r.ToString("0.000000", CultureInfo.InvariantCulture)}");

        return parts;
    }
}

// ---------------------------------------------------------------------------
// join: several files into one
// ---------------------------------------------------------------------------

public sealed class ConcatRequest
{
    public List<string> Files { get; set; } = new();
    public string Strategy { get; set; } = "auto";
    public string Preset { get; set; } = "h264-mp4";
    public ExportOptions Options { get; set; } = new();
    public string Name { get; set; } = "joined";
    public string OutDir { get; set; } = "";
    public bool Faststart { get; set; }
}

public sealed class ConcatOutcome
{
    public ExportResult Output { get; set; } = new();
    public string Strategy { get; set; } = "copy";
    public bool Compatible { get; set; } = true;
}

public static class Concat
{
    /// <summary>Whether a stream copy can join these two files without decoding.</summary>
    public static bool StreamsMatch(MediaInfo a, MediaInfo b)
    {
        if ((a.Video is null) != (b.Video is null)) return false;

        if (a.Video is not null && b.Video is not null)
        {
            if (a.Video.Codec != b.Video.Codec) return false;
            if (a.Video.Width != b.Video.Width || a.Video.Height != b.Video.Height) return false;
            if (Math.Abs(a.Video.Fps - b.Video.Fps) > 0.01) return false;
            if (a.Video.PixFmt != b.Video.PixFmt) return false;
        }

        if ((a.Audio is null) != (b.Audio is null)) return false;

        if (a.Audio is not null && b.Audio is not null)
        {
            if (a.Audio.Codec != b.Audio.Codec) return false;
            if (a.Audio.SampleRate != b.Audio.SampleRate) return false;
            if (a.Audio.Channels != b.Audio.Channels) return false;
        }

        return true;
    }

    public static async Task<ConcatOutcome> RunAsync(
        ConcatRequest request,
        IProgress<(double Fraction, string Detail)>? progress,
        Action<string>? log,
        CancellationToken ct)
    {
        var files = request.Files.Where(File.Exists).ToList();
        if (files.Count < 2) throw new InvalidOperationException("Pick at least two files to merge");

        var infos = new List<MediaInfo>();
        foreach (var file in files) infos.Add(await Probe.ReadAsync(file));

        var compatible = true;
        for (var i = 1; i < infos.Count; i++)
            if (!StreamsMatch(infos[0], infos[i])) compatible = false;

        var strategy = request.Strategy == "encode" ? "encode" : request.Strategy == "copy" ? "copy" : compatible ? "copy" : "encode";
        if (strategy == "copy" && !compatible)
            throw new InvalidOperationException(
                "Files have different codecs or resolutions, so they cannot be joined without re-encoding. Use Encode mode.");

        var outDir = ToolUtil.ResolveOutDir(request.OutDir, files[0]);
        var preset = Presets.Get(request.Preset);
        var ext = strategy == "copy" ? Path.GetExtension(files[0]).TrimStart('.') : preset.Ext;
        if (ext.Length == 0) ext = "mkv";

        var name = request.Name.Trim().Length > 0
            ? request.Name.Trim()
            : $"merged {DateTime.Now:yyyy-MM-dd}";
        var outPath = ToolUtil.UniquePath(Path.Combine(outDir, $"{Project.SafeName(name, "merged")}.{ext}"));
        var totalDuration = infos.Sum(info => info.Duration);

        if (strategy == "copy")
        {
            log?.Invoke($"Joining {files.Count} files with stream copy");
            var listPath = ToolUtil.WriteConcatList(files);
            try
            {
                var args = new StringBuilder($"-hide_banner -y -f concat -safe 0 -i \"{listPath}\" ");
                args.Append("-map 0:v? -map 0:a? -sn -dn -c copy ");

                if (ext is "mp4" or "mov")
                {
                    args.Append("-video_track_timescale 90000 ");
                    if (request.Faststart) args.Append("-movflags +faststart ");
                }

                args.Append($"\"{outPath}\"");

                var tail = new List<string>();
                var exit = await Ffmpeg.RunAsync(
                    args.ToString(),
                    line =>
                    {
                        lock (tail)
                        {
                            tail.Add(line);
                            if (tail.Count > 400) tail.RemoveAt(0);
                        }

                        var at = ToolUtil.Clock(line);
                        if (at is null || totalDuration <= 0) return;
                        progress?.Report((Math.Clamp(at.Value / totalDuration, 0, 0.97), "Joining files"));
                    },
                    ct);

                if (exit != 0)
                {
                    lock (tail) throw new InvalidOperationException(ToolUtil.Failure(tail));
                }
            }
            finally
            {
                try
                {
                    File.Delete(listPath);
                }
                catch
                {
                    // A leftover list file in the temp folder is harmless.
                }
            }
        }
        else
        {
            log?.Invoke($"Re-encoding {files.Count} files into one");

            var width = infos[0].Video?.Width ?? 0;
            var height = infos[0].Video?.Height ?? 0;
            var withAudio = infos.All(info => info.Audio is not null);

            var args = new StringBuilder("-hide_banner -y ");
            foreach (var file in files) args.Append($"-i \"{file}\" ");

            var graph = new StringBuilder();
            for (var i = 0; i < files.Count; i++)
            {
                var fit = width > 0 && height > 0
                    ? $"scale={width}:{height}:force_original_aspect_ratio=decrease," +
                      $"pad={width}:{height}:(ow-iw)/2:(oh-ih)/2,setsar=1,"
                    : "";
                graph.Append($"[{i}:v:0]{fit}setpts=PTS-STARTPTS[v{i}];");
                if (withAudio) graph.Append($"[{i}:a:0]asetpts=PTS-STARTPTS,aresample=async=1:first_pts=0[a{i}];");
            }

            var labels = string.Concat(Enumerable.Range(0, files.Count)
                .Select(i => withAudio ? $"[v{i}][a{i}]" : $"[v{i}]"));
            graph.Append($"{labels}concat=n={files.Count}:v=1:a={(withAudio ? 1 : 0)}[v]");
            if (withAudio) graph.Append("[a]");

            var built = Presets.Build(request.Preset, request.Options, request.Faststart);

            args.Append($"-filter_complex \"{graph}\" -map \"[v]\" ");
            if (withAudio) args.Append("-map \"[a]\" ");
            args.Append("-sn -dn ");
            args.Append(string.Join(' ', built.V) + " ");
            args.Append(string.Join(' ', built.A) + " ");
            args.Append(string.Join(' ', built.Container) + " ");
            args.Append($"\"{outPath}\"");

            var tail = new List<string>();
            var exit = await Ffmpeg.RunAsync(
                args.ToString(),
                line =>
                {
                    lock (tail)
                    {
                        tail.Add(line);
                        if (tail.Count > 400) tail.RemoveAt(0);
                    }

                    var at = ToolUtil.Clock(line);
                    if (at is null || totalDuration <= 0) return;
                    progress?.Report((Math.Clamp(at.Value / totalDuration, 0, 0.97), "Re-encoding join"));
                },
                ct);

            if (exit != 0)
            {
                lock (tail) throw new InvalidOperationException(ToolUtil.Failure(tail));
            }
        }

        progress?.Report((1, "done"));

        var stats = ToolUtil.SyncOf(await Probe.ReadAsync(outPath), new FileInfo(outPath).Length);
        log?.Invoke($"Output duration {(stats.Duration / 60).ToString("0.00", CultureInfo.InvariantCulture)} min " +
                    $"(expected {(totalDuration / 60).ToString("0.00", CultureInfo.InvariantCulture)} min)");

        if (Math.Abs(stats.Duration - totalDuration) > Math.Max(1.5, totalDuration * 0.002))
            log?.Invoke($"WARNING: joined duration differs by {(stats.Duration - totalDuration).ToString("0.00", CultureInfo.InvariantCulture)}s");
        if (stats.AudioDuration > 0 && !stats.Ok)
            log?.Invoke($"WARNING: A/V drift {stats.DeltaMs} ms");

        return new ConcatOutcome
        {
            Output = new ExportResult
            {
                Path = outPath,
                Size = stats.Size,
                Duration = stats.Duration,
                Sync = stats,
            },
            Strategy = strategy,
            Compatible = compatible,
        };
    }
}

// ---------------------------------------------------------------------------
// verify: decode a finished file end to end
// ---------------------------------------------------------------------------

public sealed class VerifyRequest
{
    public string Path { get; set; } = "";
}

public sealed class VerifyResult
{
    public int DecodeErrors { get; set; }
    public double Duration { get; set; }
    public double FirstErrorAt { get; set; }
    public string FirstError { get; set; } = "";
    public SyncReport? Sync { get; set; }
}

public static class Verifier
{
    public static async Task<VerifyResult> RunAsync(
        VerifyRequest request,
        IProgress<(double Fraction, string Detail)>? progress,
        Action<string>? log,
        CancellationToken ct)
    {
        var file = request.Path;
        if (file.Length == 0) throw new InvalidOperationException("No output to verify");
        if (!File.Exists(file)) throw new InvalidOperationException($"Output is missing: {Path.GetFileName(file)}");

        var info = await Probe.ReadAsync(file);
        var stats = ToolUtil.SyncOf(info, new FileInfo(file).Length);
        var total = info.Duration > 0 ? info.Duration : stats.Duration;

        var video = info.Video is not null ? $"{info.Video.Codec} {info.Video.Width}x{info.Video.Height}" : "no video";
        var audio = info.Audio is not null ? $"{info.Audio.Codec} {info.Audio.SampleRate} Hz" : "no audio";
        log?.Invoke($"{Path.GetFileName(file)} · {ToolUtil.Timecode(total)} · {video} · {audio}");

        if (stats.AudioDuration > 0)
        {
            var side = stats.DeltaMs >= 0 ? "shorter" : "longer";
            log?.Invoke($"Audio is {Math.Abs(stats.DeltaMs)} ms {side} than the picture");
        }

        var errors = new List<(double At, string Line)>();
        var at = 0d;

        var exit = await Ffmpeg.RunAsync(
            $"-hide_banner -v error -i \"{file}\" -map 0:v:0? -map 0:a:0? -f null -",
            line =>
            {
                var time = ToolUtil.Clock(line);
                if (time is not null) at = time.Value;

                if (time is not null && total > 0)
                    progress?.Report((Math.Clamp(time.Value / total, 0, 0.97), "Decoding every frame"));

                var text = line.Trim();
                if (text.Length == 0) return;

                errors.Add((at, text.Length > 240 ? text[..240] : text));
                if (errors.Count <= 12) log?.Invoke(text);
            },
            ct);

        if (exit != 0 && errors.Count == 0)
            throw new InvalidOperationException("FFmpeg could not decode that file.");

        if (errors.Count > 0)
        {
            log?.Invoke($"Decoded {ToolUtil.Timecode(total)} · {errors.Count} decoder complaint{(errors.Count == 1 ? "" : "s")}");
            throw new InvalidOperationException(
                $"{errors.Count} decode error{(errors.Count == 1 ? "" : "s")} · " +
                $"first at {ToolUtil.Timecode(errors[0].At)} · {errors[0].Line}");
        }

        log?.Invoke($"Decoded {ToolUtil.Timecode(total)} · every frame and sample decoded cleanly");
        progress?.Report((1, "done"));

        return new VerifyResult
        {
            DecodeErrors = 0,
            Duration = total,
            Sync = stats,
        };
    }
}
