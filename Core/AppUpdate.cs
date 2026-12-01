using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;

namespace CrossCut.Core;

public enum AppUpdateState
{
    Unavailable,
    Idle,
    Checking,
    Current,
    Downloading,
    Ready,
    Error,
}

/// <summary>How the About panel describes the last update check.</summary>
public sealed class AppUpdateStatus
{
    public AppUpdateState State { get; set; } = AppUpdateState.Idle;
    public string Version { get; set; } = "";
    public int Percent { get; set; }
    public string Message { get; set; } = "";
    public string InstallerPath { get; set; } = "";
}

/// <summary>
/// Checks the GitHub release feed, downloads the setup when a newer version
/// exists and hands it to the user to install. The Electron build leaves this
/// to `electron-updater`; this is the same feed and the same three answers:
/// up to date, downloading, or ready to install.
/// </summary>
public static class AppUpdate
{
    public const string ReleasesUrl = "https://api.github.com/repos/TheRhysWyrill/Crosscut/releases/latest";

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(30) };

    /// <summary>Set by a verification harness so the launcher can be inspected.</summary>
    internal static Func<ProcessStartInfo, bool>? LaunchOverride { get; set; }

    /// <summary>Set by a verification harness to exercise a download when the feed is current.</summary>
    internal static string? VersionOverride { get; set; }

    /// <summary>Set by a verification harness so the setup lands in a scratch folder.</summary>
    internal static string? DirectoryOverride { get; set; }

    /// <summary>Development builds have no feed, exactly as Electron answers.</summary>
    public static readonly bool FeedAvailable =
#if PACKAGED
        true;
#else
        false;
