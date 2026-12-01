using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace CrossCut.Core;

/// <summary>A fragment of the timeline: either kept or cut.</summary>
public sealed class Segment
{
    public string Id { get; set; } = Project.NewId();
    public double Start { get; set; }
    public double End { get; set; }
    public string Label { get; set; } = "";

    /// <summary>True means this piece reaches the export.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Per-fragment audio override: "" follows the export, else `track:&lt;index&gt;`.</summary>
    public string Audio { get; set; } = "";

    [JsonIgnore] public double Length => Math.Max(0, End - Start);

    public Segment Clone() => new()
    {
        Id = Id,
        Start = Start,
        End = End,
        Label = Label,
        Enabled = Enabled,
        Audio = Audio,
    };
}

/// <summary>One recording inside a project, in playback order.</summary>
public sealed class ClipRef
{
    public string Path { get; set; } = "";
    public double Offset { get; set; }
    public double Duration { get; set; }
}

/// <summary>
/// A saved project. The export block is kept as raw JSON so a file written by
/// the Electron app round-trips without losing fields this build does not know.
/// </summary>
public sealed class ProjectDoc
{
    public string Id { get; set; } = Project.NewId();
    public string Name { get; set; } = "";
    public string Source { get; set; } = "";
    public double Duration { get; set; }
    public List<ClipRef> Clips { get; set; } = new();
    public List<Segment> Segments { get; set; } = new();
    public List<AudioTrack> AudioTracks { get; set; } = new();
    public Dictionary<string, int> Tracks { get; set; } = new();
    public JsonObject Export { get; set; } = new();
    public long CreatedAt { get; set; }
    public long UpdatedAt { get; set; }

    /// <summary>Only the fragments that reach the export, in order.</summary>
    [JsonIgnore]
    public IEnumerable<Segment> Kept => Segments.Where(s => s.Enabled && s.Length > Project.Epsilon);

    public double KeptDuration => Kept.Sum(s => s.Length);
}

public static class Project
{
    public const double Epsilon = 1e-4;

    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static string NewId() => Guid.NewGuid().ToString("n")[..16];

    /// <summary>
    /// Clamps fragments into the timeline, fills any gap with a kept piece and
    /// merges neighbours that agree, so the project is always a clean partition.
    /// </summary>
    public static List<Segment> Normalize(IEnumerable<Segment> segments, double duration)
    {
        if (!(duration > 0)) return new List<Segment>();

        var pieces = segments
            .Select(s => s.Clone())
            .Select(s => new Segment
            {
                Id = s.Id,
                Start = Math.Max(0, Math.Min(duration, s.Start)),
                End = Math.Max(0, Math.Min(duration, s.End)),
                Label = s.Label,
                Enabled = s.Enabled,
                Audio = s.Audio,
            })
            .Where(s => s.End - s.Start > Epsilon)
            .OrderBy(s => s.Start)
            .ToList();

        var filled = new List<Segment>();
        var cursor = 0d;

        foreach (var piece in pieces)
        {
            if (piece.Start > cursor + Epsilon)
            {
                filled.Add(new Segment { Start = cursor, End = piece.Start, Enabled = true });
            }

            if (piece.Start < cursor) piece.Start = cursor;
            if (piece.End > cursor)
            {
                filled.Add(piece);
                cursor = piece.End;
            }
        }

        if (cursor < duration - Epsilon)
        {
            filled.Add(new Segment { Start = cursor, End = duration, Enabled = true });
        }

        // Neighbours are deliberately not merged: splitting a fragment has to
        // survive, otherwise the two halves are one piece again and the cut
        // tools have nothing to act on.
        return filled;
    }

    /// <summary>
    /// Keeps a cut list meaningful when a recording is removed or moved: every
    /// fragment is carried across by matching recording, then re-tiled over the
    /// new duration, so the project stays gap-free. The same job
    /// `remapSegments` does in `src/timeline.ts`.
    /// </summary>
    public static List<Segment> Remap(List<Segment> segments, IReadOnlyList<ClipRef> before, IReadOnlyList<ClipRef> after)
    {
        var total = after.Sum(clip => Math.Max(0, clip.Duration));
        if (!(total > 0)) return new List<Segment>();
        if (segments.Count == 0) return Normalize(Array.Empty<Segment>(), total);

        var oldSpans = Spans(before);
        var starts = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var span in Spans(after)) starts[span.Clip.Path] = span.Start;

