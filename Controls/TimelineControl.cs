using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using CrossCut.Core;

namespace CrossCut.Controls;

/// <summary>
/// The timeline: a ruler, the recordings, the kept and cut fragments and the
/// playhead. Drawing it directly keeps it sharp at any zoom and costs nothing
/// when the project is idle.
/// </summary>
public sealed class TimelineControl : FrameworkElement
{
    private const double StripHeight = 34;
    private const double RulerTop = StripHeight;
    private const double RulerHeight = 22;
    private const double ClipBandHeight = 24;
    private const double ClipTop = RulerTop + RulerHeight;
    private const double FragmentTop = ClipTop + ClipBandHeight + 6;
    private const double FragmentHeight = 34;
    private const double WaveTop = FragmentTop + FragmentHeight + 9;

    private static readonly Typeface Face = new("Segoe UI");

    // The palette the Electron canvas paints with.
    private static readonly Brush Backdrop = new SolidColorBrush(Color.FromRgb(0x0D, 0x0F, 0x13));
    private static readonly Brush RulerBrush = new SolidColorBrush(Color.FromRgb(0x6B, 0x75, 0x85));
    private static readonly Brush ClipBand = new SolidColorBrush(Color.FromRgb(0x10, 0x13, 0x18));
    private static readonly Brush ClipBandAlt = new SolidColorBrush(Color.FromRgb(0x13, 0x16, 0x1C));
    private static readonly Brush CutBrush = new SolidColorBrush(Color.FromArgb(0x26, 0xD6, 0x60, 0x4E));
    private static readonly Brush PlayheadBrush = new SolidColorBrush(Color.FromRgb(0xEF, 0x6B, 0x6B));
    private static readonly Pen CutPen = new(new SolidColorBrush(Color.FromArgb(0x59, 0xD6, 0x60, 0x4E)), 1);
    private static readonly Pen TickPen = new(new SolidColorBrush(Color.FromArgb(0x1F, 0xFF, 0xFF, 0xFF)), 1);
    private static readonly Pen BandPen = new(new SolidColorBrush(Color.FromArgb(0x26, 0xFF, 0xFF, 0xFF)), 1);
    private static readonly Brush WaveBackdrop = new SolidColorBrush(Color.FromArgb(0x05, 0xFF, 0xFF, 0xFF));
    private static readonly Brush WaveBrush = new SolidColorBrush(Color.FromRgb(0x2D, 0x6B, 0x67));
    private static readonly Brush WaveBrightBrush = new SolidColorBrush(Color.FromRgb(0x46, 0xA0, 0x99));
    private static readonly Brush MarkerBrush = new SolidColorBrush(Color.FromRgb(0x7F, 0xB2, 0xFF));
    private static readonly Pen MarkerPen = new(MarkerBrush, 1);
    private static readonly Pen MarkerSelPen = new(Brushes.White, 2);

    private static readonly DrawingBrush Hatch = BuildHatch();
    private static readonly Pen KeyPen = new(new SolidColorBrush(Color.FromRgb(0x4D, 0x56, 0x66)), 1);

    private bool _dragging;
    private bool _draggingClip;
    private int _clipFrom = -1;
    private int _clipTarget = -1;
    private bool _draggingEdge;
    private Segment? _edgeSegment;
    private bool _edgeIsStart;
    private bool _draggingMarker;
    private int _dragMarker = -1;

    // The whole timeline except the playhead, kept between frames; _version is
    // bumped by Refresh so it is rebuilt only when something under it changed.
    private DrawingGroup? _layers;
    private int _version;
    private int _layersVersion = -1;
    private double _layersWidth;
    private double _layersHeight;

    public IReadOnlyList<MediaInfo> Clips { get; set; } = Array.Empty<MediaInfo>();
    public IReadOnlyList<Segment> Segments { get; set; } = Array.Empty<Segment>();
    public double Duration { get; set; }
    public double ViewStart { get; set; }
    public double ViewEnd { get; set; } = 1;
    public double Position { get; set; }
    public string? SelectedId { get; set; }

