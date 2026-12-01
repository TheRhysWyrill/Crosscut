using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace CrossCut.Core;

/// <summary>One recording's last cut list, keyed by its path in the store.</summary>
public sealed class CutlistRecord
{
    public List<Segment> Segments { get; set; } = new();
    public long UpdatedAt { get; set; }
    public double Duration { get; set; }
}

/// <summary>
/// The cut list the app remembers per recording, in the same file and shape the
/// Electron build writes, so both builds share one store.
/// </summary>
public static class Cutlists
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static string StoreFile => Path.Combine(AppPaths.Data, "cutlists.json");

    public static Dictionary<string, CutlistRecord> Load()
    {
        try
        {
            if (!File.Exists(StoreFile)) return new Dictionary<string, CutlistRecord>(StringComparer.Ordinal);
            return JsonSerializer.Deserialize<Dictionary<string, CutlistRecord>>(File.ReadAllText(StoreFile), Options)
                   ?? new Dictionary<string, CutlistRecord>(StringComparer.Ordinal);
        }
        catch
        {
            // A damaged store must not stop a recording from opening.
            return new Dictionary<string, CutlistRecord>(StringComparer.Ordinal);
        }
    }

    /// <summary>Remembers the cut list for a path; an empty list forgets it.</summary>
    public static void Save(string path, IEnumerable<Segment> segments, double duration)
    {
        if (string.IsNullOrWhiteSpace(path)) return;

        var store = Load();
        var list = segments.Select(s => s.Clone()).ToList();

        if (list.Count == 0)
        {
            store.Remove(path);
        }
        else
        {
            store[path] = new CutlistRecord
            {
                Segments = list,
                Duration = duration,
                UpdatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            };
        }

        AppPaths.Ensure(AppPaths.Data);
        var tmp = $"{StoreFile}.{Environment.ProcessId}.tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(store, Options));
        File.Move(tmp, StoreFile, overwrite: true);
    }
}
