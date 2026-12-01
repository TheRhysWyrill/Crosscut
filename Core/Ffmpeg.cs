using System.Diagnostics;
using System.IO;
using System.Text;

namespace CrossCut.Core;

/// <summary>
/// Where the app keeps its settings, cache and projects: a `data` folder
/// alongside the exe, so the app is portable and nothing is written to AppData.
/// The managed FFmpeg lives there too, in `data/ffmpeg`.
/// </summary>
public static class AppPaths
{
    public static string Data { get; } = System.IO.Path.Combine(AppContext.BaseDirectory, "data");

    public static string Cache => Ensure(System.IO.Path.Combine(Data, "cache"));
    public static string Projects => Ensure(System.IO.Path.Combine(Data, "projects"));
    // A separate file from the Electron app's queue.json, so running both builds
    // side by side cannot rewrite each other's job list.
    public static string QueueFile => System.IO.Path.Combine(Data, "queue-native.json");
    public static string SettingsFile => System.IO.Path.Combine(Data, "settings.json");
    public static string ClipLists => Ensure(System.IO.Path.Combine(Data, "cutlists"));

    /// <summary>
    /// The app was Cutwright before, so carry that data folder over once — the
    /// same one-time copy `main.mjs` makes. A data folder that already exists is
    /// never touched, so the two builds cannot rewrite each other.
    /// </summary>
    public static bool MigrateLegacyData(string legacy, string target, bool skipCache = false)
    {
        try
        {
            // The target often already exists: the installer ships FFmpeg in
            // `data/ffmpeg`. Settings are the marker that the copy happened.
            if (!Directory.Exists(legacy) || File.Exists(System.IO.Path.Combine(target, "settings.json")))
                return false;
            CopyFolder(legacy, target, skipCache);
            return true;
        }
        catch
        {
            // A half-copied folder can be filled in next launch; never block startup.
            return false;
        }
    }

    /// <summary>
    /// Earlier builds kept everything in AppData: the Electron app in
    /// `CrossCut\data`, and the native builds before this one in the same place.
    /// Carry those settings over once into `data` beside the exe. The cache is
    /// skipped because it is rebuilt from the footage anyway.
    /// </summary>
    public static void MigrateLegacyData()
    {
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        MigrateLegacyData(System.IO.Path.Combine(appData, "CrossCut", "data"), Data, skipCache: true);
        MigrateLegacyData(System.IO.Path.Combine(appData, "Cutwright", "data"), Data, skipCache: true);
        Ensure(Data);
    }

    private static void CopyFolder(string from, string to, bool skipCache = false)
    {
        Directory.CreateDirectory(to);
        foreach (var file in Directory.GetFiles(from))
        {
            File.Copy(file, System.IO.Path.Combine(to, System.IO.Path.GetFileName(file)), overwrite: false);
        }

        foreach (var dir in Directory.GetDirectories(from))
        {
            if (skipCache && System.IO.Path.GetFileName(dir).Equals("cache", StringComparison.OrdinalIgnoreCase))
                continue;
            CopyFolder(dir, System.IO.Path.Combine(to, System.IO.Path.GetFileName(dir)), skipCache);
        }
    }

    public static string Ensure(string dir)
    {
        Directory.CreateDirectory(dir);
        return dir;
    }
}

/// <summary>What the FFmpeg check found: paths, version and hardware encoders.</summary>
public sealed class ToolReport
{
    public bool Ok { get; set; }
    public string Ffmpeg { get; set; } = "";
    public string Ffprobe { get; set; } = "";
    public string Source { get; set; } = "";
    public string Version { get; set; } = "";
    public bool Nvenc { get; set; }
    public bool Qsv { get; set; }
    public bool Amf { get; set; }
    public bool Av1 { get; set; }
    public Dictionary<string, bool> Encoders { get; } = new(StringComparer.OrdinalIgnoreCase);
}

public static class Ffmpeg
{
    private static string _dir = "";
    private static ToolReport _tools = new();

    public static string Dir => _dir;
    public static ToolReport Tools => _tools;
    public static string Exe => System.IO.Path.Combine(_dir, "ffmpeg.exe");
    public static string ProbeExe => System.IO.Path.Combine(_dir, "ffprobe.exe");
    public static bool Ready => _tools.Ok;

    /// <summary>
    /// Looks for FFmpeg in the order the app always has: the folder chosen in
    /// Settings, then a build refreshed from Settings (which lives in
    /// `data/ffmpeg` beside the exe, so reinstalling never undoes it), then the
    /// copy shipped beside the exe, then PATH.
    /// </summary>
    public static async Task<ToolReport> LocateAsync(string preferred = "", CancellationToken ct = default)
    {
        FfmpegUpdate.MigrateManaged();
        var candidates = new List<(string dir, string source)>();

        if (!string.IsNullOrWhiteSpace(preferred))
            candidates.Add((preferred, "settings"));

        var updated = FfmpegUpdate.ManagedDir;
        if (File.Exists(System.IO.Path.Combine(updated, "ffmpeg.exe")))
            candidates.Add((updated, "updated"));

        var baseDir = AppContext.BaseDirectory;
        for (var dir = new DirectoryInfo(baseDir); dir is not null; dir = dir.Parent)
        {
            var bundled = System.IO.Path.Combine(dir.FullName, "vendor", "ffmpeg", "win32-x64");
            if (File.Exists(System.IO.Path.Combine(bundled, "ffmpeg.exe")))
            {
                candidates.Add((bundled, "bundled"));
                break;
            }
        }

        var onPath = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var part in onPath.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            if (File.Exists(System.IO.Path.Combine(part, "ffmpeg.exe")))
            {
                candidates.Add((part, "PATH"));
                break;
            }
        }