    /// <summary>Video keyframes of every recording, in project time.</summary>
    public IReadOnlyList<double> Keyframes { get; set; } = Array.Empty<double>();

    /// <summary>Thumbnails across the visible window, each at its project time.</summary>
    public IReadOnlyList<FilmFrame> Filmstrip { get; set; } = Array.Empty<FilmFrame>();

    /// <summary>Peaks for the visible window, stitched over project time.</summary>
    public WaveWindow? Waveform { get; set; }

    /// <summary>The Cuts panel's snap chip: dragged times stick to keyframes and edges.</summary>
    public bool SnapEnabled { get; set; } = true;

    /// <summary>Index of the highlighted marker, or -1 when none is selected.</summary>
    public int SelectedMarker { get; set; } = -1;

    public event Action<double>? SeekRequested;
    public event Action<double, double>? ViewChanged;
    public event Action<string>? SegmentPicked;
    public event Action<string, bool, double>? EdgeMoved;
    public event Action<int>? MarkerPicked;
    public event Action<int, double>? MarkerMoved;

    /// <summary>A clip band was dragged onto another recording's place.</summary>
    public event Action<string, int>? ClipReordered;

    public TimelineControl()
    {
        Focusable = true;
        ClipToBounds = true;
        Height = 132;
        MinHeight = 96;
        Cursor = Cursors.Hand;
    }

    protected override void OnRender(DrawingContext dc)
    {
        var width = ActualWidth;
        var height = ActualHeight;
        if (width <= 0 || height <= 0) return;

        if (Duration <= 0)
        {
            dc.DrawRectangle(Backdrop, null, new Rect(0, 0, width, height));
            dc.DrawText(Label("Open a recording to start cutting.", 12, RulerBrush), new Point(14, height / 2 - 8));
            return;
        }

        var span = Math.Max(0.001, ViewEnd - ViewStart);

        // Everything but the playhead only changes when the view, the peaks, the
        // stills or the fragments do, and drawing it costs a rectangle per pixel
        // of waveform plus the ruler's text. It is kept as one drawing and only
        // the playhead is painted on top, so following the playhead does not pay
        // for the picture under it twelve times a second.
        if (_layers is null || _layersVersion != _version || _layersWidth != width || _layersHeight != height)
        {
            var group = new DrawingGroup();
            using (var layers = group.Open())
            {
                double X(double time) => (time - ViewStart) / span * width;

                layers.DrawRectangle(Backdrop, null, new Rect(0, 0, width, height));
                DrawFilmstrip(layers, width, X);
                DrawRuler(layers, width, span, X);

                layers.PushClip(new RectangleGeometry(new Rect(0, ClipTop, width, ClipBandHeight)));
                DrawClips(layers, X);
                DrawKeyframes(layers, width);
                layers.Pop();

                DrawWaveform(layers, width);
                DrawSegments(layers, width, X);
                DrawMarkers(layers, width);
            }

            group.Freeze();
            _layers = group;
            _layersVersion = _version;
            _layersWidth = width;
            _layersHeight = height;
        }

        double X2(double time) => (time - ViewStart) / span * width;

        dc.DrawDrawing(_layers);
        DrawClipDrop(dc, height, X2);
        DrawPlayhead(dc, height, X2(Position));
    }

