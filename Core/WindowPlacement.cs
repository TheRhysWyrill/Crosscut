using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;

namespace CrossCut.Core;

/// <summary>The window rectangle and maximise flag kept between launches.</summary>
public sealed class SavedPlacement
{
    public bool Maximized { get; set; }
    public double X { get; set; }
    public double Y { get; set; }
    public double Width { get; set; }
    public double Height { get; set; }
}

/// <summary>
/// Remembers where the window was, and clamps it onto a display that still
/// exists. Mirrors `loadWindowState` / `saveWindowState` / `fitToDisplays` in
/// `electron/main.mjs`, including the same file name and JSON shape.
/// </summary>
public static class WindowPlacement
{
    public const double MinWidth = 1180;
    public const double MinHeight = 720;
    public const double DefaultWidth = 1560;
    public const double DefaultHeight = 940;

    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
    };

    public static string File => Path.Combine(AppPaths.Data, "window.json");

    public static SavedPlacement? Load()
    {
        try
        {
            if (!System.IO.File.Exists(File)) return null;

            var saved = JsonSerializer.Deserialize<SavedPlacement>(System.IO.File.ReadAllText(File), Options);
            if (saved is null) return null;

            // A zero-sized or garbage rectangle would leave the window unusable.
            if (saved.Width <= 0 || saved.Height <= 0) return null;
            return saved;
        }
        catch
        {
            return null;
        }
    }

    public static void Save(Window window)
    {
        try
        {
            // RestoreBounds is the normal rectangle even while maximised, which is
            // what the Electron build stores.
            var bounds = window.WindowState == WindowState.Normal
                ? new Rect(window.Left, window.Top, window.Width, window.Height)
                : window.RestoreBounds;

            if (bounds.Width <= 0 || bounds.Height <= 0) bounds = new Rect(0, 0, DefaultWidth, DefaultHeight);

            var saved = new SavedPlacement
            {
                Maximized = window.WindowState == WindowState.Maximized,
                X = Math.Round(bounds.X),
                Y = Math.Round(bounds.Y),
                Width = Math.Round(bounds.Width),
                Height = Math.Round(bounds.Height),
            };

            AppPaths.Ensure(AppPaths.Data);
            System.IO.File.WriteAllText(File, JsonSerializer.Serialize(saved, Options));
        }
        catch
        {
            // A read-only profile must not break closing.
        }
    }

    /// <summary>The remembered rectangle, moved and shrunk onto a display that exists.</summary>
    public static Rect Fit(SavedPlacement state)
    {
        var width = Math.Clamp(state.Width > 0 ? state.Width : DefaultWidth, MinWidth, 16000);
        var height = Math.Clamp(state.Height > 0 ? state.Height : DefaultHeight, MinHeight, 16000);

        var centreX = (int)Math.Round(state.X + width / 2);
        var centreY = (int)Math.Round(state.Y + height / 2);

        // MONITOR_DEFAULTTONULL, then the primary display: the same fallback the
        // Electron build uses when a second monitor was unplugged.
        var monitor = MonitorFromPoint(new NativePoint { X = centreX, Y = centreY }, 0);
        if (monitor == IntPtr.Zero) monitor = MonitorFromPoint(new NativePoint(), 1);

        var work = new Rect(0, 0, SystemParameters.PrimaryScreenWidth, SystemParameters.PrimaryScreenHeight);
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (monitor != IntPtr.Zero && GetMonitorInfo(monitor, ref info))
        {
            work = new Rect(
                info.Work.Left,
                info.Work.Top,
                Math.Max(1, info.Work.Right - info.Work.Left),
                Math.Max(1, info.Work.Bottom - info.Work.Top));
        }

        var w = Math.Min(width, work.Width);
        var h = Math.Min(height, work.Height);
        var x = Math.Clamp(state.X, work.Left, Math.Max(work.Left, work.Right - w));
        var y = Math.Clamp(state.Y, work.Top, Math.Max(work.Top, work.Bottom - h));

        return new Rect(x, y, w, h);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int Size;
        public NativeRect Monitor;
        public NativeRect Work;
        public uint Flags;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(NativePoint point, uint flags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);
}