#endif

    public static AppUpdateStatus Status { get; private set; } = new()
    {
        State = AppUpdateState.Idle,
        Version = CurrentVersion,
    };

    /// <summary>Held so the six-hour check is not collected between ticks.</summary>
    private static System.Threading.Timer? _recurring;

    public static event Action? Changed;

    public static string CurrentVersion
    {
        get
        {
            if (VersionOverride is not null) return VersionOverride;
            var version = typeof(AppUpdate).Assembly.GetName().Version;
            return version is null ? "0.0.0" : $"{version.Major}.{version.Minor}.{version.Build}";
        }
    }

    public static string PendingDir =>
        DirectoryOverride ?? Path.Combine(AppPaths.Data, "update");

    private static void Set(AppUpdateState state, string version, int percent, string message, string installer = "")
    {
        Status = new AppUpdateStatus
        {
            State = state,
            Version = version,
            Percent = percent,
            Message = message,
            InstallerPath = installer,
        };

        Changed?.Invoke();
    }

    /// <summary>Checks the feed and, as the Electron build does, downloads a newer setup straight away.</summary>
    public static async Task<AppUpdateStatus> CheckAsync(CancellationToken ct = default)
    {
        if (!FeedAvailable)
        {
            Set(AppUpdateState.Unavailable, CurrentVersion, 0,
                "This build has no update feed; install a release build to get updates");
            return Status;
        }

        // A second check while one is running, or after the setup is waiting to
        // be installed, has nothing to do.
        if (Status.State is AppUpdateState.Checking or AppUpdateState.Downloading) return Status;
        if (Status.State == AppUpdateState.Ready && File.Exists(Status.InstallerPath)) return Status;

        Set(AppUpdateState.Checking, CurrentVersion, 0, "Checking for updates…");

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, ReleasesUrl);
            request.Headers.UserAgent.ParseAdd($"CrossCut/{CurrentVersion}");
            using var response = await Http.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode)
                throw new InvalidOperationException($"GitHub answered {(int)response.StatusCode}");

            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            var root = json.RootElement;
            var tag = root.TryGetProperty("tag_name", out var tagValue) ? tagValue.GetString() ?? "" : "";
            var latest = tag.TrimStart('v', 'V');

            if (!IsNewer(latest, CurrentVersion))
            {
                Set(AppUpdateState.Current, CurrentVersion, 0, "CrossCut is up to date");
                return Status;
            }

            string name = "", url = "", digest = "";
            if (root.TryGetProperty("assets", out var assets))
            {
                foreach (var asset in assets.EnumerateArray())
                {
                    var assetName = asset.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
                    if (!assetName.EndsWith("-setup.exe", StringComparison.OrdinalIgnoreCase)) continue;

                    name = assetName;
                    url = asset.TryGetProperty("browser_download_url", out var u) ? u.GetString() ?? "" : "";
                    digest = asset.TryGetProperty("digest", out var d) ? d.GetString() ?? "" : "";
                    break;
                }
            }

            if (url.Length == 0)
            {
                Set(AppUpdateState.Error, CurrentVersion, 0, "The release has no setup to download");
                return Status;
            }

            Set(AppUpdateState.Downloading, latest, 0, $"Downloading {latest}…");
            Directory.CreateDirectory(PendingDir);
            var target = Path.Combine(PendingDir, name);
            await DownloadAsync(url, target, digest, latest, ct);

            Set(AppUpdateState.Ready, latest, 100, $"Version {latest} is ready to install", target);
            return Status;
        }
        catch (OperationCanceledException)
        {
            Set(AppUpdateState.Error, CurrentVersion, 0, "The update check timed out");
            return Status;
        }
        catch (Exception ex)
        {
            Set(AppUpdateState.Error, CurrentVersion, 0, ex.Message);
            return Status;
        }
    }

    /// <summary>Starts the downloaded setup. The caller closes the app once it has.</summary>
    public static bool Install()
    {
        if (Status.State != AppUpdateState.Ready || Status.InstallerPath.Length == 0) return false;
        if (!File.Exists(Status.InstallerPath)) return false;

        var psi = new ProcessStartInfo(Status.InstallerPath) { UseShellExecute = true };
        try
        {
            return LaunchOverride?.Invoke(psi) ?? Process.Start(psi) is not null;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>The packaged app looks for an update shortly after launch, then twice a day.</summary>
    public static void StartAutoCheck()
    {
        if (!FeedAvailable) return;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(8));
                await CheckAsync();
            }
            catch
            {
                // A failed background check is reported in About, never thrown.
            }
        });

        _recurring = new System.Threading.Timer(_ =>
        {
            // The state guard in CheckAsync keeps a tick from stacking up on a
            // download that is still running.
            _ = CheckAsync();
        }, null, TimeSpan.FromHours(6), TimeSpan.FromHours(6));
    }

    private static bool IsNewer(string candidate, string current)
    {
        static int[] Numbers(string version) =>
            version.Split(new[] { '.', '-', '+' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(part => int.TryParse(part, out var number) ? number : 0)
                .ToArray();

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

    private static async Task DownloadAsync(string url, string target, string digest, string version, CancellationToken ct)
    {
        using var response = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"Download failed ({(int)response.StatusCode})");

        var total = response.Content.Headers.ContentLength ?? 0;
        await using var input = await response.Content.ReadAsStreamAsync(ct);
        await using var output = File.Create(target);

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[81920];
        long done = 0;
        var lastTick = DateTime.MinValue;

        while (true)
        {
            var read = await input.ReadAsync(buffer, ct);
            if (read == 0) break;

            await output.WriteAsync(buffer.AsMemory(0, read), ct);
            hash.AppendData(buffer, 0, read);
            done += read;

            var now = DateTime.UtcNow;
            if ((now - lastTick).TotalMilliseconds < 400) continue;
            lastTick = now;

            var percent = total > 0 ? (int)Math.Min(99, done * 100.0 / total) : 0;
            Set(AppUpdateState.Downloading, version, percent, $"Downloading {version}…");
        }

        if (digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
        {
            var expected = digest["sha256:".Length..].Trim();
            var actual = Convert.ToHexString(hash.GetHashAndReset());
            if (!string.Equals(expected, actual, StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    File.Delete(target);
                }
                catch
                {
                    // Left for the next attempt.
                }

                throw new InvalidOperationException("The update did not match its published checksum");
            }
        }
    }
}