    /// <summary>
    /// The strip of stills above the ruler: each frame sits where its time is,
    /// one cell wide, so the strip reads as the recording passing by.
    /// </summary>
    private void DrawFilmstrip(DrawingContext dc, double width, Func<double, double> x)
    {
        dc.DrawRectangle(ClipBand, null, new Rect(0, 0, width, StripHeight));

        if (Filmstrip.Count == 0)
        {
            dc.DrawLine(BandPen, new Point(0, StripHeight - 0.5), new Point(width, StripHeight - 0.5));
            return;
        }

        var cell = width / Math.Max(1, Filmstrip.Count);
        dc.PushClip(new RectangleGeometry(new Rect(0, 0, width, StripHeight)));

        foreach (var frame in Filmstrip)
        {
            var left = x(frame.Time) - cell / 2;
            if (left > width || left + cell < 0) continue;

            // Fill the cell the way `object-fit: cover` does, so a still never
            // looks stretched when the cells are wider or narrower than 16:9.
            var image = frame.Image;
            var scale = Math.Max(cell / Math.Max(1, image.PixelWidth), StripHeight / Math.Max(1, image.PixelHeight));
            var frameWidth = image.PixelWidth * scale;
            var frameHeight = image.PixelHeight * scale;

            dc.PushClip(new RectangleGeometry(new Rect(left, 0, cell, StripHeight)));
            dc.DrawImage(image, new Rect(
                left + (cell - frameWidth) / 2,
                (StripHeight - frameHeight) / 2,
                frameWidth,
                frameHeight));
            dc.Pop();
        }

        dc.Pop();
        dc.DrawLine(BandPen, new Point(0, StripHeight - 0.5), new Point(width, StripHeight - 0.5));
    }

    /// <summary>
    /// The waveform under the fragments. Only the visible window is known, so
    /// the peaks are mapped onto project time and drawn a pixel at a time, the
    /// way the Electron canvas does it.
    /// </summary>
    private void DrawWaveform(DrawingContext dc, double width)
    {
        var top = WaveTop;
        var bottom = Math.Max(top + 10, ActualHeight - 12);
        if (bottom <= top) return;

        dc.DrawRectangle(WaveBackdrop, null, new Rect(0, top, width, bottom - top));
        if (Waveform is not { Peaks.Length: > 1 } wave) return;

        var mid = (top + bottom) / 2;
        var amplitude = (bottom - top) / 2 - 1;
        var span = Math.Max(0.001, wave.End - wave.Start);
        var count = wave.Peaks.Length;

        for (var px = 0; px < (int)width; px++)
        {
            var from = TimeAt(px);
            var to = TimeAt(px + 1);
            if (to < wave.Start || from > wave.End) continue;

            var first = Math.Max(0, (int)Math.Floor((from - wave.Start) / span * count));
            var last = Math.Min(count, Math.Max(first + 1, (int)Math.Ceiling((to - wave.Start) / span * count)));

            var peak = 0f;
            for (var i = first; i < last; i++) if (wave.Peaks[i] > peak) peak = wave.Peaks[i];

            var height = Math.Max(0.8, peak * amplitude);
            dc.DrawRectangle(peak > 0.6f ? WaveBrightBrush : WaveBrush, null, new Rect(px, mid - height, 1, height * 2));
        }
    }

    /// <summary>Where a dragged clip band would land.</summary>
    private void DrawClipDrop(DrawingContext dc, double height, Func<double, double> x)
    {
        if (!_draggingClip || _clipTarget < 0) return;

        var cursor = 0d;
        for (var index = 0; index < Clips.Count; index++)
        {
            if (index == _clipTarget)
            {
                var px = Math.Round(x(cursor)) + 0.5;
                var accent = TryBrush("Accent", Colors.Orange);
                dc.DrawRectangle(null, new Pen(accent, 2), new Rect(1, ClipTop, Math.Max(2, ActualWidth - 2), ClipBandHeight));
                dc.DrawLine(new Pen(accent, 2), new Point(px, ClipTop - 4), new Point(px, height - 4));
                return;
            }

            cursor += Clips[index].Duration;
        }
    }

    private void DrawRuler(DrawingContext dc, double width, double span, Func<double, double> x)
    {
        var step = ChooseStep(span, width);
        var start = Math.Floor(ViewStart / step) * step;

        for (var t = start; t <= ViewEnd + step; t += step)
        {
            var px = x(t);
            if (px < -60 || px > width + 60) continue;

            dc.DrawLine(TickPen, new Point(px, RulerTop + RulerHeight - 5), new Point(px, RulerTop + RulerHeight));
            dc.DrawText(Label(Clock(t), 10.5, RulerBrush), new Point(px + 4, RulerTop + 4));
        }

        dc.DrawLine(BandPen, new Point(0, RulerTop + RulerHeight - 0.5), new Point(width, RulerTop + RulerHeight - 0.5));
    }