        var report = new ToolReport();
        foreach (var (dir, source) in candidates)
        {
            try
            {
                var result = await RunCaptureAsync(
                    System.IO.Path.Combine(dir, "ffmpeg.exe"),
                    "-hide_banner -version",
                    ct);

                if (!result.Ok) continue;

                report.Ok = true;
                report.Source = source;
                report.Ffmpeg = System.IO.Path.Combine(dir, "ffmpeg.exe");
                report.Ffprobe = System.IO.Path.Combine(dir, "ffprobe.exe");
                report.Version = ParseVersion(result.Output);
                _dir = dir;

                await ReadEncodersAsync(report, ct);
                break;
            }
            catch
            {
                // A broken candidate is skipped; the next one may be fine.
            }
        }

        if (!report.Ok) _dir = "";
        _tools = report;
        return report;
    }

    private static string ParseVersion(string output)
    {
        // "ffmpeg version 9.1-full_build-www.gyan.dev Copyright (c) ..."
        foreach (var line in output.Split('\n'))
        {
            var text = line.Trim();
            if (!text.StartsWith("ffmpeg version", StringComparison.OrdinalIgnoreCase)) continue;
            var rest = text["ffmpeg version".Length..].Trim();
            var space = rest.IndexOf(' ');
            return space > 0 ? rest[..space] : rest;
        }
        return "";
    }

    private static async Task ReadEncodersAsync(ToolReport report, CancellationToken ct)
    {
        var result = await RunCaptureAsync(System.IO.Path.Combine(_dir, "ffmpeg.exe"), "-hide_banner -encoders", ct);
        if (!result.Ok) return;

        foreach (var line in result.Output.Split('\n'))
        {
            // " V..... h264_nvenc  NVIDIA NVENC H.264 encoder"
            var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2) continue;
            var name = parts[1];
            if (name.Length < 3 || name.StartsWith("=", StringComparison.Ordinal)) continue;
            if (!char.IsLetter(name[0]) && name[0] != '_') continue;
            report.Encoders[name] = true;
        }

        report.Nvenc = report.Encoders.ContainsKey("h264_nvenc");
        report.Qsv = report.Encoders.ContainsKey("h264_qsv");
        report.Amf = report.Encoders.ContainsKey("h264_amf");
        report.Av1 = report.Encoders.ContainsKey("libsvtav1") || report.Encoders.ContainsKey("av1_nvenc");
    }

    public static bool HasEncoder(string name) =>
        _tools.Encoders.TryGetValue(name, out var present) && present;

    /// <summary>Runs FFmpeg and hands every stderr line to the caller.</summary>
    public static async Task<int> RunAsync(
        string arguments,
        Action<string>? onLine,
        CancellationToken ct,
        string? exe = null,
        ProcessPriorityClass? priority = null)
    {
        var psi = new ProcessStartInfo
        {
            FileName = exe ?? Exe,
            Arguments = arguments,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };

        using var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is not null) onLine?.Invoke(e.Data);
        };

        if (!process.Start()) throw new InvalidOperationException("FFmpeg could not be started.");
        SetPriority(process, priority);
        process.BeginErrorReadLine();
        process.BeginOutputReadLine();

        try
        {
            await process.WaitForExitAsync(ct);
        }
        catch (OperationCanceledException)
        {
            TryKill(process);
            throw;
        }

        return process.ExitCode;
    }

    /// <summary>
    /// Drops a background read below the player and the queue. Windows refuses
    /// the change on a few machines, and a read that cannot be demoted still runs.
    /// </summary>
    private static void SetPriority(Process process, ProcessPriorityClass? priority)
    {
        if (priority is not { } value) return;
        try
        {
            process.PriorityClass = value;
        }
        catch
        {
            // Not every process handle grants this; the read is still fine.
        }
    }

    public static void TryKill(Process process)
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

    /// <summary>Runs FFmpeg and returns its stdout as raw bytes (decoded PCM, images).</summary>
    public static async Task<byte[]> ReadBytesAsync(
        string arguments,
        CancellationToken ct,
        ProcessPriorityClass? priority = null)
    {
        var psi = new ProcessStartInfo
        {
            FileName = Exe,
            Arguments = arguments,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        using var process = new Process { StartInfo = psi };
        if (!process.Start()) return Array.Empty<byte>();
        SetPriority(process, priority);

        using var buffer = new MemoryStream();
        var copy = process.StandardOutput.BaseStream.CopyToAsync(buffer, ct);
        var error = process.StandardError.ReadToEndAsync(ct);

        try
        {
            await Task.WhenAll(copy, error, process.WaitForExitAsync(ct));
        }
        catch (OperationCanceledException)
        {
            TryKill(process);
            throw;
        }

        return buffer.ToArray();
    }

    public static async Task<(bool Ok, string Output)> RunCaptureAsync(
        string exe,
        string arguments,
        CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = exe,
            Arguments = arguments,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };

        using var process = new Process { StartInfo = psi };
        if (!process.Start()) return (false, "");

        var output = process.StandardOutput.ReadToEndAsync(ct);
        var error = process.StandardError.ReadToEndAsync(ct);
        await process.WaitForExitAsync(ct);

        return (process.ExitCode == 0, await output + await error);
    }
}
