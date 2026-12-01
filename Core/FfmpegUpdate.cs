using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace CrossCut.Core;

/// <summary>What gyan.dev's release feed answered, as the Settings panel shows it.</summary>
public sealed class FfmpegUpdateInfo
{
    public string Current { get; set; } = "";
    public string Latest { get; set; } = "";
    public bool Available { get; set; }
    public bool Managed { get; set; }
    public string Url { get; set; } = FfmpegUpdate.ZipUrl;
    public string Error { get; set; } = "";
}

/// <summary>
/// Refreshes the FFmpeg the app uses without shipping a new installer. The copy
/// beside the exe cannot be replaced while the app runs, so a newer release is
/// unpacked into `data/ffmpeg` beside the exe, which `Ffmpeg.LocateAsync`
/// prefers. Port of `server/ffmpeg-update.mjs`.
/// </summary>
public static class FfmpegUpdate
{
    public const string VersionUrl = "https://www.gyan.dev/ffmpeg/builds/release-version";
    public const string ZipUrl = "https://www.gyan.dev/ffmpeg/builds/ffmpeg-release-essentials.zip";

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(10) };

    /// <summary>Set by a verification harness so a refresh lands in a scratch folder.</summary>
    internal static string? DirectoryOverride { get; set; }

    public static string ManagedDir => DirectoryOverride ?? Path.Combine(AppContext.BaseDirectory, "data", "ffmpeg");

    /// <summary>
    /// Earlier builds kept a refreshed FFmpeg in AppData. Bring that copy over
    /// to `data/ffmpeg` beside the exe once, so an update does not have to be
    /// downloaded again after the move.
    /// </summary>
    public static void MigrateManaged()
    {
        if (DirectoryOverride is not null) return;

        try
        {
            if (File.Exists(Path.Combine(ManagedDir, "ffmpeg.exe"))) return;

            var legacy = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "CrossCut", "data", "ffmpeg");
            if (!Directory.Exists(legacy)) return;

            Directory.CreateDirectory(ManagedDir);
            foreach (var file in Directory.GetFiles(legacy))
            {
                var target = Path.Combine(ManagedDir, Path.GetFileName(file));
                if (!File.Exists(target)) File.Copy(file, target, overwrite: false);
            }
        }
        catch
        {
            // A failed copy just means the next refresh writes the folder itself.
        }
    }

    /// <summary>The version stamped by a refresh, or the running copy if it is that refresh.</summary>
    public static string InstalledVersion()
    {
        try
        {
            var stamp = Path.Combine(ManagedDir, "version.json");
            if (File.Exists(stamp))
            {
                using var json = JsonDocument.Parse(File.ReadAllText(stamp));
                if (json.RootElement.TryGetProperty("version", out var version))
                    return version.GetString() ?? "";
            }
        }
        catch
        {
            // A damaged stamp just means "not refreshed here".
        }

        return Ffmpeg.Tools.Source == "updated" ? Ffmpeg.Tools.Version : "";
    }

    /// <summary>"9.0.2-essentials_build-www.gyan.dev" and "9.0.2" both give [9, 0, 2].</summary>
    private static int[] Numbers(string version) =>
        Regex.Matches(version ?? "", @"\d+")
            .Select(match => int.TryParse(match.Value, out var number) ? number : 0)
            .ToArray();

    private static bool IsNewer(string candidate, string current)
    {
        var a = Numbers(candidate);
        var b = Numbers(current);
        for (var index = 0; index < Math.Max(a.Length, b.Length); index++)
        {
            var left = index < a.Length ? a[index] : 0;
            var right = index < b.Length ? b[index] : 0;
            if (left != right) return left > right;
        }

        return false;
    }

    public static async Task<FfmpegUpdateInfo> CheckAsync(CancellationToken ct = default)
    {
        var managed = InstalledVersion();
        var current = managed.Length > 0 ? managed : Ffmpeg.Tools.Version;

        try
        {
            var latest = await LatestVersionAsync(ct);
            return new FfmpegUpdateInfo
            {
                Current = current,
                Latest = latest,
                Available = IsNewer(latest, current),
                Managed = managed.Length > 0,
            };
        }
        catch (Exception ex)
        {
            return new FfmpegUpdateInfo
            {
                Current = current,
                Managed = managed.Length > 0,
                Error = ex.Message,
            };
        }
    }

    private static async Task<string> LatestVersionAsync(CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));

        var text = (await Http.GetStringAsync(VersionUrl, timeout.Token)).Trim();
        var first = text.Split('\n')[0].Trim();
        if (first.Length == 0 || !char.IsDigit(first[0]))
            throw new InvalidOperationException("Could not read the current FFmpeg version");

        return first;
    }

    /// <summary>
    /// Downloads and installs a newer release build if there is one. Both files
    /// are staged and only then renamed into place, so a failed refresh cannot
    /// leave the app with half a pair.
    /// </summary>
    public static async Task<(bool Updated, string Version)> InstallAsync(
        IProgress<(double Percent, string Stage)>? progress,
        Action<string>? log,
        CancellationToken ct)
    {
        progress?.Report((0, "Checking gyan.dev for the current build"));
        var latest = await LatestVersionAsync(ct);
        var current = InstalledVersion();
        if (current.Length == 0) current = Ffmpeg.Tools.Version;

        if (!IsNewer(latest, current))
        {
            log?.Invoke($"FFmpeg {current} is already the current release build");
            progress?.Report((100, ""));
            return (false, current);
        }

        log?.Invoke($"Downloading FFmpeg {latest} (about 100 MB)");
        var zip = Path.Combine(Path.GetTempPath(), $"ffmpeg-{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}.zip");
        var staging = Path.Combine(Path.GetTempPath(), $"ffmpeg-unpack-{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}");

        try
        {
            await DownloadAsync(ZipUrl, zip, latest, progress, log, ct);

            progress?.Report((0, "Unpacking"));
            Directory.CreateDirectory(staging);
            Unpack(zip, staging);

            var files = Walk(staging).ToList();
            string? Pick(string name) => files.FirstOrDefault(file =>
                string.Equals(Path.GetFileName(file), name, StringComparison.OrdinalIgnoreCase));

            var ffmpeg = Pick("ffmpeg.exe");
            var ffprobe = Pick("ffprobe.exe");
            if (ffmpeg is null || ffprobe is null)
                throw new InvalidOperationException("The download did not contain ffmpeg and ffprobe");

            Directory.CreateDirectory(ManagedDir);
            foreach (var file in new[] { ffmpeg, ffprobe })
            {
                var target = Path.Combine(ManagedDir, Path.GetFileName(file));
                var fresh = target + ".new";
                File.Copy(file, fresh, true);
                File.Move(fresh, target, true);
            }

            foreach (var extra in new[] { "LICENSE.txt", "NOTICE.txt" })
            {
                var source = Pick(extra);
                if (source is not null) File.Copy(source, Path.Combine(ManagedDir, extra), true);
            }

            File.WriteAllText(Path.Combine(ManagedDir, "version.json"), JsonSerializer.Serialize(new
            {
                version = latest,
                updatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                url = ZipUrl,
            }));

            var report = await Ffmpeg.LocateAsync(Settings.Current.FfmpegDir, ct);
            if (!report.Ok) throw new InvalidOperationException("The new FFmpeg did not start");

            log?.Invoke($"Now using FFmpeg {report.Version} from {ManagedDir}");
            progress?.Report((100, ""));
            return (true, report.Version);
        }
        finally
        {
            foreach (var target in new[] { zip, staging })
            {
                try
                {
                    if (Directory.Exists(target)) Directory.Delete(target, true);
                    else File.Delete(target);
                }
                catch
                {
                    // A locked temp file is not worth failing the update over.
                }
            }
        }
    }

    private static async Task DownloadAsync(
        string url,
        string target,
        string version,
        IProgress<(double Percent, string Stage)>? progress,
        Action<string>? log,
        CancellationToken ct)
    {
        using var response = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"Download failed ({(int)response.StatusCode})");

        var total = response.Content.Headers.ContentLength ?? 0;
        await using var input = await response.Content.ReadAsStreamAsync(ct);
        await using var output = File.Create(target);

        var buffer = new byte[81920];
        long done = 0;
        var lastTick = DateTime.MinValue;
        var lastMb = -1L;

        while (true)
        {
            var read = await input.ReadAsync(buffer, ct);
            if (read == 0) break;

            await output.WriteAsync(buffer.AsMemory(0, read), ct);
            done += read;

            var now = DateTime.UtcNow;
            if ((now - lastTick).TotalMilliseconds < 400) continue;
            lastTick = now;

            progress?.Report((total > 0 ? Math.Min(99, done * 100.0 / total) : 0, $"Downloading FFmpeg {version}"));

            var mb = done / (1024 * 1024);
            if (mb == lastMb) continue;
            lastMb = mb;
            log?.Invoke(total > 0
                ? $"Downloaded {mb} of {total / (1024 * 1024)} MB"
                : $"Downloaded {mb} MB");
        }
    }

    private static void Unpack(string zip, string staging)
    {
        // Windows 10 and later ship bsdtar, which reads zip archives.
        var psi = new ProcessStartInfo("tar", $"-xf \"{zip}\" -C \"{staging}\"")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        using var process = Process.Start(psi) ?? throw new InvalidOperationException("Could not start tar to unpack the download");
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();

        if (process.ExitCode != 0)
        {
            var detail = error.Trim();
            throw new InvalidOperationException(
                $"Could not unpack the download: {(detail.Length > 0 ? detail : process.ExitCode.ToString())}");
        }
    }

    private static IEnumerable<string> Walk(string dir, int depth = 0)
    {
        if (depth > 4) yield break;

        string[] files;
        string[] dirs;
        try
        {
            files = Directory.GetFiles(dir);
            dirs = Directory.GetDirectories(dir);
        }
        catch
        {
            yield break;
        }

        foreach (var file in files) yield return file;
        foreach (var child in dirs)
            foreach (var file in Walk(child, depth + 1))
                yield return file;
    }
}