    private void DrawClips(DrawingContext dc, Func<double, double> x)
    {
        var cursor = 0d;
        var index = 0;

        foreach (var media in Clips)
        {
            var start = x(cursor);
            var end = x(cursor + media.Duration);
            cursor += media.Duration;

            var rect = new Rect(start, ClipTop, Math.Max(2, end - start), ClipBandHeight);
            dc.DrawRectangle(index % 2 == 0 ? ClipBand : ClipBandAlt, null, rect);
            dc.DrawRectangle(null, BandPen, rect);

            if (end - start > 60)
            {
                var name = media.Name;
                var text = Label(name, 10.5, RulerBrush);
                text.MaxTextWidth = Math.Max(20, end - start - 12);
                text.MaxLineCount = 1;
                text.Trimming = TextTrimming.CharacterEllipsis;
                dc.DrawText(text, new Point(start + 6, ClipTop + 4));
            }

            index++;
        }
    }

    /// <summary>
    /// Small ticks along the bottom of the clip band mark the video keyframes:
    /// a lossless cut can only begin on one of them, so they show where a cut
    /// can land before it is made. The Electron canvas draws the same ticks.
    /// </summary>
    private void DrawKeyframes(DrawingContext dc, double width)
    {
        if (Keyframes.Count == 0) return;

        var bottom = ClipTop + ClipBandHeight - 1;
        foreach (var time in Keyframes)
        {
            var px = Math.Round(TimeToX(time)) + 0.5;
            if (px < 0 || px > width) continue;
            dc.DrawLine(KeyPen, new Point(px, bottom - 5), new Point(px, bottom));
        }
    }

    private void DrawSegments(DrawingContext dc, double width, Func<double, double> x)
    {
        var top = FragmentTop;
        const double height = FragmentHeight;
        // Kept fragments wear the interface accent, so the timeline reads in the
        // same colour as the rest of the app and follows a change of accent.
        var keptFill = KeptFill();
        var keptPen = KeptBorder();

        foreach (var segment in Segments)
        {
            var left = x(segment.Start);
            var right = x(segment.End);
            if (right < -4 || left > width + 4) continue;

            var rect = new Rect(left, top, Math.Max(1.5, right - left), height);

            if (segment.Enabled)
            {
                dc.DrawRectangle(keptFill, null, rect);
                dc.DrawRectangle(null, keptPen, rect);
            }
            else
            {
                dc.DrawRectangle(CutBrush, null, rect);
                dc.DrawRectangle(Hatch, null, rect);
                dc.DrawRectangle(null, CutPen, rect);
            }

            if (segment.Id == SelectedId)
            {
                var accent = TryBrush("Accent", Colors.Orange);
                dc.DrawRectangle(null, new Pen(accent, 1.6), new Rect(rect.X + 0.5, rect.Y + 0.5, rect.Width - 1, rect.Height - 1));
            }

            if (right - left > 46)
            {
                var label = segment.Label.Length > 0
                    ? segment.Label
                    : segment.Enabled ? $"Kept · {Clock(segment.End - segment.Start)}" : "Cut out";
                var text = Label(label, 10.5, segment.Enabled ? Brushes.White : RulerBrush);
                text.MaxTextWidth = right - left - 10;
                text.MaxLineCount = 1;
                text.Trimming = TextTrimming.CharacterEllipsis;
                dc.DrawText(text, new Point(left + 5, top + 4));
            }
        }
    }

