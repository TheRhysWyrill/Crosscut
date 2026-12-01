using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace CrossCut.Core;

/// <summary>
/// One recording's chosen audio track, pulled out of the file so the preview can
/// hear it. MediaElement always plays the first track, so any other one is written
/// to the cache as AAC and played alongside the muted picture — the same job
/// `/api/media/audiotrack` does for the Electron build.
/// </summary>
public static class PreviewAudio
{
    /// <summary>
    /// Longest stretch written at a time. A minute is short enough to pull out
    /// in about a tenth of a second, so a jump into a stretch that is not cached
    /// yet lands quickly and the next window is ready before the handover.
    /// </summary>
    public const double Window = 60;

    public static string Dir => AppPaths.Ensure(Path.Combine(AppPaths.Cache, "audiotracks"));

    /// <summary>The cache file for this recording, track and window.</summary>
    public static string Target(string file, int streamIndex, double from, double span)
    {
        var size = 0L;
        var ticks = 0L;
        try
        {
            var info = new FileInfo(file);
            size = info.Length;
            ticks = info.LastWriteTimeUtc.Ticks;
        }
        catch
        {
            // A missing file still gets a stable name; the read will fail anyway.
        }

        var seed = $"{file}|{size}|{ticks}|a|{streamIndex}|{Math.Round(from)}|{Math.Round(span)}";
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(seed));
        return Path.Combine(Dir, $"{Convert.ToHexString(hash)[..16].ToLowerInvariant()}.m4a");
    }

    /// <summary>
    /// Returns a playable file for the window, writing it first when it is not
    /// cached yet. Null means the track could not be read.
    /// </summary>
    public static async Task<string?> EnsureAsync(
        string file,
        int position,
        int streamIndex,
        double from,
        double span,
        bool copy,
        CancellationToken ct)
    {
        if (!Ffmpeg.Ready || position < 0) return null;

        var target = Target(file, streamIndex, from, span);
        if (File.Exists(target) && new FileInfo(target).Length > 512) return target;

        var part = $"{target}.part";
        try
        {
            if (File.Exists(part)) File.Delete(part);
        }
        catch
        {
            // A stale part file is harmless; FFmpeg overwrites it below.
        }

        var length = Math.Max(0.001, span);
        var args =
            $"-hide_banner -v error -nostdin -ss {from.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)} " +
            $"-i \"{file}\" -map 0:a:{position} -vn " +
            (copy ? "-c:a copy " : "-c:a aac -b:a 160k ") +
            $"-t {length.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)} " +
            $"-movflags +faststart -f ipod -y \"{part}\"";

        var code = await Ffmpeg.RunAsync(args, null, ct);

        var written = File.Exists(part) ? new FileInfo(part).Length : 0;
        if (code != 0 || written <= 512)
        {
            try
            {
                if (File.Exists(part)) File.Delete(part);
            }
            catch
            {
                // Nothing to clean up.
            }

            return null;
        }

        try
        {
            File.Move(part, target, overwrite: true);
        }
        catch
        {
            return File.Exists(target) ? target : null;
        }

        return target;
    }
}
