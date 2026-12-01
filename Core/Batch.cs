using System.Globalization;
using System.IO;
using System.Text;

namespace CrossCut.Core;

/// <summary>
/// Everything an export needs, so a project can be saved and re-run later.
/// Mirrors `ExportConfig` in `src/types.ts`.
/// </summary>
public sealed class ExportConfig
{
    public string Mode { get; set; } = "lossless";
    public string Output { get; set; } = "single";
    public string PresetId { get; set; } = "h264-mp4";
    public string PresetLabel { get; set; } = "H.264 · MP4";
    public string PresetExt { get; set; } = "mp4";
    public ExportOptions Options { get; set; } = new();
    public string Container { get; set; } = "mp4";
    public string NameTemplate { get; set; } = "{name}";
    public string OutDir { get; set; } = "";
    public string AudioMode { get; set; } = "first";
    public bool Faststart { get; set; }
    public string Transition { get; set; } = "none";
    public string TransitionScope { get; set; } = "both";
    public double TransitionSeconds { get; set; } = 0.5;
    public bool KeepExtras { get; set; }
    public bool Overwrite { get; set; }
    public string SliceMode { get; set; } = "none";
    public int SliceParts { get; set; } = 2;
    public double SliceMinutes { get; set; } = 10;

    public ExportConfig Clone() => new()
    {
        Mode = Mode,
        Output = Output,
        PresetId = PresetId,
        PresetLabel = PresetLabel,
        PresetExt = PresetExt,
        Options = Options.Clone(),
        Container = Container,
        NameTemplate = NameTemplate,
        OutDir = OutDir,
        AudioMode = AudioMode,
        Faststart = Faststart,
        Transition = Transition,
        TransitionScope = TransitionScope,
        TransitionSeconds = TransitionSeconds,
        KeepExtras = KeepExtras,
        Overwrite = Overwrite,
        SliceMode = SliceMode,
        SliceParts = SliceParts,
        SliceMinutes = SliceMinutes,
    };
}

/// <summary>One audio run: which streams it keeps and how the file is named.</summary>
public sealed class AudioTarget
{
    public string Value { get; init; } = "first";
    public string Label { get; init; } = "";
    public string Suffix { get; init; } = "";
}

public static class Batch
{
    public static string TrackName(AudioTrack track, int position)
    {
        var fallback = $"audio {position + 1:D2}";
        return track.Title.Length > 0
            ? track.Title
            : track.Language.Length > 0 && track.Language != "und"
                ? $"{fallback} ({track.Language})"
                : fallback;
    }

    public static string DescribeTrack(AudioTrack track, int position)
    {
        var bits = new List<string> { $"track {position + 1}", track.Codec.Length > 0 ? track.Codec : "audio" };
        if (track.Channels > 0) bits.Add($"{track.Channels}ch");
        var name = track.Title.Length > 0
            ? track.Title
            : track.Language.Length > 0 && track.Language != "und" ? track.Language : "";
        return name.Length > 0 ? string.Join(" · ", bits) + " · " + name : string.Join(" · ", bits);
    }

    /// <summary>
    /// Which audio streams one export run keeps. `both` fans out one job per
    /// track, which is what commentary plus game audio recordings need.
    /// </summary>
    public static List<AudioTarget> AudioTargets(string mode, IReadOnlyList<AudioTrack> tracks)
    {
        if (tracks.Count == 0) return new List<AudioTarget> { new() { Value = "first" } };

        switch (mode)
        {
            case "clip":
                return new List<AudioTarget> { new() { Value = "clip", Label = "each recording's own track" } };

            case "both":
                return tracks.Select((track, position) => new AudioTarget
                {
                    Value = $"track:{track.Index}",
                    Label = DescribeTrack(track, position),
                    Suffix = $" - {TrackName(track, position)}",
                }).ToList();

            case "all":
                return new List<AudioTarget> { new() { Value = "all", Label = "all tracks" } };
        }

        if (mode.StartsWith("track:", StringComparison.Ordinal) &&
            int.TryParse(mode["track:".Length..], out var index))
        {
            var position = tracks.ToList().FindIndex(t => t.Index == index);
            if (position >= 0)
            {
                return new List<AudioTarget>
                {
                    // One track is still one file, so it keeps the project's name
                    // exactly; only `both`, which fans out a file per track, has to
                    // tell them apart.
                    new()
                    {
                        Value = mode,
                        Label = DescribeTrack(tracks[position], position),
                    },
                };
            }
        }

        return new List<AudioTarget> { new() { Value = "first" } };
    }