    /// <summary>
    /// Every internal fragment boundary is a marker, painted over the fragments
    /// the way the Electron canvas draws them: a blue rule with a small pennant.
    /// </summary>
    private void DrawMarkers(DrawingContext dc, double width)
    {
        var top = FragmentTop;
        var bottom = FragmentTop + FragmentHeight;

        for (var index = 0; index < Segments.Count - 1; index++)
        {
            var px = Math.Round(TimeToX(Segments[index].End)) + 0.5;
            if (px < -6 || px > width + 6) continue;

            var active = index == SelectedMarker;
            dc.DrawLine(active ? MarkerSelPen : MarkerPen, new Point(px, top - 5), new Point(px, bottom + 3));

            var pennant = new StreamGeometry();
            using (var ctx = pennant.Open())
            {
                ctx.BeginFigure(new Point(px - 4, top - 5), true, true);
                ctx.LineTo(new Point(px + 4, top - 5), true, false);
                ctx.LineTo(new Point(px, top + 2), true, false);
            }

            pennant.Freeze();
            dc.DrawGeometry(active ? Brushes.White : MarkerBrush, null, pennant);
        }
    }

    private void DrawPlayhead(DrawingContext dc, double height, double px)
    {
        if (px < -2 || px > ActualWidth + 2) return;

        var pen = new Pen(PlayheadBrush, 1);
        dc.DrawLine(pen, new Point(px, 0), new Point(px, height));

        var head = new StreamGeometry();
        using (var ctx = head.Open())
        {
            ctx.BeginFigure(new Point(px - 4, 0), true, true);
            ctx.LineTo(new Point(px + 4, 0), true, false);
            ctx.LineTo(new Point(px, 6), true, false);
        }

        head.Freeze();
        dc.DrawGeometry(PlayheadBrush, null, head);
    }

    // ---- interaction -------------------------------------------------------

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        Focus();
        if (Duration <= 0) return;

        var point = e.GetPosition(this);

        // Dragging the band of recordings reorders them, the same gesture the
        // Electron timeline takes: press a clip, drop it on another's place.
        if (point.Y >= ClipTop && point.Y <= ClipTop + ClipBandHeight && Clips.Count > 1)
        {
            _draggingClip = true;
            _clipFrom = ClipIndexAt(TimeAt(point.X));
            _clipTarget = ClipIndexAt(TimeAt(point.X));
            CaptureMouse();
            Refresh();
            e.Handled = true;
            return;
        }

        // Markers sit on the fragment edges, so they win the hit test: pressing
        // one selects it and drags the cut, which is the same boundary.
        if (TryHitMarker(point, out var markerIndex))
        {
            _draggingMarker = true;
            _dragMarker = markerIndex;
            SelectedMarker = markerIndex;
            MarkerPicked?.Invoke(markerIndex);
            CaptureMouse();
            return;
        }

        if (TryHitEdge(point, out var segment, out var isStart))
        {
            _draggingEdge = true;
            _edgeSegment = segment;
            _edgeIsStart = isStart;
            CaptureMouse();
            return;
        }

        if (TryHitSegment(point, out var picked))
        {
            SegmentPicked?.Invoke(picked.Id);
        }

        _dragging = true;
        CaptureMouse();
        SeekRequested?.Invoke(SnapTime(TimeAt(point.X), 0, Duration));
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (Duration <= 0) return;

        var point = e.GetPosition(this);

        if (_draggingClip)
        {
            _clipTarget = ClipIndexAt(TimeAt(point.X));
            Cursor = Cursors.Hand;
            Refresh();
            return;
        }

        if (_draggingMarker)
        {
            MarkerMoved?.Invoke(_dragMarker, TimeAt(point.X));
            return;
        }

        if (_draggingEdge && _edgeSegment is not null)
        {
            EdgeMoved?.Invoke(_edgeSegment.Id, _edgeIsStart, TimeAt(point.X));
            return;
        }

        if (_dragging)
        {
            SeekRequested?.Invoke(SnapTime(TimeAt(point.X), 0, Duration));
            return;
        }

