using System.IO;
using System.Linq;

namespace CrossCut.Core;

/// <summary>
/// The cache housekeeping `pruneCaches` and `sweepTemp` do in
/// `server/media.mjs`: the timeline cache never grows without end, and the span
/// folders a cancelled transition export leaves behind do not sit in the data
/// folder for ever. Both work inside the folders this build already uses.
/// </summary>
public static class Maintenance
{
    /// <summary>How many cached tiles and waveform reads to keep, as the Electron app does.</summary>
    private const int KeepFrames = 6000;
    private const int KeepWaves = 4000;

    /// <summary>A temp folder untouched for this long is left over, never in use.</summary>
    private static readonly TimeSpan StaleTemp = TimeSpan.FromHours(3);

    public static void Run()
    {
        try
        {
            Prune(TimelineCache.Dir, "f-", KeepFrames);
            Prune(TimelineCache.Dir, "w-", KeepWaves);
        }
        catch
        {
            // A locked file is pruned on the next launch.
        }

        try
        {
            SweepTemp();
        }
        catch
        {
            // Same for a temp folder another copy is still writing.
        }
    }

    /// <summary>Deletes the oldest files with one prefix once a folder outgrows its budget.</summary>
    private static void Prune(string dir, string prefix, int keep)
    {
        if (!Directory.Exists(dir)) return;

        var files = Directory.GetFiles(dir, prefix + "*")
            .Select(file => new FileInfo(file))
            .OrderBy(file => file.LastWriteTimeUtc)
            .ToList();

        for (var i = 0; i < files.Count - keep; i++)
        {
            try
            {
                files[i].Delete();
            }
            catch
            {
                // Skip a file another read is holding.
            }
        }
    }

    /// <summary>
    /// Clears the per-export span folders an interrupted run left in the cache.
    /// An export removes its own folder when it finishes or fails.
    /// </summary>
    private static void SweepTemp()
    {
        var cache = AppPaths.Cache;
        if (!Directory.Exists(cache)) return;

        var cutoff = DateTime.UtcNow - StaleTemp;
        foreach (var dir in Directory.GetDirectories(cache))
        {
            var name = Path.GetFileName(dir);
            if (!name.StartsWith("cut-", StringComparison.OrdinalIgnoreCase) &&
                !name.StartsWith("fx-", StringComparison.OrdinalIgnoreCase))
                continue;

            var newest = Directory.GetLastWriteTimeUtc(dir);
            foreach (var file in Directory.GetFiles(dir, "*", SearchOption.AllDirectories))
            {
                var written = File.GetLastWriteTimeUtc(file);
                if (written > newest) newest = written;
            }

            if (newest >= cutoff) continue;

            try
            {
                Directory.Delete(dir, recursive: true);
            }
            catch
            {
                // Retried on the next launch.
            }
        }
    }
}