        var pieces = new List<Segment>();
        foreach (var segment in segments)
        {
            foreach (var span in oldSpans)
            {
                var from = Math.Max(segment.Start, span.Start);
                var to = Math.Min(segment.End, span.End);
                if (to - from <= Epsilon) continue;
                if (!starts.TryGetValue(span.Clip.Path, out var target)) continue;

                var shift = target - span.Start;
                var start = from + shift;
                var end = to + shift;
                var last = pieces.Count > 0 ? pieces[^1] : null;

                if (last is not null && Math.Abs(last.End - start) < Epsilon && last.Enabled == segment.Enabled)
                {
                    last.End = end;
                }
                else
                {
                    pieces.Add(new Segment
                    {
                        Id = $"{segment.Id}-{pieces.Count}",
                        Start = start,
                        End = end,
                        Label = segment.Label,
                        Enabled = segment.Enabled,
                        Audio = segment.Audio,
                    });
                }
            }
        }

        return pieces.Count == 0 ? Normalize(Array.Empty<Segment>(), total) : Normalize(pieces, total);
    }

    private static List<(ClipRef Clip, double Start, double End)> Spans(IReadOnlyList<ClipRef> clips)
    {
        var cursor = 0d;
        var spans = new List<(ClipRef, double, double)>(clips.Count);
        foreach (var clip in clips)
        {
            var start = cursor;
            cursor += Math.Max(0, clip.Duration);
            spans.Add((clip, start, cursor));
        }

        return spans;
    }

    /// <summary>Splits the fragment containing <paramref name="time"/> in two.</summary>
    public static List<Segment> SplitAt(List<Segment> segments, double time, double duration) =>
        AddMarker(segments, time, duration, 0.05).Segments;

    /// <summary>Every internal fragment boundary is a marker.</summary>
    public static List<double> MarkerTimes(List<Segment> segments)
    {
        var times = new List<double>();
        for (var index = 0; index < segments.Count - 1; index++) times.Add(segments[index].End);
        return times;
    }

    /// <summary>
    /// Add a marker at <paramref name="time"/>: the fragment under the playhead
    /// becomes two, the left half keeping the original id so the selection
    /// survives. Returns -1 when the playhead is too close to an edge to leave
    /// a fragment on both sides.
    /// </summary>
    public static (List<Segment> Segments, int MarkerIndex) AddMarker(
        List<Segment> segments, double time, double duration, double minimum = 0.02)
    {
        var index = segments.FindIndex(s => time > s.Start + minimum && time < s.End - minimum);
        if (index < 0) return (segments, -1);

        var piece = segments[index];
        var left = piece.Clone();
        left.End = time;

        var right = piece.Clone();
        right.Start = time;
        right.Id = NewId();

        var next = new List<Segment>(segments);
        next.RemoveAt(index);
        next.InsertRange(index, new[] { left, right });

        return (Normalize(next, duration), index);
    }

    /// <summary>Delete a marker: the two neighbouring fragments become one.</summary>
    public static List<Segment> RemoveMarker(List<Segment> segments, int index)
    {
        if (index < 0 || index >= segments.Count - 1) return segments;

        var merged = segments[index].Clone();
        var right = segments[index + 1];
        merged.End = right.End;
        merged.Enabled = merged.Enabled || right.Enabled;
        if (merged.Label.Length == 0) merged.Label = right.Label;
        if (merged.Audio.Length == 0) merged.Audio = right.Audio;

        var next = segments.Select(s => s.Clone()).ToList();
        next.RemoveRange(index, 2);
        next.Insert(index, merged);
        return next;
    }

    /// <summary>Move a marker, keeping a real fragment on both sides of it.</summary>
    public static List<Segment> MoveMarker(List<Segment> segments, int index, double time, double minimum)
    {
        if (index < 0 || index >= segments.Count - 1) return segments;

        var copy = segments.Select(s => s.Clone()).ToList();
        var left = copy[index];
        var right = copy[index + 1];
        var value = Math.Clamp(time, left.Start + minimum, Math.Max(left.Start + minimum, right.End - minimum));
        left.End = value;
        right.Start = value;
        return copy;
    }

    public static List<Segment> SetEnabled(List<Segment> segments, Segment? segment, bool enabled, double duration)
    {
        if (segment is null) return segments;

        var copy = segments.Select(s => s.Clone()).ToList();
        foreach (var piece in copy.Where(s => s.Id == segment.Id)) piece.Enabled = enabled;
        return Normalize(copy, duration);
    }

    /// <summary>Cut out the fragment that comes before the selected one.</summary>
    public static List<Segment> CutBefore(List<Segment> segments, Segment? segment, double duration)
    {
        if (segment is null) return segments;
        var index = segments.FindIndex(s => s.Id == segment.Id);
        if (index <= 0) return segments;

        var copy = segments.Select(s => s.Clone()).ToList();
        copy[index - 1].Enabled = false;
        return Normalize(copy, duration);
    }

    public static List<Segment> Invert(List<Segment> segments, double duration)
    {
        var copy = segments.Select(s => s.Clone()).ToList();
        foreach (var piece in copy) piece.Enabled = !piece.Enabled;
        return Normalize(copy, duration);
    }

    public static List<Segment> ClearCuts(List<Segment> segments, double duration) =>
        Normalize(new[] { new Segment { Start = 0, End = duration, Enabled = true } }, duration);

    public static List<Segment> Append(List<Segment> segments, double duration)
    {
        if (!(duration > 0)) return new List<Segment>();
        if (segments.Count == 0) return Normalize(Array.Empty<Segment>(), duration);

        var last = segments[^1];
        if (last.End >= duration - Epsilon) return segments;

        if (last.Enabled)
        {
            var copy = segments.Select(s => s.Clone()).ToList();
            copy[^1].End = duration;
            return copy;
        }

        var next = segments.Select(s => s.Clone()).ToList();
        next.Add(new Segment { Start = last.End, End = duration, Enabled = true });
        return Normalize(next, duration);
    }

    public static IEnumerable<(Segment Segment, double Offset)> KeptRanges(IEnumerable<Segment> segments, double duration)
    {
        foreach (var piece in Normalize(segments, duration))
        {
            if (piece.Enabled && piece.Length > Epsilon) yield return (piece, 0);
        }
    }

    // ---- files -------------------------------------------------------------

    /// <summary>
    /// Where projects are written: the folder chosen in Settings, or the one
    /// under the app data directory. Shared with the Electron build, which uses
    /// the same setting and the same name-based file layout.
    /// </summary>
    public static string Directory
    {
        get
        {
            var custom = Settings.Current.ProjectsDir.Trim();
            return AppPaths.Ensure(custom.Length > 0 ? custom : AppPaths.Projects);
        }
    }

    /// <summary>A user supplied name turned into something safe for a filename.</summary>
    public static string SafeName(string? name, string fallback = "clip")
    {
        var cleaned = Regex.Replace(name ?? "", "[<>:\"/\\\\|?*\\u0000-\\u001f]", "");
        cleaned = Regex.Replace(cleaned, "\\s+", " ").Trim().TrimEnd('.', ' ');
        if (cleaned.Length == 0) cleaned = fallback;
        return cleaned.Length > 120 ? cleaned[..120] : cleaned;
    }

    private static IEnumerable<string> Files()
    {
        try
        {
            return System.IO.Directory.EnumerateFiles(Directory, "*.json");
        }
        catch
        {
            return Array.Empty<string>();
        }
    }

    private static ProjectDoc? Read(string file)
    {
        try
        {
            var doc = JsonSerializer.Deserialize<ProjectDoc>(File.ReadAllText(file), Options);
            if (doc is not null) Clean(doc);
            return doc;
        }
        catch
        {
            return null;
        }
    }

    private static bool Same(string a, string b) =>
        string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase);

    private static string? FindFile(string id)
    {
        foreach (var file in Files())
        {
            var doc = Read(file);
            if (doc is not null && doc.Id == id) return file;
        }

        return null;
    }

    /// <summary>Never overwrite a different project that happens to share the name.</summary>
    private static string AvailableFile(string target, string? previous)
    {
        if (previous is not null && Same(target, previous)) return target;
        if (!File.Exists(target)) return target;

        var dir = Path.GetDirectoryName(target) ?? Directory;
        var stem = Path.GetFileNameWithoutExtension(target);
        for (var i = 2; i < 5000; i++)
        {
            var next = Path.Combine(dir, $"{stem} ({i}).json");
            if ((previous is not null && Same(next, previous)) || !File.Exists(next)) return next;
        }

        return Path.Combine(dir, $"{stem}-{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}.json");
    }

    /// <summary>Clamps a record into what the app can save, keeping unknown fields out of the way.</summary>
    private static void Clean(ProjectDoc doc)
    {
        doc.Name = SafeName(doc.Name, "Untitled project");
        if (doc.Clips is null) doc.Clips = new List<ClipRef>();
        if (doc.Segments is null) doc.Segments = new List<Segment>();
        if (doc.AudioTracks is null) doc.AudioTracks = new List<AudioTrack>();
        if (doc.Tracks is null) doc.Tracks = new Dictionary<string, int>();

        doc.Clips = doc.Clips.Where(c => !string.IsNullOrWhiteSpace(c.Path)).ToList();
        doc.Segments = doc.Segments
            .Select(s =>
            {
                s.Start = Math.Max(0, s.Start);
                s.End = Math.Max(0, s.End);
                if (s.Label.Length > 120) s.Label = s.Label[..120];
                return s;
            })
            .Where(s => s.End > s.Start)
            .ToList();
    }

    /// <summary>Writes the project under its name, replacing the record with the same id.</summary>
    public static ProjectDoc Save(ProjectDoc doc)
    {
        Clean(doc);
        doc.UpdatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (doc.CreatedAt == 0) doc.CreatedAt = doc.UpdatedAt;

        var existing = FindFile(doc.Id);
        var target = AvailableFile(Path.Combine(Directory, $"{doc.Name}.json"), existing);

        // A half-written file would read back as a damaged project, so the
        // record is written beside the target and moved into place.
        var tmp = $"{target}.{Environment.ProcessId}.tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(doc, Options));
        File.Move(tmp, target, overwrite: true);

        if (existing is not null && !Same(existing, target))
        {
            try
            {
                File.Delete(existing);
            }
            catch
            {
                // The new file is written; a leftover old one is harmless.
            }
        }

        return doc;
    }

    public static ProjectDoc? Load(string id)
    {
        if (id.Length == 0) return null;
        var file = FindFile(id);
        return file is null ? null : Read(file);
    }

    public static List<ProjectDoc> List()
    {
        var docs = new List<ProjectDoc>();

        foreach (var file in Files())
        {
            var doc = Read(file);
            if (doc is null) continue;

            // Records saved by the first native build were named after their id:
            // move them to the name the user gave them, if that name is free.
            if (string.IsNullOrWhiteSpace(doc.Name)) doc.Name = Path.GetFileNameWithoutExtension(file);
            var target = Path.Combine(Path.GetDirectoryName(file) ?? Directory, $"{SafeName(doc.Name, "Untitled project")}.json");
            if (!Same(file, target) && !File.Exists(target))
            {
                try
                {
                    File.Move(file, target);
                }
                catch
                {
                    // Keeping the old filename is fine; the id still finds it.
                }
            }

            docs.Add(doc);
        }

        return docs.OrderByDescending(d => d.UpdatedAt).ToList();
    }

    public static void Delete(string id)
    {
        var file = FindFile(id);
        if (file is not null) File.Delete(file);
    }

    // ---- export settings ---------------------------------------------------

    /// <summary>Reads the export block a saved project carries, defaulting anything it lacks.</summary>
    public static ExportConfig ConfigFrom(JsonObject? json)
    {
        if (json is null || json.Count == 0) return new ExportConfig();

        try
        {
            // The Electron build writes a JSON null where a preset has no quality
            // control, which a number cannot read back; drop it and take the
            // preset's own default instead.
            if (json["options"] is JsonObject options)
            {
                var quality = options["quality"];
                if (quality is not JsonValue value || !value.TryGetValue<double>(out _)) options.Remove("quality");
            }

            return json.Deserialize<ExportConfig>(Options) ?? new ExportConfig();
        }
        catch
        {
            // A damaged export block must not stop the project from opening.
            return new ExportConfig();
        }
    }

    public static JsonObject ConfigTo(ExportConfig config)
    {
        // No quality control means no number to write; JSON cannot carry NaN.
        var noQuality = double.IsNaN(config.Options.Quality);
        if (noQuality)
        {
            config = config.Clone();
            config.Options.Quality = 0;
        }

        var json = JsonSerializer.SerializeToNode(config, Options) as JsonObject ?? new JsonObject();
        if (noQuality && json["options"] is JsonObject options) options.Remove("quality");
        return json;
    }
}