        Cursor = TryHitMarker(point, out _) || TryHitEdge(point, out _, out _) ? Cursors.SizeWE : Cursors.Hand;
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);

        if (_draggingClip)
        {
            var from = _clipFrom;
            var target = _clipTarget;
            _draggingClip = false;
            _clipFrom = -1;
            _clipTarget = -1;
            ReleaseMouseCapture();
            Refresh();

            if (from >= 0 && from < Clips.Count && target >= 0 && target != from)
                ClipReordered?.Invoke(Clips[from].Path, target);
            return;
        }

        _dragging = false;
        _draggingEdge = false;
        _draggingMarker = false;
        _dragMarker = -1;
        _edgeSegment = null;
        ReleaseMouseCapture();
    }

    /// <summary>The recording whose stretch of the timeline holds <paramref name="time"/>.</summary>
    public int ClipIndexAt(double time)
    {
        var cursor = 0d;
        for (var index = 0; index < Clips.Count; index++)
        {
            cursor += Clips[index].Duration;
            if (time < cursor) return index;
        }

        return Math.Max(0, Clips.Count - 1);
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        base.OnMouseWheel(e);
        if (Duration <= 0) return;

        var live = Math.Max(0.001, ViewEnd - ViewStart);
        var room = Math.Max(0, Duration - live);
        var zoom = (Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Windows)) != 0;

        // Scrolling moves through the project and Ctrl zooms, the way App.tsx
        // binds the wheel; only a view with nowhere left to scroll zooms alone.
        if (!zoom && room > 1e-6)
        {
            var start = Math.Clamp(ViewStart - e.Delta * live / 400.0, 0, room);
            if (Math.Abs(start - ViewStart) > 1e-6) ViewChanged?.Invoke(start, start + live);
            e.Handled = true;
            return;
        }

        var anchor = TimeAt(e.GetPosition(this).X);
        var factor = e.Delta > 0 ? 0.77 : 1.3;
        var span = Math.Clamp(live * factor, 0.2, Math.Max(0.2, Duration));

        var leftShare = (anchor - ViewStart) / live;
        var shifted = anchor - span * leftShare;
        shifted = Math.Clamp(shifted, 0, Math.Max(0, Duration - span));

        ViewChanged?.Invoke(shifted, shifted + span);
        e.Handled = true;
    }

    private bool TryHitMarker(Point point, out int index)
    {
        index = -1;
        if (point.Y < FragmentTop - 10) return false;

        var best = 7d;
        for (var candidate = 0; candidate < Segments.Count - 1; candidate++)
        {
            var gap = Math.Abs(TimeToX(Segments[candidate].End) - point.X);
            if (gap < best) { best = gap; index = candidate; }
        }

        return index >= 0;
    }

    private bool TryHitEdge(Point point, out Segment segment, out bool isStart)
    {
        segment = null!;
        isStart = false;
        if (point.Y < FragmentTop) return false;

        const double tolerance = 4;
        foreach (var candidate in Segments)
        {
            var left = TimeToX(candidate.Start);
            var right = TimeToX(candidate.End);

            if (Math.Abs(point.X - left) <= tolerance) { segment = candidate; isStart = true; return true; }
            if (Math.Abs(point.X - right) <= tolerance) { segment = candidate; isStart = false; return true; }
        }

        return false;
    }

    private bool TryHitSegment(Point point, out Segment segment)
    {
        segment = null!;
        if (point.Y < FragmentTop) return false;

        var time = TimeAt(point.X);
        foreach (var candidate in Segments)
        {
            if (time >= candidate.Start && time <= candidate.End) { segment = candidate; return true; }
        }

        return false;
    }

    /// <summary>
    /// <paramref name="time"/> pulled onto the playhead, a fragment edge or a
    /// keyframe when one is within nine pixels of the pointer. Callers pass the
    /// range the drag may move inside, so a snapped value is never out of bounds.
    /// </summary>
    public double SnapTime(double time, double minimum, double maximum)
    {
        var value = Math.Clamp(time, minimum, Math.Max(minimum, maximum));
        if (!SnapEnabled || ActualWidth <= 0) return value;

        var span = Math.Max(0.001, ViewEnd - ViewStart);
        var tolerance = Snap.Pixels / Math.Max(1, ActualWidth) * span;

        var candidates = new List<double>(Segments.Count * 2 + 2) { Position };
        foreach (var segment in Segments)
        {
            candidates.Add(segment.Start);
            candidates.Add(segment.End);
        }

        if (Keyframes.Count > 0 && Snap.Nearest(Keyframes, value, tolerance) is { } keyframe)
            candidates.Add(keyframe);

        return Snap.Time(value, minimum, maximum, tolerance, candidates);
    }

    public double TimeAt(double x)
    {
        var span = Math.Max(0.001, ViewEnd - ViewStart);
        return Math.Clamp(ViewStart + x / Math.Max(1, ActualWidth) * span, 0, Duration);
    }

    private double TimeToX(double time)
    {
        var span = Math.Max(0.001, ViewEnd - ViewStart);
        return (time - ViewStart) / span * ActualWidth;
    }

    // ---- helpers -----------------------------------------------------------

    public void Refresh()
    {
        _version++;
        InvalidateVisual();
    }

    /// <summary>The playhead moved: paint it again, leave the layers under it alone.</summary>
    public void SetPosition(double time)
    {
        if (Position.Equals(time)) return;
        Position = time;
        InvalidateVisual();
    }

    private static double ChooseStep(double visibleSeconds, double width)
    {
        var targetTicks = Math.Max(3, width / 110);
        var raw = visibleSeconds / targetTicks;
        double[] steps = { 0.1, 0.25, 0.5, 1, 2, 5, 10, 15, 30, 60, 120, 300, 600, 900, 1800, 3600 };
        foreach (var step in steps)
        {
            if (step >= raw) return step;
        }

        return 3600;
    }

    public static string Clock(double seconds)
    {
        var total = (int)Math.Max(0, Math.Round(seconds));
        var h = total / 3600;
        var m = (total % 3600) / 60;
        var s = total % 60;
        return h > 0
            ? string.Format(CultureInfo.InvariantCulture, "{0}:{1:00}:{2:00}", h, m, s)
            : string.Format(CultureInfo.InvariantCulture, "{0}:{1:00}", m, s);
    }

    private static FormattedText Label(string text, double size, Brush brush) =>
        new(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, Face, size, brush, Dpi);

    private static double Dpi =>
        Application.Current?.MainWindow is { } window ? VisualTreeHelper.GetDpi(window).PixelsPerDip : 1.0;

    private static Brush TryBrush(string key, Color fallback) =>
        Application.Current?.TryFindResource(key) as Brush ?? new SolidColorBrush(fallback);

    private static Color AccentColor()
    {
        if (Application.Current?.TryFindResource("Accent") is SolidColorBrush { Color: var accent } && accent.A > 0)
            return accent;
        return Color.FromRgb(0xF0, 0xA3, 0x3C);
    }

    private static Brush KeptFill()
    {
        var accent = AccentColor();
        return new SolidColorBrush(Color.FromArgb(0x45, accent.R, accent.G, accent.B));
    }

    private static Pen KeptBorder()
    {
        var accent = AccentColor();
        return new Pen(new SolidColorBrush(Color.FromArgb(0xB3, accent.R, accent.G, accent.B)), 1);
    }

    private static DrawingBrush BuildHatch()
    {
        var group = new DrawingGroup();
        using (var ctx = group.Open())
        {
            var pen = new Pen(new SolidColorBrush(Color.FromArgb(0x30, 0x98, 0xA0, 0xAC)), 1);
            for (var i = -8; i < 16; i += 2)
            {
                ctx.DrawLine(pen, new Point(i, 8), new Point(i + 8, 0));
            }
        }

        group.Freeze();

        var brush = new DrawingBrush(group)
        {
            TileMode = TileMode.Tile,
            Viewport = new Rect(0, 0, 8, 8),
            ViewportUnits = BrushMappingMode.Absolute,
            Stretch = Stretch.None,
        };

        brush.Freeze();
        return brush;
    }
}
