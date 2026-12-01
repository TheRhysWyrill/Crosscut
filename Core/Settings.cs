using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace CrossCut.Core;

public sealed class AppSettings
{
    public string FfmpegDir { get; set; } = "";
    public string OutDir { get; set; } = "";
    /// <summary>Default export folder per audio track, keyed by the track's stream index.</summary>
    public Dictionary<string, string> TrackOutDirs { get; set; } = new();
    /// <summary>Empty means the folder under the app data directory.</summary>
    public string ProjectsDir { get; set; } = "";
    public int Concurrency { get; set; } = 1;
    public string LastDir { get; set; } = "";
    public string Hardware { get; set; } = "auto";
    public string Accent { get; set; } = "#f0a33c";
    public bool QueueOpen { get; set; } = true;
    public string LastProjectId { get; set; } = "";
    public bool ReopenLastProject { get; set; }
    public bool SeenTour { get; set; }
    /// <summary>The install build's goodbye card, turned off with its checkbox.</summary>
    public bool SkipQuitPrompt { get; set; }
}

public static class Settings
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
    };

    public static AppSettings Current { get; private set; } = new();

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(AppPaths.SettingsFile))
            {
                var text = File.ReadAllText(AppPaths.SettingsFile);
                Current = JsonSerializer.Deserialize<AppSettings>(text, Options) ?? new AppSettings();
            }
        }
        catch
        {
            Current = new AppSettings();
        }

        Current.TrackOutDirs ??= new Dictionary<string, string>();
        return Current;
    }

    public static void Save()
    {
        try
        {
            AppPaths.Ensure(AppPaths.Data);
            File.WriteAllText(AppPaths.SettingsFile, JsonSerializer.Serialize(Current, Options));
        }
        catch
        {
            // A read-only profile must not break the app.
        }
    }

    /// <summary>
    /// Applies the accent colour to the running window, along with the darker
    /// partner its gradients use and the 14% wash the soft highlights use —
    /// the same three shades the stylesheet derives.
    /// </summary>
    public static void ApplyAccent(string hex)
    {
        if (!TryParse(hex, out var color)) return;
        if (Application.Current is null) return;

        var strong = Color.FromRgb(
            (byte)Math.Round(color.R * 0.82),
            (byte)Math.Round(color.G * 0.82),
            (byte)Math.Round(color.B * 0.82));

        var soft = Color.FromArgb(0x24, color.R, color.G, color.B);

        // Light accents need dark text on top of them, the way theme.ts flips
        // --accent-ink; a pale accent with cream text would be unreadable.
        var luminance = (0.2126 * color.R + 0.7152 * color.G + 0.0722 * color.B) / 255;
        var ink = luminance > 0.5
            ? Color.FromRgb(0x12, 0x0E, 0x06)
            : Color.FromRgb(0xF7, 0xF8, 0xFB);

        Application.Current.Resources["AccentColor"] = color;
        Application.Current.Resources["AccentStrongColor"] = strong;
        // A gradient's stops resolve their DynamicResource once, so the brush
        // itself has to be rebuilt for the mark and primary buttons to follow
        // a new accent instead of staying on the colour the app started with.
        var gradient = new LinearGradientBrush(color, strong, 90);
        gradient.Freeze();
        Application.Current.Resources["AccentGradient"] = gradient;
        Application.Current.Resources["AccentInkColor"] = ink;
        Application.Current.Resources["Accent"] = new SolidColorBrush(color);
        Application.Current.Resources["AccentStrong"] = new SolidColorBrush(strong);
        Application.Current.Resources["AccentInk"] = new SolidColorBrush(ink);
        Application.Current.Resources["AccentSoft"] = new SolidColorBrush(soft);

        // A style's DynamicResource is resolved when the button is created, so
        // buttons already on screen keep the ink of the previous accent. Put
        // the brush on each window (dialogs inherit it) and paint the primary
        // buttons that already exist.
        var inkBrush = new SolidColorBrush(ink);
        inkBrush.Freeze();
        foreach (Window window in Application.Current.Windows)
        {
            window.Resources["AccentInkColor"] = ink;
            window.Resources["AccentInk"] = inkBrush;
            PaintPrimaryButtons(window, inkBrush);
        }
    }

    /// <summary>Gives every visible primary button the ink its accent needs.</summary>
    private static void PaintPrimaryButtons(DependencyObject root, Brush ink)
    {
        if (root is Button button &&
            ReferenceEquals(button.Style, Application.Current?.TryFindResource("BtnPrimary") as Style))
        {
            button.Foreground = ink;
        }

        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
            PaintPrimaryButtons(VisualTreeHelper.GetChild(root, i), ink);
    }

    private static bool TryParse(string hex, out Color color)
    {
        color = Colors.Transparent;
        if (string.IsNullOrWhiteSpace(hex)) return false;
        try
        {
            color = (Color)ColorConverter.ConvertFromString(hex);
            return true;
        }
        catch
        {
            return false;
        }
    }
}
