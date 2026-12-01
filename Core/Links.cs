using System.Diagnostics;
using System.IO;

namespace CrossCut.Core;

/// <summary>
/// The shell features and the links the About and quit screens show. Every
/// external target goes through here, the way `main.mjs` routes `shell:*` and
/// `window.open` through Electron's shell.
/// </summary>
public static class Links
{
    // Copied from donation.config.json, which the Electron build reads.
    public const string DonateUrl = "https://www.paypal.com/donate/?hosted_button_id=5PBT87FAGSBSE";
    public const string DonateLabel = "Donate via PayPal";
    public const string Developer = "Rhys Wyrill";

    /// <summary>
    /// Real web links only — the same `^https?:` test the Electron window's
    /// open handler makes. Anything else is not handed to the shell.
    /// </summary>
    public static bool IsWeb(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
        (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);

    /// <summary>Opens a web link in the default browser.</summary>
    public static bool Open(string url)
    {
        if (!IsWeb(url)) return false;
        return Start(url);
    }

    /// <summary>Shows a file in its folder, selected rather than opened.</summary>
    public static bool Reveal(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        return Start("explorer.exe", Directory.Exists(path) ? $"\"{path}\"" : $"/select,\"{path}\"");
    }

    /// <summary>Hands a file or folder to its default application.</summary>
    public static bool OpenPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        return Start(path);
    }

    /// <summary>
    /// The shell launch itself. Left in place for the fidelity harness, which
    /// replaces it so the request can be inspected without opening a window.
    /// </summary>
    internal static Func<ProcessStartInfo, bool>? LaunchOverride { get; set; }

    private static bool Start(string target, string? arguments = null)
    {
        try
        {
            var info = arguments is null
                ? new ProcessStartInfo(target) { UseShellExecute = true }
                : new ProcessStartInfo(target, arguments) { UseShellExecute = true };

            if (LaunchOverride is not null) return LaunchOverride(info);
            Process.Start(info);
            return true;
        }
        catch
        {
            // No default handler, or the shell refused: nothing useful to do.
            return false;
        }
    }
}
