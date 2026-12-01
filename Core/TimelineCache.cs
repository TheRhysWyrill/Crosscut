using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Media.Imaging;

namespace CrossCut.Core;

/// <summary>A filmstrip frame and where on the project timeline it belongs.</summary>
public sealed record FilmFrame(double Time, BitmapSource Image);

/// <summary>Peaks stitched over a stretch of the project timeline.</summary>
public sealed record WaveWindow(double Start, double End, float[] Peaks);

/// <summary>
/// The timeline's pictures and sound. Only the visible window is read, and every
/// read is cached on disk by file signature, so panning back over a stretch is
/// instant — the same job `/api/media/filmstrip` and `/api/media/waveform` do.
/// </summary>
public static class TimelineCache
{
    public const int SampleRate = 4000;

    /// <summary>
    /// Beyond an hour a coarser sample rate is used, so the whole of a long
    /// project can still be drawn without holding hundreds of megabytes.
    /// </summary>
    private const double CoarseAfter = 3600;
    private const int CoarseRate = 1000;

    public static string Dir => AppPaths.Ensure(Path.Combine(AppPaths.Cache, "timeline"));

    // A frame already being written is shared by whoever asks for it next, so a
    // burst of overlapping reads cannot start the same extraction twice.
    private static readonly Dictionary<string, Task<BitmapSource?>> InFlight = new(StringComparer.Ordinal);

    /// <summary>
    /// The interval stills are taken at: a whole number of seconds, so panning a
    /// little reuses the frames already on disk instead of taking new ones.
    /// </summary>
    public static double Grid(double seconds)
    {
        double[] steps = { 0.5, 1, 2, 3, 5, 10, 15, 30, 60, 120, 300 };
        var best = steps[0];
        foreach (var step in steps)
        {
            if (Math.Abs(step - seconds) < Math.Abs(best - seconds)) best = step;
        }

        return best;
    }

