using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using CrossCut.Core;

namespace CrossCut.Controls;

/// <summary>
/// The overview bar under the timeline: the whole project at a glance, with a
/// thumb showing the part the timeline is looking at. Any press on the bar
/// scrubs the playhead and carries the view along with it, the same job
/// `TimelineScrollbar.tsx` does. Its colours come from the interface accent.
/// </summary>
public sealed class RailControl : FrameworkElement
{
    private bool _draggingBar;

    public IReadOnlyList<Segment> Segments { get; set; } = Array.Empty<Segment>();
    public double Duration { get; set; }
    public double ViewStart { get; set; }
    public double ViewEnd { get; set; } = 1;
    public double Position { get; set; }
    public double Fps { get; set; }

    /// <summary>A time on the rail was picked: seek there.</summary>
    public event Action<double>? SeekRequested;

    /// <summary>
    /// The bar was pressed: the playhead follows the pointer but the picture is
    /// held still, so a drag does not seek the preview dozens of times a second.
    /// </summary>
    public event Action? ScrubStarted;

    /// <summary>The pointer came up: catch the picture up with the playhead.</summary>
    public event Action? ScrubEnded;

    /// <summary>The playhead moved near an edge: scroll the timeline to follow it.</summary>
    public event Action<double, double>? ViewChanged;

    public RailControl()
    {
        Height = 17;
        Focusable = true;
        Cursor = Cursors.SizeWE;
        ClipToBounds = false;
        ToolTip = "Click or drag to scrub through the project";
    }

    private double Span => Math.Max(0.05, Math.Min(Math.Max(0.05, Duration), ViewEnd - ViewStart));

    private double Room => Math.Max(0, Duration - Span);

    protected override void OnRender(DrawingContext dc)
    {
        var width = ActualWidth;
        var height = ActualHeight;
        if (width <= 0 || height <= 0) return;

        var accent = AccentColor();
        var radius = height / 2;
        var track = new SolidColorBrush(Color.FromRgb(0x0D, 0x0F, 0x13));
        var line = Find("Line", Color.FromRgb(0x27, 0x2C, 0x36));

        dc.DrawRoundedRectangle(track, new Pen(line, 1),
            new Rect(0.5, 0.5, Math.Max(0, width - 1), Math.Max(0, height - 1)), radius, radius);

        if (!(Duration > 0)) return;

        dc.PushClip(new RectangleGeometry(new Rect(1, 1, Math.Max(0, width - 2), Math.Max(0, height - 2))));

        var kept = new SolidColorBrush(Color.FromArgb(0x6B, accent.R, accent.G, accent.B));
        var cut = new SolidColorBrush(Color.FromArgb(0x33, 0xD6, 0x60, 0x4E));

        foreach (var segment in Segments)
        {
            var left = segment.Start / Duration * width;
            var right = segment.End / Duration * width;
            var rect = new Rect(left, 3, Math.Max(1, right - left), Math.Max(1, height - 6));
            dc.DrawRectangle(segment.Enabled ? kept : cut, null, rect);
        }

        var start = Math.Clamp(ViewStart / Duration, 0, 1) * width;
        var end = Math.Clamp(ViewEnd / Duration, 0, 1) * width;
        var thumb = new Rect(start, 0, Math.Max(10, end - start), height);

        if (Room > 1e-6)
        {
            // Pannable: the thumb is the accent, so the visible window reads at a glance.
            dc.DrawRoundedRectangle(
                new SolidColorBrush(Color.FromArgb(0x29, accent.R, accent.G, accent.B)),
                new Pen(new SolidColorBrush(Color.FromArgb(0xD9, accent.R, accent.G, accent.B)), 1),
                thumb, radius, radius);
        }
        else
        {
            // Everything is visible: the thumb is just a quiet outline.
            dc.DrawRoundedRectangle(
                new SolidColorBrush(Color.FromArgb(0x08, 0xFF, 0xFF, 0xFF)),
                new Pen(line, 1), thumb, radius, radius);
        }

        var px = Math.Clamp(Position / Duration, 0, 1) * width;
        dc.DrawRectangle(Find("Err", Color.FromRgb(0xEF, 0x6B, 0x6B)), null, new Rect(px, 0, 1, height));

        dc.Pop();
    }

    private static Color AccentColor()
    {
        if (Application.Current?.TryFindResource("Accent") is SolidColorBrush { Color: var accent } && accent.A > 0)
            return accent;
        return Color.FromRgb(0xA5, 0x8B, 0xFF);
    }

    private static Brush Find(string key, Color fallback) =>
        Application.Current?.TryFindResource(key) as Brush ?? new SolidColorBrush(fallback);

    private double TimeAt(double x) =>
        Duration <= 0 ? 0 : Math.Clamp(x / Math.Max(1, ActualWidth) * Duration, 0, Duration);

    /// <summary>
    /// Moves the playhead and, when the timeline is zoomed in, keeps it inside
    /// the visible window by scrolling along with the pointer.
    /// </summary>
    private void Scrub(double time)
    {
        SeekRequested?.Invoke(time);

        if (Room <= 1e-6) return;

        var start = Math.Clamp(time - Span / 2, 0, Room);
        if (Math.Abs(start - ViewStart) < 1e-6) return;
        ViewChanged?.Invoke(start, start + Span);
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        Focus();
        if (!(Duration > 0)) return;

        _draggingBar = true;
        ScrubStarted?.Invoke();
        Scrub(TimeAt(e.GetPosition(this).X));
        CaptureMouse();
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (!_draggingBar || !(Duration > 0)) return;
        Scrub(TimeAt(e.GetPosition(this).X));
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (!_draggingBar) return;

        _draggingBar = false;
        ReleaseMouseCapture();
        ScrubEnded?.Invoke();
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        // A capture taken away mid-drag (another window, a modal) still has to
        // land the picture, or the preview would stay on the held frame.
        if (!_draggingBar) return;
        _draggingBar = false;
        ScrubEnded?.Invoke();
    }

    public void Refresh() => InvalidateVisual();

    /// <summary>
    /// Pages the view by whole screens, taking the playhead with it: the focused
    /// rail's PageUp / PageDown, as `TimelineScrollbar.tsx` has them.
    /// </summary>
    public void Page(int screens)
    {
        if (!(Duration > 0) || screens == 0) return;

        var span = Span;
        var room = Room;
        if (room <= 0) return;

        var start = Math.Clamp(ViewStart + span * 0.9 * screens, 0, room);
        ViewStart = start;
        ViewEnd = start + span;
        Position = Math.Clamp(start + span / 2, 0, Duration);

        SeekRequested?.Invoke(Position);
        ViewChanged?.Invoke(ViewStart, ViewEnd);
        Refresh();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.PageUp:
                Page(-1);
                e.Handled = true;
                return;
            case Key.PageDown:
                Page(1);
                e.Handled = true;
                return;
        }

        base.OnKeyDown(e);
    }
}
