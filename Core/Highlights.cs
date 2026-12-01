using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace CrossCut.Core;

/// <summary>Where the performance overlay sits in the recording, in source pixels.</summary>
public sealed class OverlayRegion
{
    public int X { get; set; }
    public int Y { get; set; }
    public int W { get; set; }
    public int H { get; set; }
}

/// <summary>One 20 to 60 second stretch worth posting on its own.</summary>
public sealed class HighlightWindow
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string Kind { get; set; } = "solid";
    public double Start { get; set; }
    public double End { get; set; }
    public double Score { get; set; }
    public double Fps { get; set; }
    public double LowFps { get; set; }
    public double Jitter { get; set; }
    public int Stutters { get; set; }
    public int SlowShare { get; set; }
    public double Motion { get; set; }
    public string Note { get; set; } = "";
}

/// <summary>What one scan found, in the shape the queue keeps between sessions.</summary>
public sealed class HighlightsResult
{
    public string Kind { get; set; } = "highlights";
    public double Duration { get; set; }
    public double Fps { get; set; }
    public int Cap { get; set; }
    public OverlayRegion Overlay { get; set; } = new();
    public List<HighlightWindow> Windows { get; set; } = new();
    public List<double> Series { get; set; } = new();
    public int ScannedSeconds { get; set; }
    public int FrozenSeconds { get; set; }
}

/// <summary>One vertical clip to render out of a scanned recording.</summary>
public sealed class ShortRequest
{
    public string Source { get; set; } = "";
    public double Start { get; set; }
    public double End { get; set; }
    public string Kind { get; set; } = "solid";
    public string Label { get; set; } = "Highlight";
    public string Name { get; set; } = "";
    public int Index { get; set; }
    public string Layout { get; set; } = "fit";
    public string OutDir { get; set; } = "";
    public OverlayRegion Overlay { get; set; } = new();
    public int Quality { get; set; } = 19;
}

/// <summary>
/// Highlight scanning and the vertical export, ported from `server/highlights.mjs`.
///
/// A capture is read once at 320x180 grey and every frame is compared with the
/// one before it. A repeated frame means the game did not present a new picture,
/// so the gap between two distinct frames is that frame's real display time --
/// the same number RTSS prints, recovered from the recording alone. Nothing here
/// needs the numbers burned into the overlay, OCR or a model.
///
/// MangoHud redraws its text every frame, so the overlay band is cut away before
/// comparing: otherwise every frame looks new and a still menu reads as a
/// perfect framerate.
/// </summary>
public static class Highlights
{
    public const int MinWindow = 20;
    public const int MaxWindow = 60;
    public const int ShortW = 1080;
    public const int ShortH = 1920;

    private const int ScanW = 320;
    private const int ScanH = 180;
    private const int FrameBytes = ScanW * ScanH;