    private static string Hash(string file, string extra)
    {
        long size = 0;
        long ticks = 0;
        try
        {
            var info = new FileInfo(file);
            size = info.Length;
            ticks = info.LastWriteTimeUtc.Ticks;
        }
        catch
        {
            // A missing file still gets a stable name.
        }

        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes($"{Path.GetFullPath(file)}|{size}|{ticks}|{extra}"));
        return Convert.ToHexString(bytes)[..20].ToLowerInvariant();
    }

    /// <summary>One frame of the recording, scaled to a strip tile (160×90).</summary>
    public static Task<BitmapSource?> FrameAsync(string file, double time, CancellationToken ct)
    {
        if (!Ffmpeg.Ready) return Task.FromResult<BitmapSource?>(null);

        var target = Path.Combine(Dir, $"f-{Hash(file, $"f|{time:0.00}")}.jpg");
        if (File.Exists(target) && new FileInfo(target).Length >= 256) return Task.FromResult(Load(target));

        Task<BitmapSource?> task;
        lock (InFlight)
        {
            if (!InFlight.TryGetValue(target, out var running))
            {
                running = ExtractAsync(file, time, target, ct);
                InFlight[target] = running;
            }

            task = running;
        }

        return SharedAsync(task, target);
    }

    private static async Task<BitmapSource?> SharedAsync(Task<BitmapSource?> task, string target)
    {
        try
        {
            return await task;
        }
        finally
        {
            lock (InFlight)
            {
                if (InFlight.TryGetValue(target, out var done) && ReferenceEquals(done, task)) InFlight.Remove(target);
            }
        }
    }

    private static async Task<BitmapSource?> ExtractAsync(string file, double time, string target, CancellationToken ct)
    {
            var part = $"{target}.part";
            var begin = Math.Max(0, time).ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);
            var args =
                $"-hide_banner -v error -nostdin -ss {begin} -i \"{file}\" -frames:v 1 -an " +
                $"-vf \"scale=160:90:force_original_aspect_ratio=increase,crop=160:90\" " +
                $"-q:v 6 -f image2 -y \"{part}\"";
            // A filmstrip tile is never worth stalling the picture for.
            var code = await Ffmpeg.RunAsync(args, null, ct, priority: ProcessPriorityClass.BelowNormal);
            if (code != 0 || !File.Exists(part) || new FileInfo(part).Length < 256)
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
                // Another read may have landed the same frame; the file is fine.
            }

        return Load(target);
    }

    private static BitmapSource? Load(string target)
    {
        try
        {
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.UriSource = new Uri(target);
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Where the peaks for one read live, so a job and the timeline agree.</summary>
    private static string WaveTarget(string file, double start, double span, int buckets, int rate, int track) =>
        Path.Combine(Dir, $"w-{Hash(file, $"w|{start:0.0}|{span:0.0}|{buckets}|{rate}|a{track}")}.f32");

    /// <summary>
    /// The whole-file overview a `waveform` queue job builds, if it is on disk.
    /// This is what the timeline draws over a long view instead of decoding the
    /// visible window again.
    /// </summary>
    public static float[]? Overview(string file, double duration, int buckets, int track)
    {
        if (!Ffmpeg.Ready || !(duration > 0) || buckets < 2) return null;

        var span = Math.Max(0.05, duration);
        var rate = span > CoarseAfter ? CoarseRate : SampleRate;
        var target = WaveTarget(file, 0, span, buckets, rate, Math.Max(0, track));

        try
        {
            if (!File.Exists(target)) return null;
            var bytes = File.ReadAllBytes(target);
            return bytes.Length < buckets * 4 ? null : ReadFloats(bytes, buckets);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Per-bucket peaks for a stretch of one recording, decoded to 4 kHz mono.
    /// An empty array means the file has no audio.
    /// </summary>
    public static async Task<float[]> PeaksAsync(
        string file,
        int trackPosition,
        double start,
        double span,
        int buckets,
        CancellationToken ct)
    {
        if (!Ffmpeg.Ready || buckets < 2) return Array.Empty<float>();

        span = Math.Max(0.05, span);
        var rate = span > CoarseAfter ? CoarseRate : SampleRate;
        var target = WaveTarget(file, start, span, buckets, rate, trackPosition);

        if (File.Exists(target) && new FileInfo(target).Length >= buckets * 4)
        {
            try
            {
                return ReadFloats(await File.ReadAllBytesAsync(target, ct), buckets);
            }
            catch
            {
                // Fall through and decode again.
            }
        }

        var args =
            $"-hide_banner -v error -nostdin -ss {start.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)} " +
            $"-i \"{file}\" -t {span.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)} " +
            $"-map 0:a:{Math.Max(0, trackPosition)} -vn -ac 1 -ar {rate} -f s16le -";

        byte[] pcm;
        try
        {
            pcm = await Ffmpeg.ReadBytesAsync(args, ct);
        }
        catch
        {
            return Array.Empty<float>();
        }

        if (pcm.Length < 64) return Array.Empty<float>();

        var samples = pcm.Length / 2;
        var peaks = new float[buckets];
        for (var i = 0; i < buckets; i++)
        {
            var from = (int)((long)i * samples / buckets);
            var to = (int)Math.Max(from + 1, (long)(i + 1) * samples / buckets);
            var peak = 0;
            for (var j = from; j < to && j < samples; j++)
            {
                // Widen first: Math.Abs(short) throws on -32768, a real sample value
                // (full-scale negative) that some tracks do contain.
                var value = Math.Abs((int)BitConverter.ToInt16(pcm, j * 2));
                if (value > peak) peak = value;
            }

            peaks[i] = Math.Min(1f, peak / 32768f);
        }

        try
        {
            var bytes = new byte[buckets * 4];
            Buffer.BlockCopy(peaks, 0, bytes, 0, bytes.Length);
            await File.WriteAllBytesAsync(target, bytes, ct);
        }
        catch
        {
            // The cache is best effort; the peaks are still returned.
        }

        return peaks;
    }

    // ---- the band, a slice at a time -------------------------------------

    // The timeline's band is cached in fixed slices anchored to the recording,
    // not to the view, so a seek or a pan reuses whatever is already decoded
    // instead of reading the whole visible window again. SolveigMM fills its
    // band the same way, from the playhead outward, and never makes the picture
    // wait on a long read.
    public const double SliceSeconds = 20;
    public const int SliceRate = 1000;
    public const int SliceBuckets = (int)(SliceSeconds * SliceRate);

    private static string SliceTarget(string file, int track, long slice) =>
        Path.Combine(Dir, $"c-{Hash(file, $"c|{slice}|a{Math.Max(0, track)}")}.f32");

    /// <summary>
    /// Peaks of one slice of a recording, or null when it holds no sound. A
    /// slice is short enough that the read never competes with the picture for
    /// long, and it is cached against the file so seeking back is instant.
    /// </summary>
    public static async Task<float[]?> SliceAsync(string file, int track, long slice, CancellationToken ct)
    {
        if (!Ffmpeg.Ready || slice < 0) return null;

        var target = SliceTarget(file, track, slice);
        if (File.Exists(target) && new FileInfo(target).Length >= SliceBuckets * 4)
        {
            try
            {
                return ReadFloats(await File.ReadAllBytesAsync(target, ct), SliceBuckets);
            }
            catch
            {
                // Fall through and decode it again.
            }
        }

        var from = (slice * SliceSeconds).ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);
        var length = SliceSeconds.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);
        var args =
            $"-hide_banner -v error -nostdin -ss {from} -i \"{file}\" -t {length} " +
            $"-map 0:a:{Math.Max(0, track)} -vn -ac 1 -ar {SliceRate} -f s16le -";

        byte[] pcm;
        try
        {
            // A piece of the band is never worth stalling the picture for.
            pcm = await Ffmpeg.ReadBytesAsync(args, ct, ProcessPriorityClass.BelowNormal);
        }
        catch
        {
            return null;
        }

        if (pcm.Length < 64) return null;

        // Buckets sit on a fixed grid inside the slice, so two reads of the same
        // stretch always land on the same peaks even when the file's duration
        // does not divide evenly.
        var samples = pcm.Length / 2;
        var grid = (int)(SliceSeconds * SliceRate);
        var peaks = new float[SliceBuckets];
        for (var i = 0; i < SliceBuckets; i++)
        {
            var start = (int)((long)i * grid / SliceBuckets);
            var end = (int)Math.Max(start + 1, (long)(i + 1) * grid / SliceBuckets);

            var peak = 0;
            for (var j = start; j < end && j < samples; j++)
            {
                var value = Math.Abs((int)BitConverter.ToInt16(pcm, j * 2));
                if (value > peak) peak = value;
            }

            peaks[i] = Math.Min(1f, peak / 32768f);
        }

        try
        {
            var bytes = new byte[SliceBuckets * 4];
            Buffer.BlockCopy(peaks, 0, bytes, 0, bytes.Length);
            await File.WriteAllBytesAsync(target, bytes, ct);
        }
        catch
        {
            // The cache is best effort; the peaks are still returned.
        }

        return peaks;
    }

    private static float[] ReadFloats(byte[] bytes, int buckets)
    {
        var peaks = new float[buckets];
        System.Buffer.BlockCopy(bytes, 0, peaks, 0, buckets * 4);
        return peaks;
    }
}