    /// <summary>
    /// The saved default folder for the track this audio run exports, or empty
    /// when none is set. `all` and `clip` cover several tracks, so they keep the
    /// project's own folder.
    /// </summary>
    public static string TrackOutDir(string audioValue, IReadOnlyList<AudioTrack> tracks)
    {
        if (tracks.Count == 0) return "";

        int? index = null;
        if (audioValue == "first") index = tracks[0].Index;
        else if (audioValue.StartsWith("track:", StringComparison.Ordinal) &&
                 int.TryParse(audioValue["track:".Length..], out var parsed)) index = parsed;
        if (index is null) return "";

        var key = index.Value.ToString(CultureInfo.InvariantCulture);
        var dirs = Settings.Current.TrackOutDirs;
        if (dirs is null || !dirs.TryGetValue(key, out var dir)) return "";
        return (dir ?? "").Trim();
    }

    /// <summary>A merged export is one file, so it takes exactly the project name.</summary>
    private static string WithoutIndex(string template)
    {
        var text = (template ?? "").Trim();
        text = System.Text.RegularExpressions.Regex.Replace(text, @"\s*[-–—_|·]\s*\{index\}", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        text = System.Text.RegularExpressions.Regex.Replace(text, @"\{index\}\s*[-–—_|·]\s*", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        text = System.Text.RegularExpressions.Regex.Replace(text, @"\{index\}", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        text = System.Text.RegularExpressions.Regex.Replace(text, @"\s{2,}", " ").Trim();
        return text.Length > 0 ? text : "{name}";
    }

    /// <summary>Separate files and slices need an index, so add one when the pattern lacks it.</summary>
    private static string WithIndex(string template)
    {
        var text = (template ?? "").Trim();
        if (text.Length == 0) text = "{name}";
        return text.Contains("{index}", StringComparison.OrdinalIgnoreCase) ? text : $"{text} - {{index}}";
    }

    /// <summary>Divides the kept fragments into slice chunks by count or by length.</summary>
    public static List<List<Segment>> ChunkSegments(IReadOnlyList<Segment> segments, int parts, double chunkSeconds)
    {
        var result = new List<List<Segment>>();
        if (segments.Count == 0) return result;

        var budget = parts > 1 ? segments.Sum(s => s.Length) / parts : chunkSeconds;
        if (budget <= 0)
        {
            result.Add(segments.ToList());
            return result;
        }

        var chunk = new List<Segment>();
        var filled = 0d;

        foreach (var segment in segments)
        {
            var cursor = segment.Start;

            // A fragment that crosses a part boundary is split, so a slice starts
            // exactly where the maths says it should, not at the next cut.
            while (segment.End - cursor > Project.Epsilon)
            {
                var room = budget - filled;
                var take = Math.Min(room, segment.End - cursor);

                var piece = segment.Clone();
                piece.Start = cursor;
                piece.End = cursor + take;
                piece.Id = Project.NewId();
                chunk.Add(piece);

                cursor += take;
                filled += take;

                if (budget - filled <= Project.Epsilon && result.Count < parts - 1 && parts > 1)
                {
                    result.Add(chunk);
                    chunk = new List<Segment>();
                    filled = 0;
                }
                else if (chunkSeconds > 0 && budget - filled <= Project.Epsilon)
                {
                    result.Add(chunk);
                    chunk = new List<Segment>();
                    filled = 0;
                }

                if (take <= Project.Epsilon) break;
            }
        }

        if (chunk.Count > 0) result.Add(chunk);
        return result;
    }

    /// <summary>One or more queue requests for the project timeline and its cut list.</summary>
    public static List<(string Label, ExportRequest Request)> BuildJobs(
        ProjectDoc project,
        ExportConfig config,
        IReadOnlyList<AudioTrack>? tracks = null)
    {
        var jobs = new List<(string, ExportRequest)>();
        var clips = project.Clips.Where(c => c.Path.Length > 0).ToList();
        if (clips.Count == 0) return jobs;

        var enabled = project.Segments.Where(s => s.Enabled && s.Length > Project.Epsilon).ToList();
        if (enabled.Count == 0) enabled = new List<Segment> { new() { Start = 0, End = project.Duration, Enabled = true } };

        var audioTracks = tracks ?? project.AudioTracks;
        var targets = AudioTargets(config.AudioMode, audioTracks);
        var modeLabel = config.Mode == "encode"
            ? (config.PresetLabel.Length > 0 ? config.PresetLabel : config.PresetId)
            : config.Mode;
        var name = project.Name.Trim().Length > 0 ? project.Name.Trim() : Path.GetFileNameWithoutExtension(clips[0].Path);

        var template = config.SliceMode == "none" && config.Output != "separate"
            ? WithoutIndex(config.NameTemplate)
            : WithIndex(config.NameTemplate);

        var ext = config.Mode == "encode" ? config.PresetExt : config.Container;

        foreach (var target in targets)
        {
            var audioNote = target.Label.Length > 0 ? $" · {target.Label}" : "";
            var trackOut = TrackOutDir(target.Value, audioTracks);

            ExportRequest Base(IEnumerable<Segment> segments, string pattern, string output) => new()
            {
                Name = name,
                Clips = clips.Select(c => new ClipRef { Path = c.Path, Offset = c.Offset, Duration = c.Duration }).ToList(),
                Duration = project.Duration,
                Segments = segments.Select(s => s.Clone()).ToList(),
                AudioTracks = audioTracks.ToList(),
                Mode = config.Mode,
                Preset = config.PresetId,
                Container = ext,
                OutDir = trackOut.Length > 0 ? trackOut : config.OutDir,
                NameTemplate = pattern,
                AudioTrack = target.Value,
                ClipTracks = new Dictionary<string, int>(project.Tracks),
                Faststart = config.Faststart,
                KeepExtras = config.KeepExtras,
                Overwrite = config.Overwrite,
                Transition = config.Transition,
                TransitionScope = config.TransitionScope,
                TransitionSeconds = config.TransitionSeconds,
                Output = output,
                Options = config.Options.Clone(),
            };

            if (config.SliceMode == "none")
            {
                jobs.Add((
                    $"{name} · {enabled.Count} cut{(enabled.Count == 1 ? "" : "s")} · {modeLabel}{audioNote}",
                    Base(enabled, $"{template}{target.Suffix}", config.Output)));
                continue;
            }

            var chunks = ChunkSegments(enabled,
                config.SliceMode == "parts" ? config.SliceParts : 0,
                config.SliceMode == "duration" ? config.SliceMinutes * 60 : 0);

            if (chunks.Count == 0) continue;

            var width = chunks.Count.ToString("D2");
            for (var index = 0; index < chunks.Count; index++)
            {
                var part = (index + 1).ToString("D2");
                jobs.Add((
                    $"{name} · Part {part}/{width}{audioNote}",
                    Base(chunks[index], $"{template.Replace("{index}", part, StringComparison.OrdinalIgnoreCase)}{target.Suffix}", "single")));
            }
        }

        return jobs;
    }

    /// <summary>Expands the name tokens the Electron app supports.</summary>
    public static string ApplyTemplate(string template, string name, string label, string index, double start)
    {
        var raw = string.IsNullOrWhiteSpace(template) ? "{name} - {label}" : template;
        var builder = new StringBuilder();

        for (var i = 0; i < raw.Length; i++)
        {
            if (raw[i] == '{')
            {
                var close = raw.IndexOf('}', i + 1);
                if (close > 0)
                {
                    var token = raw[(i + 1)..close];
                    switch (token.ToLowerInvariant())
                    {
                        case "name": builder.Append(name); i = close; continue;
                        case "label": builder.Append(label); i = close; continue;
                        case "index": builder.Append(index); i = close; continue;
                        case "start": builder.Append(start.ToString("0.00", CultureInfo.InvariantCulture)); i = close; continue;
                    }
                }
            }

            builder.Append(raw[i]);
        }

        return SafeName(builder.ToString(), name.Length > 0 ? name : "clip");
    }

    public static string SafeName(string text, string fallback)
    {
        var cleaned = new StringBuilder();
        foreach (var ch in text)
            cleaned.Append(Path.GetInvalidFileNameChars().Contains(ch) ? '-' : ch);

        var trimmed = cleaned.ToString().Trim().TrimEnd('.');
        return trimmed.Length > 0 ? trimmed : fallback;
    }
}