    /// <summary>Mean pixel delta below which a frame counts as a repeat of the last one.</summary>
    private const double RepeatDelta = 2;
    /// <summary>A whole second below this is a still picture (menu, load, pause), not a slow game.</summary>
    private const double FrozenDelta = 0.4;
    /// <summary>A gap between two distinct frames longer than this is a load, not a slow frame.</summary>
    private const double StallMs = 500;

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false,
    };

    private static string ScanCache => AppPaths.Ensure(Path.Combine(AppPaths.Cache, "highlights"));
    private static string ThumbCache => AppPaths.Ensure(Path.Combine(AppPaths.Cache, "thumbs"));

    private sealed class Bucket
    {
        public int Frames;
        public int Distinct;
        public double Motion;
        public int MotionCount;
        public double MaxDelta;
    }

    private sealed class ScanData
    {
        public double Fps;
        public List<Bucket> Seconds = new();
        public List<double> GapTimes = new();
        public List<double> GapMs = new();
        public string Rejected = "";
    }

    private sealed class Stats
    {
        public double Fps;
        public double LowFps;
        public double Jitter;
        public int Stutters;
        public int StuttersPerMinute;
        public int SlowShare;
        public double Motion;
        public double Frozen;
    }

    // ---- geometry ----------------------------------------------------------

    /// <summary>
    /// Where the performance overlay sits, as a guess from the frame size: a
    /// single line across the top, centred, as MangoHud draws it. The scan
    /// refines the horizontal edges from a real frame below.
    /// </summary>
    public static OverlayRegion OverlayRegion(MediaInfo info, double widthFraction = 0.62)
    {
        var width = info.Video?.Width > 0 ? info.Video.Width : 1920;
        var height = info.Video?.Height > 0 ? info.Video.Height : 1080;
        var w = Math.Max(64, (int)Math.Round((width * widthFraction) / 2) * 2);
        var h = Math.Max(16, (int)Math.Round((height * 0.055) / 2) * 2);
        return new OverlayRegion { X = (int)Math.Round((width - w) / 2.0), Y = 0, W = w, H = h };
    }

    /// <summary>
    /// Read one frame and measure where the overlay's text actually starts and
    /// ends, so the pinned copy can be cropped tight instead of carrying empty
    /// padding that shrinks the numbers once it is scaled up.
    /// </summary>
    private static async Task<OverlayRegion> DetectOverlayAsync(
        string file, MediaInfo info, OverlayRegion region, CancellationToken ct)
    {
        try
        {
            const int probeW = 1280;
            var sourceWidth = info.Video?.Width > 0 ? info.Video.Width : 1920;
            var sourceHeight = info.Video?.Height > 0 ? info.Video.Height : 1080;
            var probeH = Math.Max(2, (int)Math.Round((probeW * (double)sourceHeight) / sourceWidth));
            var bandRows = Math.Max(4, (int)Math.Round(probeH * 0.055));
            var seek = (info.Duration > 0 ? info.Duration : 0) * 0.35;

            var args =
                $"-v error -nostdin -ss {Num(seek, 2)} -i \"{file}\" -frames:v 1 " +
                $"-vf \"crop=iw:{bandRows}:0:0,scale={probeW}:{bandRows}:flags=neighbor\" " +
                "-pix_fmt rgb24 -f rawvideo -";

            using var process = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = Ffmpeg.Exe,
                    Arguments = args,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                },
            };

            if (!process.Start()) return region;

            using var buffer = new MemoryStream();
            var stderr = process.StandardError.ReadToEndAsync(ct);
            await process.StandardOutput.BaseStream.CopyToAsync(buffer, ct);
            await process.WaitForExitAsync(ct);
            await stderr;

            var data = buffer.ToArray();
            if (data.Length < probeW * bandRows * 3) return region;

            // A column belongs to the overlay when it holds a bright, saturated pixel.
            var columns = new bool[probeW];
            for (var y = 0; y < bandRows; y++)
            {
                for (var x = 0; x < probeW; x++)
                {
                    var i = (y * probeW + x) * 3;
                    int r = data[i], g = data[i + 1], b = data[i + 2];
                    var max = Math.Max(r, Math.Max(g, b));
                    var min = Math.Min(r, Math.Min(g, b));
                    if (max >= 190 && max - min >= 40) columns[x] = true;
                }
            }

            var first = -1;
            var last = -1;
            for (var x = 0; x < probeW; x++)
            {
                if (!columns[x]) continue;
                if (first < 0) first = x;
                last = x;
            }

            if (first < 0) return region;

            var scale = sourceWidth / (double)probeW;
            var pad = (int)Math.Round(14 * scale);
            var left = Math.Clamp((int)Math.Round(first * scale) - pad, 0, sourceWidth - 8);
            var right = Math.Clamp((int)Math.Round(last * scale) + pad, left + 8, sourceWidth);
            var width = (int)Math.Round((right - left) / 2.0) * 2;

            // Reject a detection that grabbed the whole frame or almost nothing.
            if (width < sourceWidth * 0.15 || width > sourceWidth * 0.95) return region;

            return new OverlayRegion { X = left, Y = region.Y, W = width, H = region.H };
        }
        catch
        {
            return region;
        }
    }

    // ---- the scan ----------------------------------------------------------

    public static async Task<HighlightsResult> ScanAsync(
        string file, bool force, Action<double, string>? progress, Action<string>? log, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(file) || !File.Exists(file))
            throw new InvalidOperationException("Source file is missing");

        var info = await Probe.ReadAsync(file, ct);
        if (info.Video is null) throw new InvalidOperationException("This recording has no video to scan");

        var baseRegion = OverlayRegion(info);
        var overlay = await DetectOverlayAsync(file, info, baseRegion, ct);
        var key = Signature(file, $"{Num(info.Duration, 3)}|{overlay.W}|v4");

        var disk = Path.Combine(ScanCache, $"{key}.json");
        if (!force)
        {
            try
            {
                if (File.Exists(disk))
                {
                    var stored = JsonSerializer.Deserialize<HighlightsResult>(File.ReadAllText(disk), Json);
                    if (stored is { Overlay.W: > 0, ScannedSeconds: > 0 })
                    {
                        log?.Invoke($"Reused the previous scan of {Path.GetFileName(file)}");
                        return stored;
                    }
                }
            }
            catch
            {
                // Not scanned yet, or the stored copy is damaged; scan again.
            }
        }

        progress?.Invoke(0, "Reading frames");
        log?.Invoke(
            $"Scanning {Path.GetFileName(file)} at {info.Video.Width}x{info.Video.Height} {Num(info.Video.Fps, 3)} fps");

        var data = await Task.Run(() => ReadCapture(file, info, overlay, progress, ct), ct);
        ct.ThrowIfCancellationRequested();

        var valid = data.Seconds.Select(s => s.Frames > 0 && s.MaxDelta >= FrozenDelta).ToList();
        var perSecondFps = data.Seconds.Select(s => (double)s.Distinct).ToList();
        var allFps = perSecondFps.Where((value, index) => valid[index] && value > 0).ToList();
        if (allFps.Count == 0) throw new InvalidOperationException("Could not read any moving picture from this recording");

        var cap = Math.Max(1, (int)Math.Round(Percentile(allFps, 0.9)));
        var sessionGap = Median(data.GapMs);
        var motionFloor = Percentile(
            data.Seconds
                .Where((_, index) => valid[index])
                .Select(s => s.MotionCount > 0 ? s.Motion / s.MotionCount : 0)
                .ToList(),
            0.35);

        var lowFlags = data.Seconds
            .Select((s, index) => valid[index] && s.Distinct > 0 && s.Distinct <= cap * 0.82)
            .ToList();

        var shakyFlags = new List<bool>(data.Seconds.Count);
        for (var index = 0; index < data.Seconds.Count; index++)
        {
            if (!valid[index] || lowFlags[index])
            {
                shakyFlags.Add(false);
                continue;
            }

            var from = LowerBound(data.GapTimes, index);
            var to = LowerBound(data.GapTimes, index + 1);
            var gaps = data.GapMs.Skip(from).Take(Math.Max(0, to - from)).Where(v => v <= StallMs).ToList();
            if (gaps.Count < 4)
            {
                shakyFlags.Add(false);
                continue;
            }

            var mid = Median(gaps);
            var spread = mid > 0 ? (Percentile(gaps, 0.9) - mid) / mid : 0;
            var hitches = gaps.Count(v => v > sessionGap * 1.4);
            shakyFlags.Add(spread > 0.18 || hitches >= Math.Max(2, gaps.Count * 0.12));
        }

        var solidFlags = data.Seconds
            .Select((s, index) =>
                valid[index] && !lowFlags[index] && !shakyFlags[index] &&
                (s.MotionCount > 0 ? s.Motion / s.MotionCount : 0) >= motionFloor)
            .ToList();

        var windows = new List<HighlightWindow>();

        void AddWindow(double start, double length)
        {
            var span = Math.Clamp(length, MinWindow, MaxWindow);
            var from = Math.Clamp(start, 0, Math.Max(0, info.Duration - span));
            var stats = WindowStats(data, from, from + span, cap);
            if (stats is null || stats.Frozen > 0.5) return;

            // A window that is barely moving is a menu, a logo or a pause, whatever
            // its framerate says. It is not a clip anyone would post.
            if (stats.Motion < motionFloor * 0.7) return;

            // Where the window was suggested from is only a hint: the frames inside
            // it decide the badge, so a run of steady seconds that contains a real
            // drop is reported as a drop.
            var kind = Classify(stats, cap);
            double score;
            if (kind == "dip")
                score = stats.SlowShare * 3 + (1 - stats.LowFps / Math.Max(1, cap)) * 40;
            else if (kind == "shaky")
                score = stats.Jitter * 2 + stats.StuttersPerMinute;
            else
                score = (stats.Motion / Math.Max(0.5, motionFloor)) * 25 + (stats.Fps / Math.Max(1, cap)) * 30 - stats.Jitter * 2;

            windows.Add(new HighlightWindow
            {
                Kind = kind,
                Start = Math.Round(from * 100) / 100,
                End = Math.Round((from + span) * 100) / 100,
                Score = Math.Round(score * 10) / 10,
                Fps = stats.Fps,
                LowFps = stats.LowFps,
                Jitter = stats.Jitter,
                Stutters = stats.StuttersPerMinute,
                SlowShare = stats.SlowShare,
                Motion = stats.Motion,
                Note = NoteFor(kind, stats, cap),
            });
        }

        // A dip reads best with a little healthy gameplay in front of it, so the
        // window opens early and lets the drop land inside the clip.
        foreach (var (from, to) in RunsOf(lowFlags, 2))
        {
            var length = Math.Clamp(to - from + 16, MinWindow, MaxWindow);
            AddWindow(from - Math.Min(11, Math.Max(0, length - (to - from) - 4)), length);
        }

        foreach (var (from, to) in RunsOf(shakyFlags, 3))
        {
            AddWindow((from + to) / 2.0 - MaxWindow / 2.0, Math.Clamp(to - from + 14, MinWindow, MaxWindow));
        }

        foreach (var (from, to) in RunsOf(solidFlags, 16))
        {
            // Prefer the busiest stretch of a long steady run.
            var span = Math.Clamp(to - from, MinWindow, MaxWindow);
            double bestFrom = from;
            var bestMotion = -1.0;
            var last = Math.Max(from, to - span);
            var step = Math.Max(1, (int)Math.Floor((to - from) / 24.0));
            for (var cursor = from; cursor <= last; cursor += step)
            {
                var stats = WindowStats(data, cursor, cursor + span, cap);
                if (stats is not null && stats.Motion > bestMotion)
                {
                    bestMotion = stats.Motion;
                    bestFrom = cursor;
                }
            }

            AddWindow(bestFrom, span);
        }

        // Keep the strongest of each kind, drop anything that mostly overlaps a
        // better window of the same badge, and cap the list to something a person
        // can read.
        var order = new Dictionary<string, int> { ["solid"] = 0, ["shaky"] = 1, ["dip"] = 2 };
        windows.Sort((a, b) =>
        {
            var byKind = order.GetValueOrDefault(a.Kind, 3) - order.GetValueOrDefault(b.Kind, 3);
            return byKind != 0 ? byKind : b.Score.CompareTo(a.Score);
        });

        var kept = new List<HighlightWindow>();
        var perKind = new Dictionary<string, int> { ["solid"] = 0, ["shaky"] = 0, ["dip"] = 0 };
        foreach (var candidate in windows)
        {
            if (perKind.GetValueOrDefault(candidate.Kind) >= 4) continue;

            var overlaps = kept.Any(entry =>
            {
                if (entry.Kind != candidate.Kind) return false;
                var shared = Math.Min(entry.End, candidate.End) - Math.Max(entry.Start, candidate.Start);
                return shared > (candidate.End - candidate.Start) * 0.5;
            });

            if (overlaps) continue;

            kept.Add(candidate);
            perKind[candidate.Kind] = perKind.GetValueOrDefault(candidate.Kind) + 1;
        }

        var result = new HighlightsResult
        {
            Duration = Math.Round(info.Duration * 100) / 100,
            Fps = data.Fps,
            Cap = cap,
            Overlay = overlay,
            Windows = kept,
            Series = perSecondFps.Select((value, index) => valid[index] ? value : -1).ToList(),
            ScannedSeconds = data.Seconds.Count,
            FrozenSeconds = valid.Count(value => !value),
        };

        try
        {
            File.WriteAllText(disk, JsonSerializer.Serialize(result, Json));
        }
        catch
        {
            // The scan is still usable without its cache.
        }

        progress?.Invoke(100, "Scanned");
        log?.Invoke(
            $"{kept.Count} windows · cap {cap} fps · {result.FrozenSeconds}s of still picture left out");

        return result;
    }

    /// <summary>
    /// Decode the file once, streaming grey frames, and build a per-second
    /// picture of what the game was doing.
    /// </summary>
    private static ScanData ReadCapture(
        string file, MediaInfo info, OverlayRegion overlay, Action<double, string>? progress, CancellationToken ct)
    {
        var fps = info.Video?.Fps > 0 ? info.Video.Fps : 60;
        var duration = info.Duration;
        var totalFrames = Math.Max(1, (int)Math.Round(duration * fps));

        // The overlay is cut away first: its changing numbers are not motion.
        var filter = $"crop=iw:ih-{overlay.H}:0:{overlay.H},scale={ScanW}:{ScanH}:flags=fast_bilinear,format=gray";
        var args = $"-v error -nostdin -i \"{file}\" -an -vf \"{filter}\" -f rawvideo -";

        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = Ffmpeg.Exe,
                Arguments = args,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            },
        };

        if (!process.Start()) throw new InvalidOperationException("FFmpeg could not be started.");
        process.BeginErrorReadLine();

        var rejected = new StringBuilder();
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is null) return;
            rejected.Append(e.Data).Append('\n');
            if (rejected.Length > 1600) rejected.Remove(0, rejected.Length - 800);
        };

        var data = new ScanData { Fps = fps };
        var seconds = data.Seconds;
        var gapTimes = data.GapTimes;
        var gapMs = data.GapMs;

        var frame = 0;
        var lastDistinct = 0;
        var bucket = new Bucket();

        var current = new byte[FrameBytes];
        var previous = new byte[FrameBytes];
        var hasPrevious = false;

        try
        {
            var stream = process.StandardOutput.BaseStream;
            while (true)
            {
                ct.ThrowIfCancellationRequested();

                var got = ReadExact(stream, current, FrameBytes);
                if (got < FrameBytes) break;

                frame++;

                if (hasPrevious)
                {
                    long sum = 0;
                    for (var i = 0; i < FrameBytes; i++) sum += Math.Abs(current[i] - previous[i]);
                    var delta = sum / (double)FrameBytes;
                    if (delta > bucket.MaxDelta) bucket.MaxDelta = delta;

                    if (delta >= RepeatDelta)
                    {
                        var gap = frame - lastDistinct;
                        var ms = (gap / fps) * 1000;
                        bucket.Distinct++;
                        bucket.Motion += delta;
                        bucket.MotionCount++;
                        gapTimes.Add(frame / fps);
                        gapMs.Add(ms);
                        lastDistinct = frame;
                    }
                }
                else
                {
                    lastDistinct = frame;
                }

                bucket.Frames++;
                if (frame % Math.Round(fps) == 0)
                {
                    seconds.Add(bucket);
                    bucket = new Bucket();

                    if (frame % Math.Round(fps * 10) == 0)
                        progress?.Invoke(Math.Min(96, (frame / (double)totalFrames) * 96), $"Scanned {Math.Round(frame / fps)}s");
                }

                Buffer.BlockCopy(current, 0, previous, 0, FrameBytes);
                hasPrevious = true;
            }

            if (bucket.Frames > 0) seconds.Add(bucket);
        }
        finally
        {
            try
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
            }
            catch
            {
                // Already gone.
            }
        }

        ct.ThrowIfCancellationRequested();
        if (process.ExitCode != 0 && frame == 0)
            throw new InvalidOperationException(rejected.ToString().Trim() is { Length: > 0 } text
                ? text
                : "FFmpeg could not read this recording");

        data.Rejected = rejected.ToString();
        return data;
    }

    private static int ReadExact(Stream stream, byte[] buffer, int count)
    {
        var total = 0;
        while (total < count)
        {
            var read = stream.Read(buffer, total, count - total);
            if (read <= 0) break;
            total += read;
        }

        return total;
    }

    // ---- statistics --------------------------------------------------------

    /// <summary>
    /// Frametime facts for one window, in the same terms a framerate overlay
    /// uses. A gap longer than half a second is not a slow frame, it is a load or
    /// a pause that happened to sit inside the window: dropped, so one menu cannot
    /// decide the badge. Jitter is measured from percentiles rather than a
    /// standard deviation for the same reason -- one outlier should not outweigh
    /// the rest of the clip.
    /// </summary>
    private static Stats? WindowStats(ScanData data, double start, double end, int cap)
    {
        var from = LowerBound(data.GapTimes, start);
        var to = LowerBound(data.GapTimes, end);
        var gaps = data.GapMs.Skip(from).Take(Math.Max(0, to - from)).Where(v => v <= StallMs).ToList();
        if (gaps.Count < 10) return null;

        var gapMedian = Median(gaps);
        // Throughput, not the middle frame: a clip that alternates 60 and 30 should
        // read as roughly 45, the way the eye sees it, not as a clean 60.
        var gapMean = gaps.Average();
        var fps = gapMean > 0 ? 1000 / gapMean : 0;
        var slowest = Percentile(gaps, 0.99);
        var p90 = Percentile(gaps, 0.9);
        var jitter = gapMedian > 0 ? ((p90 - gapMedian) / gapMedian) * 100 : 0;
        var stutters = gaps.Count(v => v > gapMedian * 1.4);
        var slowEdge = cap > 0 ? 1000 / (cap * 0.8) : gapMedian * 1.25;
        var slowShare = gaps.Count(v => v > slowEdge) / (double)gaps.Count;

        var fromSecond = Math.Clamp((int)Math.Floor(start), 0, Math.Max(0, data.Seconds.Count - 1));
        var toSecond = Math.Clamp((int)Math.Ceiling(end), 0, data.Seconds.Count);
        var slice = data.Seconds.Skip(fromSecond).Take(Math.Max(0, toSecond - fromSecond)).ToList();
        var motion = slice.Count > 0
            ? slice.Average(s => s.MotionCount > 0 ? s.Motion / s.MotionCount : 0)
            : 0;
        var frozen = slice.Count > 0
            ? slice.Count(s => s.Frames > 0 && s.MaxDelta < FrozenDelta) / (double)slice.Count
            : 0;

        return new Stats
        {
            Fps = Math.Round(fps * 10) / 10,
            LowFps = slowest > 0 ? Math.Round((1000 / slowest) * 10) / 10 : 0,
            Jitter = Math.Round(jitter * 10) / 10,
            Stutters = stutters,
            StuttersPerMinute = (int)Math.Round((stutters / Math.Max(0.5, end - start)) * 60),
            SlowShare = (int)Math.Round(slowShare * 100),
            Motion = Math.Round(motion * 10) / 10,
            Frozen = frozen,
        };
    }

    /// <summary>
    /// A window is judged on what actually happened inside it: a real share of the
    /// clip below four fifths of the framerate the recording otherwise held is a
    /// dip, uneven spacing at that framerate is shaky, and nothing is solid by
    /// default.
    /// </summary>
    private static string Classify(Stats stats, int cap)
    {
        if (stats.SlowShare >= 15) return "dip";
        if (stats.Fps > 0 && stats.Fps < cap * 0.9) return "dip";
        if (stats.Jitter >= 12 || stats.StuttersPerMinute >= 20) return "shaky";
        return "solid";
    }

    private static string NoteFor(string kind, Stats stats, int cap) => kind switch
    {
        "dip" => $"{stats.SlowShare}% of it under {Math.Round(cap * 0.8):0} fps · worst frame {stats.LowFps:0.#} fps",
        "shaky" => $"{stats.Fps:0.#} fps but uneven · {stats.StuttersPerMinute} hitches a minute",
        _ => $"{stats.Fps:0.#} fps, steady · {stats.LowFps:0.#} fps 1% low",
    };

    private static List<(int From, int To)> RunsOf(IReadOnlyList<bool> flags, int minimum)
    {
        var found = new List<(int From, int To)>();
        var start = -1;
        for (var i = 0; i < flags.Count; i++)
        {
            if (flags[i])
            {
                if (start < 0) start = i;
            }
            else if (start >= 0)
            {
                found.Add((start, i));
                start = -1;
            }
        }

        if (start >= 0) found.Add((start, flags.Count));

        var merged = new List<(int From, int To)>();
        foreach (var run in found)
        {
            if (merged.Count > 0 && run.From - merged[^1].To <= 3)
                merged[^1] = (merged[^1].From, run.To);
            else
                merged.Add(run);
        }

        return merged.Where(run => run.To - run.From >= minimum).ToList();
    }

    private static double Median(List<double> values)
    {
        if (values.Count == 0) return 0;
        var sorted = values.OrderBy(v => v).ToList();
        var mid = sorted.Count >> 1;
        return sorted.Count % 2 == 1 ? sorted[mid] : (sorted[mid - 1] + sorted[mid]) / 2;
    }

    private static double Percentile(List<double> values, double p)
    {
        if (values.Count == 0) return 0;
        var sorted = values.OrderBy(v => v).ToList();
        return sorted[Math.Clamp((int)Math.Round((sorted.Count - 1) * p), 0, sorted.Count - 1)];
    }

    private static int LowerBound(List<double> times, double value)
    {
        int low = 0, high = times.Count;
        while (low < high)
        {
            var mid = (low + high) >> 1;
            if (times[mid] < value) low = mid + 1;
            else high = mid;
        }

        return low;
    }

    // ---- vertical export ---------------------------------------------------

    /// <summary>
    /// Build the filter graph that turns one window of a 16:9 capture into a 9:16
    /// clip with the overlay lifted out and pinned where it stays readable.
    ///
    /// `fit` keeps the whole frame at full width, so the HUD, the corners and the
    /// overlay's outer columns all survive; blurred fill covers the rest. `crop`
    /// fills the canvas with picture and loses both sides.
    /// </summary>
    public static string ShortFilter(MediaInfo info, OverlayRegion overlay, string layout)
    {
        var width = info.Video?.Width > 0 ? info.Video.Width : 1920;
        var height = info.Video?.Height > 0 ? info.Video.Height : 1080;
        var gameH = height - overlay.H;
        var stripH = Math.Max(2, (int)Math.Round((ShortW * overlay.H) / (double)overlay.W / 2) * 2);
        const int stripY = 168;
        const int pad = 22;

        if (layout == "crop")
        {
            var cropW = (int)Math.Round((gameH * 9) / 16.0 / 2) * 2;
            var cropX = (int)Math.Round((width - cropW) / 2.0);
            return string.Join(";",
                "[0:v]split=2[cg][cs]",
                $"[cg]crop={width}:{gameH}:0:{overlay.H},crop={cropW}:{gameH}:{cropX}:0,scale={ShortW}:{ShortH}:flags=lanczos,setsar=1[game]",
                $"[cs]crop={overlay.W}:{overlay.H}:{overlay.X}:{overlay.Y},scale={ShortW}:{stripH}:flags=lanczos,setsar=1[strip]",
                $"[game]drawbox=x=0:y={stripY - pad}:w={ShortW}:h={stripH + pad * 2}:color=black@0.45:t=fill[boxed]",
                $"[boxed][strip]overlay=0:{stripY}[out]");
        }

        var bandH = Math.Max(2, (int)Math.Round((ShortW * gameH) / (double)width / 2) * 2);
        var bandY = (int)Math.Round((ShortH - bandH) / 2.0);
        return string.Join(";",
            "[0:v]split=3[g][b][s]",
            $"[g]crop={width}:{gameH}:0:{overlay.H},scale={ShortW}:{bandH}:flags=lanczos,setsar=1[game]",
            $"[b]scale={ShortW}:{ShortH}:force_original_aspect_ratio=increase,crop={ShortW}:{ShortH},gblur=sigma=40[bg]",
            $"[s]crop={overlay.W}:{overlay.H}:{overlay.X}:{overlay.Y},scale={ShortW}:{stripH}:flags=lanczos,setsar=1[strip]",
            $"[bg][game]overlay=0:{bandY}[base]",
            $"[base]drawbox=x=0:y={stripY - pad}:w={ShortW}:h={stripH + pad * 2}:color=black@0.45:t=fill[boxed]",
            $"[boxed][strip]overlay=0:{stripY}[out]");
    }

    public static async Task<List<ExportResult>> ExportShortAsync(
        ShortRequest request, Action<double, string>? progress, Action<string>? log, CancellationToken ct)
    {
        var source = request.Source;
        if (string.IsNullOrWhiteSpace(source) || !File.Exists(source))
            throw new InvalidOperationException("Source file is missing");

        var info = await Probe.ReadAsync(source, ct);
        if (info.Video is null) throw new InvalidOperationException("This source has no video to cut");

        var start = Math.Max(0, request.Start);
        var end = Math.Min(info.Duration, request.End);
        var span = end - start;
        if (!(span > 0.5)) throw new InvalidOperationException("That window is empty");

        var overlay = request.Overlay is { W: > 8 } ? request.Overlay : OverlayRegion(info);
        var layout = request.Layout == "crop" ? "crop" : "fit";
        var quality = Math.Clamp(request.Quality > 0 ? request.Quality : 19, 12, 30);

        var outDir = !string.IsNullOrWhiteSpace(request.OutDir)
            ? request.OutDir
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "CrossCut exports");
        AppPaths.Ensure(outDir);

        var baseName = request.Name.Length > 0 ? request.Name : Path.GetFileNameWithoutExtension(source);
        var label = request.Label.Length > 0
            ? request.Label
            : request.Kind.Length > 0 ? request.Kind : "Highlight";
        var suffix = request.Index > 0 ? $" {request.Index}" : "";
        var target = UniquePath(Path.Combine(outDir, $"{SafeName($"{baseName} - {label}{suffix}", "short")}.mp4"));

        var graph = ShortFilter(info, overlay, layout);

        var args = string.Join(" ",
            "-v error -nostdin",
            $"-ss {Num(start, 3)}",
            $"-t {Num(span, 3)}",
            $"-i \"{source}\"",
            $"-filter_complex \"{graph}\"",
            "-map \"[out]\"",
            "-map \"0:a:0?\"",
            "-c:v libx264",
            "-preset veryfast",
            $"-crf {quality}",
            "-pix_fmt yuv420p",
            "-profile:v high",
            "-c:a aac",
            "-b:a 192k",
            "-movflags +faststart",
            $"-y \"{target}\"");

        progress?.Invoke(0, $"Rendering {Math.Round(span)}s");
        log?.Invoke(
            $"{Path.GetFileName(source)} {Num(start, 1)}s → {Num(end, 1)}s · {layout} · {ShortW}x{ShortH}");

        var errors = new List<string>();
        var exit = await Ffmpeg.RunAsync(args, line =>
        {
            var stamp = Exporter.ParseTimestamp(line);
            if (stamp is not null && span > 0)
                progress?.Invoke(Math.Clamp(stamp.Value / span * 100, 0, 99), $"Rendering {Math.Round(span)}s");

            if (line.Contains("error", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("invalid", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("failed", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("could not", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("no such", StringComparison.OrdinalIgnoreCase))
            {
                errors.Add(line);
                if (errors.Count > 40) errors.RemoveAt(0);
            }
        }, ct);

        if (exit != 0 || ct.IsCancellationRequested)
        {
            try
            {
                File.Delete(target);
            }
            catch
            {
                // Nothing was written.
            }

            if (ct.IsCancellationRequested) throw new OperationCanceledException(ct);

            throw new InvalidOperationException(errors.Count > 0
                ? string.Join("\n", errors.TakeLast(4))
                : "FFmpeg could not render that clip");
        }

        progress?.Invoke(100, "Rendered");

        var size = new FileInfo(target).Length;
        double duration = span;
        try
        {
            var outputInfo = await Probe.ReadAsync(target, ct);
            if (outputInfo.Duration > 0) duration = outputInfo.Duration;
        }
        catch
        {
            // The clip is written; the probe is only for the duration shown.
        }

        return new List<ExportResult> { new() { Path = target, Size = size, Duration = duration } };
    }

    // ---- helpers -----------------------------------------------------------

    private static string Num(double value, int decimals) =>
        value.ToString("F" + decimals, CultureInfo.InvariantCulture);

    /// <summary>Electron's `safeName`: strip what Windows forbids, collapse spaces, trim dots.</summary>
    public static string SafeName(string name, string fallback)
    {
        var builder = new StringBuilder();
        foreach (var ch in name ?? "")
        {
            if (ch < 0x20 || "<>:\"/\\|?*".Contains(ch)) continue;
            builder.Append(char.IsWhiteSpace(ch) ? ' ' : ch);
        }

        var cleaned = System.Text.RegularExpressions.Regex.Replace(builder.ToString(), @"\s+", " ").Trim().TrimEnd('.', ' ');
        return cleaned.Length > 0 ? cleaned[..Math.Min(120, cleaned.Length)] : fallback;
    }

    /// <summary>Never overwrite silently: file.mp4 becomes file (2).mp4.</summary>
    public static string UniquePath(string target)
    {
        if (!File.Exists(target)) return target;

        var dir = Path.GetDirectoryName(target) ?? "";
        var ext = Path.GetExtension(target);
        var stem = Path.GetFileNameWithoutExtension(target);

        for (var i = 2; i < 5000; i++)
        {
            var next = Path.Combine(dir, $"{stem} ({i}){ext}");
            if (!File.Exists(next)) return next;
        }

        return Path.Combine(dir, $"{stem}-{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}{ext}");
    }

    private static string Signature(string file, string extra)
    {
        var stat = new FileInfo(file);
        var text = $"{Path.GetFullPath(file)}|{stat.Length}|{stat.LastWriteTimeUtc.Ticks}|{extra}";
        return Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
    }

    /// <summary>
    /// A 78x44 thumbnail for one window, rendered once and cached on disk. The
    /// scan's own overlay guess is used so the picture matches the clip.
    /// </summary>
    public static string? Thumbnail(string source, double time, int width = 240)
    {
        try
        {
            var key = Signature(source, $"{Math.Round(time, 2)}|{width}");
            var target = Path.Combine(ThumbCache, $"{key}.jpg");
            if (File.Exists(target) && new FileInfo(target).Length > 0) return target;

            var args =
                $"-v error -nostdin -ss {Num(Math.Max(0, time), 3)} -i \"{source}\" -frames:v 1 " +
                $"-vf \"scale={width}:-2\" -q:v 4 -y \"{target}\"";

            var (ok, _) = Ffmpeg.RunCaptureAsync(Ffmpeg.Exe, args, CancellationToken.None)
                .GetAwaiter().GetResult();

            return ok && File.Exists(target) && new FileInfo(target).Length > 0 ? target : null;
        }
        catch
        {
            return null;
        }
    }
}
