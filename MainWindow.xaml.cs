using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Rectangle = System.Windows.Shapes.Rectangle;
using CrossCut.Controls;
using CrossCut.Core;
using CrossCut.Dialogs;

namespace CrossCut;

public partial class MainWindow : Window
{
    private readonly DispatcherTimer _ticker = new() { Interval = TimeSpan.FromMilliseconds(80) };
    private readonly Stack<List<Segment>> _undo = new();
    private readonly Stack<List<Segment>> _redo = new();
    private readonly JobQueue _queue = JobQueue.Shared;
    private readonly Preset _preset;
    private readonly List<ProjectDoc> _projects = new();
    private readonly HashSet<string> _projectPicks = new(StringComparer.Ordinal);
    private readonly DispatcherTimer _cutlistTimer = new() { Interval = TimeSpan.FromMilliseconds(700) };
    private readonly DispatcherTimer _toastTimer = new() { Interval = TimeSpan.FromSeconds(3.2) };
    // A seek leaves both players reporting the position they were at before it,
    // so the pulled-out track is kept still until they have caught up. It also
    // reports Position in steps, which can read a tenth or two stale while the
    // picture is fine; putting the track back for that replays the syllable that
    // was just heard, which is why a word could come out two or three times.
    private const double AudioSyncSlack = 0.4;
    private const double AudioSyncGraceMs = 700;
    private long _seekMark;
    private int _audioSyncStrikes;
    // Jumps asked for since the frame last gave one to the players, and the time
    // the picture was last asked for. Until the frame pipe delivers a frame at
    // that time, the playhead and the sound are held on the ask instead of on a
    // frame that is still the old one.
    private bool _seekQueued;
    private double _seekPending = double.NaN;
    private double _pictureSeek = double.NaN;
    // Every jump costs both players a decoder flush, and a drag can ask for a
    // hundred a second; they are handed over at this spacing, newest first.
    private const int SeekSpacingMs = 110;
    private long _seekAppliedAt;
    private readonly DispatcherTimer _seekTimer = new() { Interval = TimeSpan.FromMilliseconds(SeekSpacingMs) };
    // The picture is decoded by FFmpeg rather than MediaElement: see PreviewVideo.
    private readonly PreviewVideo _video = new();
    // View changes come in bursts (a zoom, a drag); the strip and waveform read
    // once the view has settled instead of for every step.
    private readonly DispatcherTimer _timelineTimer = new() { Interval = TimeSpan.FromMilliseconds(240) };
    private readonly List<MediaInfo> _medias = new();
    // A built whole-file waveform, held so drawing the rail does not read the
    // cache file on every tick; keyed by the recording, its length and the track.
    private float[]? _overview;
    private string _overviewKey = "";
    private string _waveJobMark = "";
    // The spans App.tsx switches the waveform on: an overview is drawn past 150 s,
    // and a long view offers to build one only past 1800 s.
    private const double OverviewSpan = 150;
    private const double MaxWaveSpan = 1800;
    private static readonly double[] Rates = { 0.25, 0.5, 0.75, 1, 1.25, 1.5, 2, 2.5, 3 };
    private ExportConfig _export = new();

    private MediaInfo? _media;
    private ProjectDoc? _project;
    private bool _suppressVolume;
    private Segment? _selected;
    private string _tab = "cuts";
    private double _position;
    private bool _playing;
    private double _queueRowHeight;
    private double _queueWheelDelta;
    private int _clipIndex;
    private bool _uiReady;
    private bool _applyingConfig;
    // The rail is being dragged: the playhead moves, the picture waits.
    private bool _holdSeek;
    private bool _cinema;
    private WindowState _cinemaState;
    private CancellationTokenSource? _audioCts;
    private string _audioKey = "";
    private string? _audioFile;
    private double _audioStart;
    private double _audioSpan;
    private bool _altReady;
    private bool _altPlaying;
    // A window that has just been opened starts at its first frame; its seek is
    // held until the player reports the right position.
    private bool _audioLandPending;
    // A window boundary used to fall silent while the next file was opened on
    // the player that was already sounding. The next window is now opened on the
    // spare player well before this one ends and the two hand over at the
    // boundary, so the sound never stops. Windows are a minute long, so a jump
    // into a stretch that is not cached lands in a fraction of a second.
    private const int AudioPreloadLead = 15;
    private bool _audioOnB;
    private Uri? _audioUri;
    private Uri? _audioNextUri;
    private string _audioNextKey = "";
    private string _audioNextTried = "";
    private string? _audioNextFile;
    private double _audioNextStart;
    private double _audioNextSpan;
    private bool _audioNextReady;
    private CancellationTokenSource? _audioNextCts;
    private CancellationTokenSource? _timelineCts;
    private int _selectedMarker = -1;
    private bool _allowClose;
    private string _highlightLayout = "fit";
    private readonly HashSet<string> _highlightSelected = new(StringComparer.Ordinal);
    private string _highlightRenderKey = "";
    private string _highlightResultKey = "";
    private QueueJob? _highlightJob;
    private static readonly Dictionary<string, BitmapImage> ThumbBitmaps = new(StringComparer.Ordinal);
    private readonly List<string> _convertFiles = new();
    private readonly List<string> _joinFiles = new();
    private string _analyzeKind = "silence";
    private QueueJob? _analyzeJob;
    private SyncComparison? _syncComparison;
    private string _syncMode = "copy";
    private bool _startMaximized;
    // Video keyframes by recording and stretch, so panning back over a window
    // does not probe it again.
    private readonly Dictionary<string, List<double>> _keyframes = new(StringComparer.OrdinalIgnoreCase);
    private CancellationTokenSource? _keyframeCts;
    private string _keyframeKey = "";

    /// <summary>One entry of a fragment's audio picker.</summary>
    private sealed class AudioChoice
    {
        public string Value { get; init; } = "";
        public string Label { get; init; } = "";
        public override string ToString() => Label;
    }

    public MainWindow()
    {
        _preset = Presets.Get("h264-mp4");
        InitializeComponent();

        MinWidth = WindowPlacement.MinWidth;
        MinHeight = WindowPlacement.MinHeight;

        try
        {
            Icon = BitmapFrame.Create(new Uri("pack://application:,,,/Assets/icon.png"));
        }
        catch
        {
            // A missing icon resource is not worth failing a launch over.
        }

        // The remembered rectangle is clamped onto a display that still exists.
        var placement = WindowPlacement.Load();
        if (placement is not null)
        {
            var bounds = WindowPlacement.Fit(placement);
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = bounds.X;
            Top = bounds.Y;
            Width = bounds.Width;
            Height = bounds.Height;
            _startMaximized = placement.Maximized;
        }

        Timeline.SeekRequested += OnTimelineSeek;
        Timeline.ViewChanged += OnTimelineViewChanged;
        Timeline.SegmentPicked += OnSegmentPicked;
        Timeline.EdgeMoved += OnEdgeMoved;
        Timeline.MarkerPicked += OnMarkerPicked;
        Timeline.MarkerMoved += OnMarkerMoved;
        Timeline.ClipReordered += OnClipReordered;

        ViewRail.SeekRequested += OnRailSeek;
        ViewRail.ViewChanged += OnTimelineViewChanged;
        ViewRail.ScrubStarted += () => _holdSeek = true;
        ViewRail.ScrubEnded += () =>
        {
            _holdSeek = false;
            SeekTo(_position);
        };

        // The caption's maximise button becomes Restore while the window is
        // maximised, the way WindowControls in App.tsx swaps its glyph.
        StateChanged += (_, _) => UpdateMaximiseGlyph();
        UpdateMaximiseGlyph();

        _ticker.Tick += OnTick;
        _seekTimer.Tick += (_, _) =>
        {
            _seekTimer.Stop();
            ScheduleSeek();
        };
        _seekMark = Environment.TickCount64;
        _cutlistTimer.Tick += OnCutlistTimer;
        _timelineTimer.Tick += (_, _) =>
        {
            _timelineTimer.Stop();
            // Keyframes are only used for snapping and the marker strip, neither
            // of which is touched while the picture plays; they are read on pause.
            if (!_playing) _ = LoadKeyframesAsync();
            _ = RefreshTimelineMediaAsync();
        };
        _toastTimer.Tick += (_, _) =>
        {
            _toastTimer.Stop();
            ToastHost.Visibility = Visibility.Collapsed;
        };
        FooterLabel.TextSet += ShowToast;

        Loaded += async (_, _) =>
        {
            if (_startMaximized) WindowState = WindowState.Maximized;
            Settings.Load();
            Settings.ApplyAccent(Settings.Current.Accent);
            SetupTransport();
            SetupExportUi();
            SetupQueue();
            SetupProjects();
            SetupToolsPanels();
            UpdateChrome();
            await EnsureToolsAsync();
            ConvertPreset.RefreshHardware();
            JoinPreset.RefreshHardware();
            if (Settings.Current.ReopenLastProject) await ReopenLastProjectAsync();
            if (!Settings.Current.SeenTour) ShowShortcuts(firstRun: true);
        };

        // The picture arrives from FFmpeg; a failed decode is said in the
        // status line rather than leaving a black stage unexplained.
        _video.Ended += OnMediaEnded;
        _video.Opened += OnPreviewOpened;
        _video.Failed += message => FooterLabel.Status = message;

        // A released frame is painted on the stage as soon as the compositor
        // draws again, so a jump shows the new picture without the transport
        // tick's eighty-millisecond step.
        CompositionTarget.Rendering += OnCompositorTick;

        // Each pulled-out window is handed over to the other player when the one
        // sounding reaches its end, which is why both are wired here.
        AltAudio.MediaOpened += (_, _) => OnAudioOpened(AltAudio);
        AltAudioB.MediaOpened += (_, _) => OnAudioOpened(AltAudioB);
        AltAudio.MediaFailed += (_, _) => OnAudioFailed(AltAudio);
        AltAudioB.MediaFailed += (_, _) => OnAudioFailed(AltAudioB);

    }

    // ---- window chrome -------------------------------------------------------

    private const int WmGetMinMaxInfo = 0x0024;
    private const uint MonitorDefaultToNearest = 2;

    /// <summary>
    /// A borderless window is a popup, and Windows maximises a popup to the
    /// whole monitor — under the taskbar. WindowChrome does not correct that,
    /// so the maximise rectangle is pinned to the monitor's work area here.
    /// </summary>
    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        if (PresentationSource.FromVisual(this) is HwndSource source) source.AddHook(WindowProcedure);
    }

    private static IntPtr WindowProcedure(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message != WmGetMinMaxInfo) return IntPtr.Zero;

        var monitor = MonitorFromWindow(hwnd, MonitorDefaultToNearest);
        var details = new MonitorDetails { Size = Marshal.SizeOf<MonitorDetails>() };
        if (monitor == IntPtr.Zero || !GetMonitorInfo(monitor, ref details)) return IntPtr.Zero;

        var info = Marshal.PtrToStructure<MinMaxInfo>(lParam);
        info.MaxPosition.X = details.Work.Left - details.Monitor.Left;
        info.MaxPosition.Y = details.Work.Top - details.Monitor.Top;
        info.MaxSize.X = details.Work.Right - details.Work.Left;
        info.MaxSize.Y = details.Work.Bottom - details.Work.Top;
        Marshal.StructureToPtr(info, lParam, false);
        handled = true;
        return IntPtr.Zero;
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
    private struct MonitorDetails
    {
        public int Size;
        public NativeRect Monitor;
        public NativeRect Work;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MinMaxInfo
    {
        public NativePoint Reserved;
        public NativePoint MaxSize;
        public NativePoint MaxPosition;
        public NativePoint MinTrackSize;
        public NativePoint MaxTrackSize;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorDetails info);

    // ---- start-up ----------------------------------------------------------

    private async Task EnsureToolsAsync()
    {
        ToolsLabel.Text = "Checking FFmpeg…";
        try
        {
            RefreshToolChrome(await Ffmpeg.LocateAsync(Settings.Current.FfmpegDir));
        }
        catch (Exception ex)
        {
            ToolsLabel.Text = "FFmpeg check failed";
            FooterLabel.Status = ex.Message;
        }
    }

    /// <summary>The FFmpeg badge and footer line, fed by any tool report.</summary>
    private void RefreshToolChrome(ToolReport report)
    {
        ToolsLabel.Text = report.Ok
            ? $"FFmpeg {report.Version.Split('-')[0]}"
            : "FFmpeg missing";
        ToolsDot.Fill = report.Ok ? (Brush)FindResource("Ok") : (Brush)FindResource("Err");
        ToolsLabel.Foreground = report.Ok ? (Brush)FindResource("Dim") : (Brush)FindResource("Err");
        FooterLabel.Status = report.Ok ? $"Ready · {report.Ffmpeg}" : "FFmpeg is missing";
    }

    // ---- opening media -----------------------------------------------------

    private async void OnOpenMedia(object sender, RoutedEventArgs e)
    {
        var dialog = Pickers.Media("Open video or audio", Settings.Current.LastDir, multiple: true);
        if (dialog.ShowDialog(this) != true) return;
        await OpenFilesAsync(dialog.FileNames);
    }

    private Task OpenPathAsync(string path) => OpenFilesAsync(new[] { path });

    /// <summary>
    /// Adds recordings to the end of the timeline, the way the Electron build's
    /// openFiles does: a file already on the timeline is not added twice, a file
    /// that cannot be read is reported and skipped, and the first file of an
    /// empty project starts the project. Everything else is appended in order,
    /// with the cuts extended over the new material.
    /// </summary>
    private async Task OpenFilesAsync(IReadOnlyList<string> paths)
    {
        if (paths.Count == 0) return;

        try
        {
            if (!Ffmpeg.Ready) await EnsureToolsAsync();
            if (!Ffmpeg.Ready)
            {
                MessageBox.Show(this, "FFmpeg is not set up yet.", "CrossCut", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            var known = _project?.Clips.Select(c => c.Path).ToList() ?? new List<string>();
            var added = new List<MediaInfo>();
            var alreadyThere = new List<string>();
            var failed = new List<string>();

            foreach (var path in paths)
            {
                if (string.IsNullOrWhiteSpace(path)) continue;

                var duplicate = known.FirstOrDefault(p => SamePath(p, path));
                if (duplicate is not null)
                {
                    alreadyThere.Add(duplicate);
                    continue;
                }

                try
                {
                    FooterLabel.Status = $"Reading {Path.GetFileName(path)}…";
                    var info = await Probe.ReadAsync(path);
                    if (!(info.Duration > 0))
                        throw new InvalidDataException(info.IsImage
                            ? "a still picture has no length to cut"
                            : "this file has no duration");

                    added.Add(info);
                    known.Add(path);
                }
                catch (Exception ex)
                {
                    failed.Add($"{Path.GetFileName(path)}: {ex.Message}");
                }
            }

            if (added.Count == 0)
            {
                if (failed.Count > 0)
                {
                    FooterLabel.Status = $"Could not open {failed[0]}";
                }
                else if (alreadyThere.Count > 0)
                {
                    // Already on the timeline: go to where it starts instead of
                    // putting the same recording on twice.
                    var index = IndexOfClip(alreadyThere[0]);
                    if (index >= 0) SeekTo(ClipStart(index));
                    FooterLabel.Status = $"{Path.GetFileName(alreadyThere[0])} is already on the timeline";
                }

                return;
            }

            var wasEmpty = _project is null || _project.Clips.Count == 0;
            ProjectDoc project;

            if (wasEmpty)
            {
                var first = added[0];
                _media = first;
                project = new ProjectDoc
                {
                    Name = Path.GetFileNameWithoutExtension(first.Path),
                    Source = first.Path,
                    Duration = first.Duration,
                    AudioTracks = first.AudioTracks,
                    CreatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                };
                _project = project;

                foreach (var info in added)
                    project.Clips.Add(new ClipRef { Path = info.Path, Offset = 0, Duration = info.Duration });

                var duration = added.Sum(i => i.Duration);
                project.Duration = duration;
                project.Segments = Project.Normalize(
                    new[] { new Segment { Start = 0, End = duration, Enabled = true } },
                    duration);

                _medias.Clear();
                _medias.AddRange(added);

                _undo.Clear();
                _redo.Clear();
                _selected = null;
                _selectedMarker = -1;
                _clipIndex = 0;
                _position = 0;

                EmptyHint.Visibility = Visibility.Collapsed;
                OpenVideo(first.Path, 0);
                RefreshPreviewAudio();

                Timeline.ViewStart = 0;
                var span = Math.Min(duration, 60);
                Timeline.ViewEnd = Math.Max(0.5, span);
                ScheduleTimelineMedia();

                ProjectNameBox.Text = project.Name;
            }
            else
            {
                project = _project!;

                foreach (var info in added)
                {
                    project.Clips.Add(new ClipRef { Path = info.Path, Offset = 0, Duration = info.Duration });
                    _medias.Add(info);
                }

                project.Duration = project.Clips.Sum(c => c.Duration);
                project.Segments = Project.Append(project.Segments, project.Duration);
                _selected = null;
                _selectedMarker = -1;

                // The playhead lands where the first new recording begins.
                LoadClip(IndexOfClip(added[0].Path), play: false);
            }

            Settings.Current.LastDir = Path.GetDirectoryName(added[0].Path) ?? Settings.Current.LastDir;
            Settings.Save();

            Timeline.Clips = _medias;
            Timeline.Segments = project.Segments;
            Timeline.Duration = project.Duration;
            Timeline.Position = _position;
            Timeline.SelectedId = null;
            Timeline.SelectedMarker = -1;
            Timeline.Refresh();

            _ = LoadKeyframesAsync();

            // The export's audio menu follows the tracks these recordings play,
            // so opening a new file never leaves the old file's track selected.
            RefreshAudioOptions();
            FollowTimelineAudio();
            UpdateInfo();
            UpdateTimeLabel();
            RenderClips();
            RenderFragments();
            UpdateRail();
            UpdateChrome();
            RefreshProjects();
            RefreshProjectBox();
            ScheduleCutlistSave();
            RenderHighlights();
            RenderAnalyze();
            RenderSyncFiles();

            FooterLabel.Status = failed.Count > 0
                ? $"Could not open {failed[0]}"
                : added.Count == 1
                    ? added[0].Summary
                    : $"Added {added.Count} recordings · keeps {TimelineControl.Clock(project.KeptDuration)}";

            // Every way in lands on the cut list: opening a recording is the
            // start of cutting it, never a reason to show the project library.
            SwitchTab("cuts");
        }
        catch (Exception ex)
        {
            FooterLabel.Status = "Could not open that file";
            MessageBox.Show(this, ex.Message, "CrossCut could not open it", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private static bool SamePath(string a, string b)
    {
        try
        {
            return string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
        }
    }

    private int IndexOfClip(string path)
    {
        if (_project is null) return -1;
        for (var i = 0; i < _project.Clips.Count; i++)
        {
            if (SamePath(_project.Clips[i].Path, path)) return i;
        }

        return -1;
    }

    private void UpdateInfo()
    {
        if (_media is null || _project is null)
        {
            FragmentSummary.Text = "0 fragments · 0 markers · keeps 00:00:00:00 of 00:00:00:00";
            RailFoot.Text = "0 kept fragments across 0 clips · 0:00";
            KeepsLabel.Text = "keeps 00:00:00:00";
            StatusLabel.Text = "";
            BrandProject.Text = "";
            OpenExternalButton.Visibility = Visibility.Collapsed;
            RenderFragments();
            RenderClips();
            UpdateMarkerButtons();
            RefreshTimelineShell();
            RefreshExport();
            return;
        }

        var kept = _project.KeptDuration;
        var fragments = _project.Segments.Count;
        var markers = Math.Max(0, _project.Segments.Count - 1);
        FragmentSummary.Text =
            $"{fragments} fragment{(fragments == 1 ? "" : "s")} · " +
            $"{markers} marker{(markers == 1 ? "" : "s")} · " +
            $"keeps {Timecode.Format(kept, Fps)} of {Timecode.Format(_project.Duration, Fps)}";

        var keptFragments = _project.Segments.Count(s => s.Enabled);
        RailFoot.Text =
            $"{keptFragments} kept fragment{(keptFragments == 1 ? "" : "s")} across " +
            $"{_project.Clips.Count} clip{(_project.Clips.Count == 1 ? "" : "s")} · " +
            Timecode.Short(_project.Duration);

        KeepsLabel.Text = $"keeps {Timecode.Format(kept, Fps)}";
        StatusLabel.Text = _media.Video is { } video
            ? $"{video.Codec.ToUpperInvariant()} · {video.Fps:0.00} fps"
            : _media.Summary;
        BrandProject.Text = _project.Name;
        OpenExternalButton.Visibility = Visibility.Visible;

        RenderFragments();
        RenderClips();
        UpdateMarkerButtons();
        RefreshTimelineShell();
        RefreshExport();
    }

    /// <summary>
    /// Without a recording the timeline is one placeholder box, exactly like the
    /// Electron build: no ruler, rail or zoom row until a clip is open.
    /// </summary>
    private void RefreshTimelineShell()
    {
        var empty = _media is null;
        TimelineEmpty.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        TimelineBody.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
        TimelineBar.Height = empty ? 190 : double.NaN;
    }

    // ---- playback ----------------------------------------------------------

    private void OnPlay(object sender, RoutedEventArgs e) => TogglePlay();

    private void OnPreviewClick(object sender, MouseButtonEventArgs e) => TogglePlay();

    /// <summary>Swaps the play triangle for the pause bars without retemplating.</summary>
    private void SetPlayGlyph(bool playing)
    {
        PlayGlyph.Visibility = playing ? Visibility.Collapsed : Visibility.Visible;
        PauseGlyph.Visibility = playing ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>
    /// The stage's "open in player" link: hands the recording to whatever the
    /// system has registered for its extension, the way the Electron link does.
    /// </summary>
    private void OnOpenInPlayer(object sender, RoutedEventArgs e)
    {
        var path = _project?.Clips.ElementAtOrDefault(_clipIndex)?.Path ?? _media?.Path;
        if (string.IsNullOrEmpty(path) || !File.Exists(path)) return;

        try
        {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch
        {
            // Nothing on this machine opens that file type.
        }
    }

    private void TogglePlay()
    {
        if (_project is null) return;

        if (_playing)
        {
            Pause();
        }
        else
        {
            _playing = true;
            SetPlayGlyph(true);
            MarkSeek();

            // The pipe parks on the frame it stopped at, so a plain resume picks
            // up from the picture already on screen. A playhead moved while
            // paused is the only case that needs a new pipe.
            var local = Math.Max(0, _position - ClipStart(_clipIndex));
            // A jump still pending from a paused scrub must not outlive the resume.
            _pictureSeek = double.NaN;
            _video.Seek(local);
            _video.Play();
            _ticker.Start();

            if (_altReady && _audioFile is not null)
            {
                try
                {
                    // The pulled-out track is landed before it starts, or it
                    // picks up wherever it was paused and repeats that tail.
                    var target = Math.Max(0, local - _audioStart);
                    if (Math.Abs(LiveAudio.Position.TotalSeconds - target) > 0.05)
                        LiveAudio.Position = TimeSpan.FromSeconds(target);
                    LiveAudio.Play();
                    _altPlaying = true;
                }
                catch
                {
                    // The file is still opening; the next tick starts it.
                }
            }
        }
    }

    private void Pause()
    {
        _playing = false;
        SetPlayGlyph(false);
        _ticker.Stop();
        _video.Pause();

        // The read that was thinned out while the picture played is redone now
        // that the disk and the CPU are free again.
        ScheduleTimelineMedia();
        if (_altPlaying)
        {
            try
            {
                LiveAudio.Pause();
            }
            catch
            {
                // Nothing to pause.
            }

            _altPlaying = false;
        }
    }

    private void OnTick(object? sender, EventArgs e)
    {
        if (!_playing || _project is null) return;

        // The picture's own clock: it jumps to a target the moment a jump is
        // asked for and advances with the frame pipe, never backwards.
        var local = _video.Clock;

        var clip = _project.Clips.ElementAtOrDefault(_clipIndex);
        var clipStart = ClipStart(_clipIndex);

        if (clip is not null && clip.Duration > 0 && local >= clip.Duration - 0.05 && _clipIndex < _project.Clips.Count - 1)
        {
            LoadClip(_clipIndex + 1, play: true);
            return;
        }

        // A seek the picture has caught up with is no longer pending; one it has
        // not caught up with is let go of after a moment so a dropped seek cannot
        // pin the playhead. This is read from the picture alone: the audio is
        // landed first and would otherwise report the jump as already done.
        if (!double.IsNaN(_pictureSeek))
        {
            if (Math.Abs(local - _pictureSeek) < 0.25 ||
                Environment.TickCount64 - _seekMark > 1500)
                _pictureSeek = double.NaN;
        }

        if (double.IsNaN(_pictureSeek))
        {
            // When the chosen track is played beside the muted picture, that track
            // is what is heard, so the playhead rides it: the bar, the waveform and
            // the sound then agree. A read that wanders off the picture (the moment
            // a window is swapped for the next one) is ignored.
            if (_altPlaying && _altReady && _audioFile is not null)
            {
                // The heard track may run a little ahead of a picture that is
                // still landing a jump, and it is what the ear is following, so
                // the bar goes with it. The gate only catches a window swap.
                var heard = LiveAudio.Position.TotalSeconds + _audioStart;
                if (Math.Abs(heard - local) < 2.5) local = heard;
            }

            _position = clipStart + Math.Max(0, local);
        }

        // Bring the view along when the playhead reaches the right edge, the way
        // App.tsx scrolls it: land it 8% in from the left, keeping the span.
        var span = Timeline.ViewEnd - Timeline.ViewStart;
        if (span > 0.001 && (_position < Timeline.ViewStart || _position > Timeline.ViewEnd - span * 0.04))
        {
            var start = Math.Max(0, Math.Min(Math.Max(0, _project.Duration - span), _position - span * 0.08));
            if (Math.Abs(start - Timeline.ViewStart) > 0.0005)
                OnTimelineViewChanged(start, start + span);
        }

        // Only the playhead moved: the timeline's layers are kept from the last
        // time something under them changed, so this is not a full repaint.
        Timeline.SetPosition(_position);
        ViewRail.Position = _position;
        ViewRail.Refresh();
        UpdateTimeLabel();
        SyncPreviewAudio();

        // The pulled-out track is written a window at a time. The next window is
        // opened on the spare player well before this one ends and the two hand
        // over on the boundary; the old same-player reload stays as a fallback
        // for a spare that never opened.
        if (_audioFile is not null && _audioSpan > 0)
        {
            var windowEnd = _audioStart + _audioSpan;
            if (local >= windowEnd - 0.05)
            {
                // At the boundary the preloaded window takes over; if it never
                // opened, the next window is opened here instead of waiting. A
                // jump that has not loaded its own window yet can leave the
                // sounding window far behind the picture; swapping the stale
                // preload there would play the wrong minute, so only a boundary
                // that is actually being crossed hands over.
                if (local <= windowEnd + 0.5 && _audioNextReady && _audioNextFile is not null)
                    SwapAudioWindow(local);
                else
                    RefreshPreviewAudio();
            }
            else if (local >= windowEnd - AudioPreloadLead)
            {
                PrepareNextAudioWindow();
            }
        }

        if (_project.Duration > 0 && _position >= _project.Duration - 0.05) Pause();
    }

    private void OnMediaEnded()
    {
        if (_project is null || _clipIndex >= _project.Clips.Count - 1)
        {
            Pause();
            return;
        }

        LoadClip(_clipIndex + 1, play: _playing);
    }

    private void LoadClip(int index, bool play)
    {
        if (_project is null) return;
        var clip = _project.Clips.ElementAtOrDefault(index);
        if (clip is null) return;

        _clipIndex = index;
        _position = ClipStart(index);

        OpenVideo(clip.Path, 0);
        MarkSeek();

        if (play)
        {
            _video.Play();
            _playing = true;
            SetPlayGlyph(true);
            _ticker.Start();
        }
        else
        {
            Pause();
        }

        Timeline.Position = _position;
        Timeline.Refresh();
        UpdateTimeLabel();
        UpdateRail();
        RenderClips();
        ResetPreviewAudio();
        RefreshPreviewAudio();
    }

    private double ClipStart(int index)
    {
        if (_project is null) return 0;
        var total = 0d;
        for (var i = 0; i < index && i < _project.Clips.Count; i++) total += _project.Clips[i].Duration;
        return total;
    }

    /// <summary>
    /// Takes a jump. A drag asks for a new time on every mouse move it sees, and
    /// passing each one on to two players stalls them both, so only the newest
    /// target is handed over, once per frame, while the playhead and the readouts
    /// follow the pointer straight away.
    /// </summary>
    private void SeekTo(double time)
    {
        if (_project is null) return;

        _seekPending = Math.Clamp(time, 0, _project.Duration);
        _position = _seekPending;
        Timeline.SetPosition(_position);
        UpdateTimeLabel();
        UpdateRail();

        ScheduleSeek();
    }

    /// <summary>
    /// Hands a jump over now, or once the last one has settled. A jump the
    /// picture has not landed yet is still being read and decoded, and a second
    /// one queued behind it only makes both slower, so the newest target waits
    /// for it rather than piling up.
    /// </summary>
    private void ScheduleSeek()
    {
        if (_seekQueued || double.IsNaN(_seekPending)) return;

        // Every jump restarts the decoder, so a drag that asks for a hundred a
        // second is spaced out; only the newest target is ever handed over.
        var wait = _seekAppliedAt + SeekSpacingMs - Environment.TickCount64;
        if (wait <= 0)
        {
            _seekQueued = true;
            Dispatcher.BeginInvoke(DispatcherPriority.Render, new Action(ApplySeek));
        }
        else
        {
            Poll(wait);
        }

        void Poll(double milliseconds)
        {
            if (_seekTimer.IsEnabled) return;
            _seekTimer.Interval = TimeSpan.FromMilliseconds(Math.Max(1, milliseconds));
            _seekTimer.Start();
        }
    }

    /// <summary>The newest jump the frame settled on, handed to the players.</summary>
    private void ApplySeek()
    {
        _seekQueued = false;
        if (_project is null || double.IsNaN(_seekPending)) return;

        _seekAppliedAt = Environment.TickCount64;
        _position = _seekPending;
        _seekPending = double.NaN;

        var index = 0;
        var start = 0d;
        for (var i = 0; i < _project.Clips.Count; i++)
        {
            var clip = _project.Clips[i];
            if (_position >= start && _position < start + clip.Duration)
            {
                index = i;
                break;
            }

            index = i;
            start += clip.Duration;
        }

        var local = Math.Max(0, _position - ClipStart(index));
        _pictureSeek = local;
        MarkSeek();

        if (index != _clipIndex && _project.Clips.Count > 1)
        {
            _clipIndex = index;
            OpenVideo(_project.Clips[index].Path, local);
        }
        else
        {
            _video.Seek(local);
        }

        FollowPlayhead();
        SyncPreviewAudio(reset: true);
        RefreshPreviewAudio();
    }

    /// <summary>
    /// Brings the window the timeline is showing back over the playhead after a
    /// jump, so Start / End carry the bar and the rail along with them the way a
    /// rail drag does. Nothing moves while the playhead is already in view.
    /// </summary>
    private void FollowPlayhead()
    {
        if (_project is null) return;

        var span = Timeline.ViewEnd - Timeline.ViewStart;
        var room = Math.Max(0, _project.Duration - span);
        if (span <= 0.001 || room <= 0.0005) return;
        if (_position >= Timeline.ViewStart && _position <= Timeline.ViewEnd) return;

        var start = Math.Clamp(_position - span / 2, 0, room);
        if (Math.Abs(start - Timeline.ViewStart) < 0.0005) return;

        Timeline.ViewStart = start;
        Timeline.ViewEnd = start + span;
        Timeline.Refresh();
        ScheduleTimelineMedia();
    }

    private void OnTimelineSeek(double time) => SeekTo(time);

    /// <summary>
    /// A time on the overview rail. While the bar is held only the playhead and
    /// the readouts follow the pointer; the picture lands when it is let go.
    /// </summary>
    private void OnRailSeek(double time)
    {
        if (!_holdSeek)
        {
            SeekTo(time);
            return;
        }

        if (_project is null) return;
        _position = Math.Clamp(time, 0, _project.Duration);
        Timeline.SetPosition(_position);
        ViewRail.Position = _position;
        ViewRail.Refresh();
        UpdateTimeLabel();
    }

    private void OnTimelineViewChanged(double start, double end)
    {
        Timeline.ViewStart = start;
        Timeline.ViewEnd = end;
        Timeline.Refresh();
        UpdateRail();
        ScheduleTimelineMedia();
    }

    // ---- timeline pictures and sound --------------------------------------

    private void ScheduleTimelineMedia()
    {
        if (Timeline is null) return;
        _timelineTimer.Stop();
        // While the picture plays the read waits longer: extracting stills at the
        // same moment the media is streaming makes the player fight it for the
        // disk and the CPU, which is heard as a stutter. The strip catches up as
        // soon as playback stops.
        _timelineTimer.Interval = _playing
            ? TimeSpan.FromMilliseconds(900)
            : TimeSpan.FromMilliseconds(240);
        _timelineTimer.Start();
    }

    /// <summary>
    /// Reads the stills and the waveform for the window the timeline is showing.
    /// Every read lands in the cache, so panning back over a stretch is instant.
    /// </summary>
    private async Task RefreshTimelineMediaAsync()
    {
        var project = _project;
        if (project is null || project.Clips.Count == 0 || !(project.Duration > 0))
        {
            Timeline.Filmstrip = Array.Empty<FilmFrame>();
            Timeline.Waveform = null;
            Timeline.Refresh();
            return;
        }

        // Cancelled, not disposed: the read that was awaiting it may still be
        // unwinding and would throw on a disposed token source.
        _timelineCts?.Cancel();
        var cts = new CancellationTokenSource();
        _timelineCts = cts;

        var from = Math.Max(0, Math.Min(Timeline.ViewStart, project.Duration));
        var to = Math.Min(project.Duration, Math.Max(from + 0.01, Timeline.ViewEnd));
        var span = Math.Max(0.01, to - from);
        var width = Math.Max(240, Timeline.ActualWidth);

        try
        {
            // Every recording the window touches, with its local stretch.
            var parts = new List<(int index, ClipRef clip, MediaInfo? info, double projectStart, double localStart, double localEnd)>();
            var cursor = 0d;
            for (var i = 0; i < project.Clips.Count; i++)
            {
                var clip = project.Clips[i];
                var start = cursor;
                var end = cursor + clip.Duration;
                cursor = end;
                if (end <= from || start >= to) continue;

                var overlapStart = Math.Max(start, from);
                var overlapEnd = Math.Min(end, to);
                if (overlapEnd <= overlapStart) continue;

                var info = i < _medias.Count ? _medias[i] : null;
                parts.Add((i, clip, info, start, overlapStart - start, overlapEnd - start));
            }

            // ---- waveform, stitched over project time ----------------------
            // A built overview covers the whole recording, so a long view draws
            // it instead of decoding its window again.
            var overview = span > OverviewSpan ? Overview() : null;
            if (overview is not null)
            {
                Timeline.Waveform = new WaveWindow(0, project.Duration, overview);
            }
            else if (span > MaxWaveSpan)
            {
                // App.tsx leaves a window this wide flat and offers the whole-file
                // build instead: decoding hours of audio just to fill a few pixels
                // delays the picture and the sound the user is waiting for.
                Timeline.Waveform = null;
            }
            else
            {
                // The band is filled one short slice at a time, from the slice
                // under the playhead outward, so it appears as fast as it is
                // read and a seek never waits on decoding the whole window.
                // Each slice is cached against the recording, so coming back to
                // a stretch draws it at once — the way SolveigMM's band fills.
                var layout = new List<(ClipRef clip, int track, double projectStart, double localStart, double localEnd, int baseBucket, int buckets)>();
                var total = 0;
                foreach (var part in parts)
                {
                    var share = (part.localEnd - part.localStart) / span;
                    var buckets = Math.Max(48, Math.Min(4000, (int)Math.Round(share * 4000)));
                    layout.Add((part.clip, PreviewTrackPosition(part.info), part.projectStart,
                        part.localStart, part.localEnd, total, buckets));
                    total += buckets;
                }

                var peaks = new float[total];
                Timeline.Waveform = total > 0 ? new WaveWindow(from, to, peaks) : null;

                var slices = new List<(long slice, int part, double distance)>();
                for (var p = 0; p < layout.Count; p++)
                {
                    var part = layout[p];
                    var first = (long)Math.Floor(part.localStart / TimelineCache.SliceSeconds);
                    var last = (long)Math.Floor(Math.Max(part.localStart, part.localEnd - 0.001) / TimelineCache.SliceSeconds);
                    for (var s = first; s <= last; s++)
                    {
                        var centre = part.projectStart + s * TimelineCache.SliceSeconds + TimelineCache.SliceSeconds / 2;
                        slices.Add((s, p, Math.Abs(centre - _position)));
                    }
                }

                slices.Sort((left, right) => left.distance.CompareTo(right.distance));

                // An export owns the CPU and the disk while it runs. The band is
                // then only filled near the playhead, so the timeline still works
                // without taking the machine the export was promised.
                var budget = ExportBusy ? 8 : int.MaxValue;
                var radius = budget == int.MaxValue ? double.MaxValue : 180d;

                // Reads are cheap enough to land a few a second; the band is
                // only redrawn that often so the redraw never crowds the player.
                var drawnAt = Environment.TickCount64;
                foreach (var step in slices)
                {
                    if (cts.IsCancellationRequested) return;
                    if (step.distance > radius || budget-- <= 0) break;

                    var part = layout[step.part];
                    var piece = await TimelineCache.SliceAsync(part.clip.Path, part.track, step.slice, cts.Token);
                    if (piece is null) continue;

                    FillSlice(peaks, part.localStart, part.localEnd, part.baseBucket, part.buckets, step.slice, piece);

                    var now = Environment.TickCount64;
                    if (now - drawnAt >= 120)
                    {
                        drawnAt = now;
                        Timeline.Refresh();
                    }
                }
            }

            Timeline.Refresh();

            // ---- stills ----------------------------------------------------
            var frames = new List<FilmFrame>();
            foreach (var part in parts)
            {
                if (part.info?.Video is null) continue;

                var share = (part.localEnd - part.localStart) / span;
                // Four tiles are enough for a strip nobody is reading while the
                // picture plays; the full set is taken again on pause.
                var count = Math.Clamp((int)Math.Round(share * width / 130), 1,
                    _playing ? 4 : ExportBusy ? 3 : 12);
                // Frames are taken on a fixed grid inside the recording, not at
                // "one per cell of this view": a small pan then lands on frames
                // already on disk instead of extracting a fresh set every time.
                var grid = TimelineCache.Grid((part.localEnd - part.localStart) / count);

                for (var local = Math.Floor(part.localStart / grid) * grid; local < part.localEnd; local += grid)
                {
                    var time = local + grid / 2;
                    if (time < part.localStart || time >= part.localEnd) continue;
                    var image = await TimelineCache.FrameAsync(part.clip.Path, time, cts.Token);
                    if (cts.IsCancellationRequested) return;
                    if (image is not null) frames.Add(new FilmFrame(part.projectStart + time, image));
                }
            }

            frames.Sort((left, right) => left.Time.CompareTo(right.Time));
            Timeline.Filmstrip = frames;
            Timeline.Refresh();
        }
        catch (OperationCanceledException)
        {
            // The view moved again; the next read owns the strip.
        }
        catch (ObjectDisposedException)
        {
            // A read that was torn down under an older view.
        }
        catch (Exception ex)
        {
            FooterLabel.Status = $"Timeline preview failed: {ex.Message}";
        }
    }

    /// <summary>
    /// Copies one decoded slice into the bands of the recording it belongs to,
    /// resampling it onto the buckets of that recording's stretch of the view.
    /// Slices overlap buckets at their edges, so the taller peak is kept.
    /// </summary>
    private static void FillSlice(
        float[] peaks,
        double localStart,
        double localEnd,
        int baseBucket,
        int buckets,
        long slice,
        float[] piece)
    {
        if (buckets <= 0 || piece.Length == 0) return;

        var sliceStart = slice * TimelineCache.SliceSeconds;
        var from = Math.Max(sliceStart, localStart);
        var to = Math.Min(sliceStart + TimelineCache.SliceSeconds, localEnd);
        if (to <= from) return;

        var step = (localEnd - localStart) / buckets;
        if (step <= 0) return;

        var first = Math.Max(0, (int)Math.Floor((from - localStart) / step));
        var last = Math.Min(buckets, (int)Math.Ceiling((to - localStart) / step));

        for (var bucket = first; bucket < last; bucket++)
        {
            var at = localStart + bucket * step - sliceStart;
            var start = (int)Math.Clamp(at * TimelineCache.SliceRate, 0, piece.Length - 1);
            var end = (int)Math.Clamp((at + step) * TimelineCache.SliceRate, 0, piece.Length);
            if (end <= start) end = start + 1;

            var peak = 0f;
            for (var i = start; i < end; i++)
                if (piece[i] > peak) peak = piece[i];

            if (peak > peaks[baseBucket + bucket]) peaks[baseBucket + bucket] = peak;
        }
    }

    private void UpdateTimeLabel()
    {
        var duration = _project?.Duration ?? 0;
        TimeLabel.Text = Timecode.Format(_position, Fps);
        DurationLabel.Text = $"/ {Timecode.Format(duration, Fps)}";
    }

    // ---- preview audio and cinema -----------------------------------------

    /// <summary>The recording under the playhead, which drives the preview.</summary>
    private MediaInfo? ActiveInfo =>
        _clipIndex >= 0 && _clipIndex < _medias.Count ? _medias[_clipIndex] : _media;

    /// <summary>True while a queued export holds the machine.</summary>
    private bool ExportBusy => _queue.Stats()["running"] > 0;

    /// <summary>The stream index this recording previews with.</summary>
    private int PreviewTrackFor(MediaInfo? info)
    {
        if (info is null) return 0;
        if (_project is not null && _project.Tracks.TryGetValue(info.Path, out var chosen) &&
            info.AudioTracks.Any(track => track.Index == chosen))
            return chosen;
        return info.AudioTracks.FirstOrDefault()?.Index ?? 0;
    }

    private int PreviewTrackPosition(MediaInfo? info) =>
        info is null ? -1 : info.AudioTracks.FindIndex(track => track.Index == PreviewTrackFor(info));

    private void UpdateTrackButton()
    {
        if (TrackButton is null) return;

        var info = ActiveInfo;
        var count = info?.AudioTracks.Count ?? 0;
        TrackButton.Visibility = count > 1 ? Visibility.Visible : Visibility.Collapsed;
        if (TrackLabel is not null)
            TrackLabel.Text = (Math.Max(0, PreviewTrackPosition(info)) + 1).ToString(CultureInfo.InvariantCulture);
    }

    private void OnTrackClick(object sender, RoutedEventArgs e)
    {
        var info = ActiveInfo;
        if (info is null || info.AudioTracks.Count < 2 || _project is null) return;

        var menu = new ContextMenu { PlacementTarget = TrackButton, Placement = PlacementMode.Top };
        var current = PreviewTrackFor(info);

        for (var i = 0; i < info.AudioTracks.Count; i++)
        {
            var track = info.AudioTracks[i];
            var item = new MenuItem
            {
                Header = $"{i + 1}  {Batch.DescribeTrack(track, i)}",
                IsCheckable = true,
                IsChecked = track.Index == current,
            };

            var picked = track.Index;
            var position = i;
            item.Click += (_, _) =>
            {
                _project.Tracks[info.Path] = picked;
                UpdateTrackButton();
                FollowTimelineAudio();
                ResetPreviewAudio();
                RefreshPreviewAudio();
                // The waveform is read per track, so the band has to be re-read
                // or it would keep showing the track that is no longer playing.
                ScheduleTimelineMedia();
                FooterLabel.Status = position == 0
                    ? "Previewing this recording's own audio track."
                    : $"Previewing audio track {position + 1} of {info.AudioTracks.Count}.";
            };
            menu.Items.Add(item);
        }

        menu.IsOpen = true;
    }

    /// <summary>
    /// Points the export's audio menu at the track just picked for this
    /// recording: one recording's pick becomes that track, and a project whose
    /// recordings disagree becomes each recording's own track, which exports
    /// exactly what the timeline plays.
    /// </summary>
    private void FollowTimelineAudio()
    {
        if (_project is null || AudioBox is null || _applyingConfig) return;

        // What each recording actually plays: its own pick, or the first track
        // when it has none. A recording that was just opened has no pick yet, so
        // this is also how a new file's default track reaches the export menu
        // instead of the track left over from the last one.
        var picks = _project.Clips
            .Select((clip, index) => PreviewTrackFor(index < _medias.Count ? _medias[index] : null))
            .Distinct()
            .ToList();
        if (picks.Count == 0)
            picks.Add(_project.AudioTracks.FirstOrDefault()?.Index ?? 0);

        var first = _project.AudioTracks.FirstOrDefault()?.Index;
        var value = picks.Count == 1 ? (picks[0] == first ? "first" : $"track:{picks[0]}") : "clip";
        var option = AudioBox.Items.OfType<AudioOption>().FirstOrDefault(entry => entry.Value == value)
                     ?? (value == "clip"
                         ? AudioBox.Items.OfType<AudioOption>().FirstOrDefault(entry => entry.Value == "first")
                         : null);
        if (option is null || ReferenceEquals(AudioBox.SelectedItem, option)) return;

        AudioBox.SelectedItem = option;
    }

    private void ResetPreviewAudio()
    {
        _audioCts?.Cancel();
        _audioCts = null;
        _audioKey = "";
        _audioFile = null;
        _audioUri = null;
        _audioSpan = 0;
        _altReady = false;
        _altPlaying = false;
        _audioLandPending = false;
        ClearNextAudio();

        foreach (var player in new[] { AltAudio, AltAudioB })
        {
            try
            {
                player.Stop();
                player.Source = null;
            }
            catch
            {
                // Nothing loaded.
            }
        }

        _audioOnB = false;
    }

    /// <summary>
    /// Keeps the preview hearing the chosen track. MediaElement picks its own
    /// stream when a recording carries several, and it does not reliably pick
    /// the first one: a capture whose track 1 was commentary over game audio
    /// played the game-only track instead. So every multi-track recording is
    /// written out and played beside the muted picture, whichever track is
    /// chosen.
    /// </summary>
    private async void RefreshPreviewAudio()
    {
        var info = ActiveInfo;
        // The picture no longer carries any sound of its own, so the chosen
        // track is always pulled out, even when the recording has just one.
        if (_project is null || info is null || info.AudioTracks.Count == 0)
        {
            UpdateTrackButton();
            if (_audioFile is not null || _altReady) ResetPreviewAudio();
            return;
        }

        UpdateTrackButton();
        var position = Math.Max(0, PreviewTrackPosition(info));

        var clip = _project.Clips.ElementAtOrDefault(_clipIndex);
        if (clip is null) return;

        var local = Math.Max(0, _position - ClipStart(_clipIndex));
        if (local >= clip.Duration - 0.001) return;

        var start = Math.Floor(local / PreviewAudio.Window) * PreviewAudio.Window;
        var track = info.AudioTracks[position];
        var key = $"{clip.Path}|{track.Index}|{start}";
        if (key == _audioKey) return;

        _audioKey = key;
        // Cancel only: the read that was awaiting this token may still be
        // unwinding, and disposing the source under it would make it throw
        // "The CancellationTokenSource has been disposed" instead of cancelling.
        _audioCts?.Cancel();
        var cts = new CancellationTokenSource();
        _audioCts = cts;

        var span = Math.Min(PreviewAudio.Window, Math.Max(0.05, clip.Duration - start));
        FooterLabel.Status = "Preparing the preview audio track…";

        string? file;
        try
        {
            file = await PreviewAudio.EnsureAsync(clip.Path, position, track.Index, start, span, track.Codec == "aac", cts.Token);
        }
        catch (OperationCanceledException)
        {
            // A newer refresh or a track switch cancelled this read; the newer
            // one owns the player now. An async void handler that let this out
            // would surface as "A task was canceled" over the whole app.
            return;
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        if (cts.IsCancellationRequested) return;

        if (file is null)
        {
            _audioKey = "";
            _audioFile = null;
            _audioSpan = 0;
            _altReady = false;
            FooterLabel.Status = "That audio track could not be read; the preview is silent.";
            return;
        }

        _audioFile = file;
        _audioStart = start;
        _audioSpan = span;
        _altReady = false;
        _altPlaying = false;
        _audioLandPending = true;
        ClearNextAudio();
        MarkSeek();

        var uri = new Uri(file);
        _audioUri = uri;
        var player = LiveAudio;
        try
        {
            // Where the picture is now, not where it was when the read started:
            // the file can take a moment to come out of a slow recording.
            var at = Math.Clamp(_video.Clock - start, 0, Math.Max(0, span - 0.02));
            player.Stop();
            player.Source = uri;
            player.Volume = PreviewVolume;
            player.SpeedRatio = _video.Rate;
            player.Position = TimeSpan.FromSeconds(at);
        }
        catch
        {
            // A rate the file does not accept still leaves the picture playing.
        }

        SyncPreviewAudio(reset: true);
    }

    private void MarkSeek() => _seekMark = Environment.TickCount64;

    /// <summary>Keeps the pulled-out track glued to the picture, across seeks too.</summary>
    private void SyncPreviewAudio(bool reset = false)
    {
        if (_audioFile is null || !_altReady) return;

        var picture = double.IsNaN(_pictureSeek) ? _video.Clock : _pictureSeek;
        var target = picture - _audioStart;
        if (target < -0.05)
        {
            if (_altPlaying)
            {
                try
                {
                    LiveAudio.Pause();
                }
                catch
                {
                    // Not playing yet.
                }

                _altPlaying = false;
            }

            return;
        }

        if (reset)
        {
            _audioSyncStrikes = 0;
            Land(target);
        }
        else if (!_altPlaying)
        {
            // Not audible yet, so landing it is free and the first sound comes
            // out where the picture is.
            _audioSyncStrikes = 0;
            Land(target);
        }
        else if (_audioLandPending)
        {
            // A freshly opened window starts at its first frame, and a position
            // set while it is still opening does not stick. Land it again every
            // tick until the seek takes, so a jump hears the right part of the
            // window at once instead of the start of the minute for a second.
            _audioSyncStrikes = 0;
            var gap = target - LiveAudio.Position.TotalSeconds;
            if (gap > 0.15)
                Land(target);
            else
                _audioLandPending = false;
        }
        else if (Environment.TickCount64 - _seekMark > AudioSyncGraceMs)
        {
            // The sound is landed the moment a jump is asked for, so while the
            // picture is still frozen on the old frame the track runs ahead of
            // it. Pulling it back to the picture's stale reading is what played
            // the word just heard a second time; only a track that has fallen
            // behind the picture is moved, and that finishes a jump it missed.
            var behind = target - LiveAudio.Position.TotalSeconds;
            if (behind <= AudioSyncSlack)
            {
                _audioSyncStrikes = 0;
            }
            else if (++_audioSyncStrikes >= 3)
            {
                _audioSyncStrikes = 0;
                Land(target);
            }
        }

        void Land(double time)
        {
            try
            {
                LiveAudio.Position = TimeSpan.FromSeconds(Math.Max(0, time));
                _seekMark = Environment.TickCount64;
            }
            catch
            {
                // Not seekable yet; the next tick tries again.
            }
        }

        if (_playing && !_altPlaying)
        {
            try
            {
                LiveAudio.Play();
                _altPlaying = true;
                // A position set before Play is ignored while the file opens.
                if (reset) Land(target);
            }
            catch
            {
                // The next tick tries again.
            }
        }
        else if (!_playing && _altPlaying)
        {
            try
            {
                LiveAudio.Pause();
            }
            catch
            {
                // Nothing to pause.
            }

            _altPlaying = false;
        }
    }

    /// <summary>Whichever player is sounding: the window being heard.</summary>
    private MediaElement LiveAudio => _audioOnB ? AltAudioB : AltAudio;

    /// <summary>The idle player, waiting with the next window already open.</summary>
    private MediaElement SpareAudio => _audioOnB ? AltAudio : AltAudioB;

    /// <summary>The transport's volume; the picture carries no sound of its own.</summary>
    private double PreviewVolume => VolumeSlider is null ? 1 : VolumeSlider.Value;

    private void OnAudioOpened(MediaElement player)
    {
        if (ReferenceEquals(player, LiveAudio))
        {
            // A stale open from a window that has already been replaced is not
            // the one sounding.
            if (_audioUri is null || player.Source != _audioUri) return;
            _altReady = true;
            SyncPreviewAudio(reset: true);
            return;
        }

        // The spare is only there so the boundary is seamless; it stays silent
        // until the handover gives it the sound.
        if (_audioNextUri is not null && player.Source == _audioNextUri) _audioNextReady = true;
    }

    private void OnAudioFailed(MediaElement player)
    {
        if (ReferenceEquals(player, LiveAudio))
        {
            _altReady = false;
            _altPlaying = false;
            FooterLabel.Status = "That audio track could not be read; the preview is silent.";
            return;
        }

        _audioNextReady = false;
        _audioNextFile = null;
        _audioNextUri = null;
        _audioNextKey = "";
        _audioNextTried = "";
    }

    /// <summary>Drops the preloaded window without touching the one sounding.</summary>
    private void ClearNextAudio()
    {
        _audioNextCts?.Cancel();
        _audioNextCts = null;
        _audioNextKey = "";
        _audioNextTried = "";
        _audioNextFile = null;
        _audioNextUri = null;
        _audioNextReady = false;

        try
        {
            SpareAudio.Stop();
            SpareAudio.Source = null;
        }
        catch
        {
            // Nothing preloaded.
        }
    }

    /// <summary>
    /// Opens the window that comes after the one sounding on the idle player, so
    /// the boundary is a handover rather than a fresh file opening on the player
    /// the ear is already following. A window is a minute long, so this runs
    /// about fifteen seconds before the end.
    /// </summary>
    private async void PrepareNextAudioWindow()
    {
        if (_project is null || _audioFile is null || !_altReady) return;

        var info = ActiveInfo;
        if (info is null || info.AudioTracks.Count == 0) return;

        var clip = _project.Clips.ElementAtOrDefault(_clipIndex);
        if (clip is null) return;

        var nextStart = _audioStart + PreviewAudio.Window;
        if (nextStart >= clip.Duration - 0.05) return;

        var position = Math.Max(0, PreviewTrackPosition(info));
        var track = info.AudioTracks[position];
        var key = $"{clip.Path}|{track.Index}|{nextStart}";
        if (key == _audioNextKey || key == _audioNextTried) return;
        _audioNextTried = key;

        _audioNextCts?.Cancel();
        var cts = new CancellationTokenSource();
        _audioNextCts = cts;

        var span = Math.Min(PreviewAudio.Window, Math.Max(0.05, clip.Duration - nextStart));

        string? file;
        try
        {
            file = await PreviewAudio.EnsureAsync(clip.Path, position, track.Index, nextStart, span, track.Codec == "aac", cts.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        if (cts.IsCancellationRequested || file is null) return;

        _audioNextFile = file;
        _audioNextStart = nextStart;
        _audioNextSpan = span;
        _audioNextKey = key;
        _audioNextReady = false;

        try
        {
            var spare = SpareAudio;
            _audioNextUri = new Uri(file);
            spare.Stop();
            spare.Source = _audioNextUri;
            spare.Volume = PreviewVolume;
            spare.SpeedRatio = _video.Rate;
            spare.Position = TimeSpan.Zero;
        }
        catch
        {
            // The boundary falls back to the old reload if this never opens.
        }
    }

    /// <summary>
    /// Gives the sound to the preloaded window as the sounding one ends. Both
    /// players are already open, so this is a pause and a play a few milliseconds
    /// apart instead of half a second of nothing.
    /// </summary>
    private void SwapAudioWindow(double local)
    {
        if (!_audioNextReady || _audioNextFile is null) return;

        var outgoing = LiveAudio;
        _audioOnB = !_audioOnB;
        var incoming = LiveAudio;

        _audioFile = _audioNextFile;
        _audioStart = _audioNextStart;
        _audioSpan = _audioNextSpan;
        _audioKey = _audioNextKey;
        _audioUri = _audioNextUri;
        _audioNextFile = null;
        _audioNextUri = null;
        _audioNextKey = "";
        _audioNextTried = "";
        _audioNextReady = false;
        _altReady = true;
        _audioLandPending = false;

        try
        {
            incoming.Volume = PreviewVolume;
            incoming.SpeedRatio = _video.Rate;
            incoming.Position = TimeSpan.FromSeconds(Math.Max(0, local - _audioStart));
            if (_playing)
            {
                incoming.Play();
                _altPlaying = true;
            }
        }
        catch
        {
            // A player that will not start leaves the boundary to the fallback.
        }

        try
        {
            outgoing.Pause();
        }
        catch
        {
            // Already stopped.
        }

        _seekMark = Environment.TickCount64;
        _audioSyncStrikes = 0;
    }

    private void OnToggleCinema(object sender, RoutedEventArgs e) => ToggleCinema(!_cinema);

    /// <summary>Only the picture: rail, inspector, transport and timeline step aside.</summary>
    private void ToggleCinema(bool on)
    {
        if (_cinema == on) return;
        _cinema = on;

        if (on)
        {
            _cinemaState = WindowState;
            WindowState = WindowState.Maximized;
        }
        else if (_cinemaState != WindowState.Minimized)
        {
            WindowState = _cinemaState;
        }

        TopRow.Height = on ? new GridLength(0) : new GridLength(54);
        TopBar.Visibility = on ? Visibility.Collapsed : Visibility.Visible;
        RailColumn.Width = new GridLength(on ? 0 : 234);
        RailPane.Visibility = on ? Visibility.Collapsed : Visibility.Visible;
        InspectColumn.Width = new GridLength(on ? 0 : 356);
        InspectorPane.Visibility = on ? Visibility.Collapsed : Visibility.Visible;
        TransportBar.Visibility = on ? Visibility.Collapsed : Visibility.Visible;
        TimelineBar.Visibility = on ? Visibility.Collapsed : Visibility.Visible;
        QueuePanel.Visibility = on ? Visibility.Collapsed : Visibility.Visible;
        CinemaHint.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
    }

    private void StepFrame(int direction) => SeekTo(_position + direction * FrameStep());

    /// <summary>One frame of the recording under the playhead, or 1/30 s for audio.</summary>
    private double FrameStep()
    {
        var video = ActiveInfo?.Video;
        var fps = video is null ? 0 : video.RFps > 0 ? video.RFps : video.Fps;
        if (fps <= 0) fps = 30;
        return 1 / fps;
    }

    // ---- keyframes and snapping -------------------------------------------

    /// <summary>
    /// Lists the video keyframes of the window the timeline is showing, from every
    /// recording it touches, and puts them on project time. The read is windowed
    /// the way `App.tsx` asks `api.keyframes()` for its visible stretch: scanning
    /// a multi-hour recording whole takes minutes and starves the player and the
    /// waveform of the disk, which is what made opening a long project crawl.
    /// </summary>
    private async Task LoadKeyframesAsync()
    {
        if (_project is null || _project.Clips.Count == 0) return;

        var from = Math.Max(0, Math.Min(Timeline.ViewStart, _project.Duration));
        var to = Math.Min(_project.Duration, Math.Max(from + 0.01, Timeline.ViewEnd));
        if (!(to - from > 0.001)) return;

        var key = $"{from:0.0}|{to:0.0}";
        if (key == _keyframeKey) return;
        _keyframeKey = key;

        _keyframeCts?.Cancel();
        var cts = new CancellationTokenSource();
        _keyframeCts = cts;

        var times = new List<double>();
        var offset = 0d;

        foreach (var clip in _project.Clips)
        {
            var start = offset;
            offset += clip.Duration;

            var localStart = Math.Max(0, from - start);
            var localEnd = Math.Min(clip.Duration, to - start);
            if (localEnd - localStart <= 0.001) continue;

            var cacheKey = $"{clip.Path}|{localStart:0.0}|{localEnd:0.0}";
            if (!_keyframes.TryGetValue(cacheKey, out var frames))
            {
                try
                {
                    frames = await Probe.KeyframesAsync(clip.Path, localStart, localEnd, cts.Token);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch
                {
                    frames = new List<double>();
                }

                if (cts.IsCancellationRequested) return;
                if (_keyframes.Count > 400) _keyframes.Clear();
                _keyframes[cacheKey] = frames;
            }

            times.AddRange(frames
                .Where(frame => frame >= localStart - 0.001 && frame <= localEnd + 0.001)
                .Select(frame => start + frame));
        }

        if (cts.IsCancellationRequested) return;

        times.Sort();
        Timeline.Keyframes = times;
        Timeline.Refresh();
    }

    private void OnSnapChanged(object sender, RoutedEventArgs e)
    {
        // The chip's initial checked state fires this while the window is still
        // being built, before the timeline and footer exist.
        if (Timeline is null) return;

        Timeline.SnapEnabled = sender is CheckBox box ? box.IsChecked == true : true;
        Timeline.Refresh();

        if (FooterLabel is null) return;

        FooterLabel.Status = Timeline.SnapEnabled
            ? "Snap on · dragged times stick to keyframes and edges"
            : "Snap off · dragged times land where you put them";
    }

    // ---- cutting -----------------------------------------------------------

    private void PushUndo()
    {
        if (_project is null) return;
        _undo.Push(_project.Segments.Select(s => s.Clone()).ToList());
        _redo.Clear();
        if (_undo.Count > 80) _undo.TrimExcess();
    }

    private void OnAddMarker(object sender, RoutedEventArgs e) => AddMarker();

    /// <summary>
    /// Add a marker at the playhead. A marker is an internal fragment boundary,
    /// so this is the Electron build's split: the playhead's fragment becomes
    /// two, the left half keeps the selection and the new marker is highlighted.
    /// </summary>
    private void AddMarker()
    {
        if (_project is null) return;

        var (next, markerIndex) = Project.AddMarker(_project.Segments, _position, _project.Duration, 1 / Fps);
        if (markerIndex < 0)
        {
            FooterLabel.Status = "Put the playhead inside a fragment first";
            return;
        }

        PushUndo();
        _project.Segments = next;
        _selectedMarker = markerIndex;
        _selected = next[markerIndex];
        AfterEdit();
    }

    private void OnDeleteMarker(object sender, RoutedEventArgs e) => DeleteMarker();

    private void OnClearMarkers(object sender, RoutedEventArgs e) => ClearCuts();

    /// <summary>
    /// Delete the selected marker, or when none is selected, the marker just
    /// before the selected fragment — the same fallback the Electron build has.
    /// </summary>
    private void DeleteMarker()
    {
        if (_project is null) return;

        var index = _selectedMarker;
        if (index < 0 && _selected is not null)
        {
            var selected = _project.Segments.FindIndex(s => s.Id == _selected.Id);
            if (selected > 0) index = selected - 1;
        }

        if (index < 0 || index >= _project.Segments.Count - 1)
        {
            FooterLabel.Status = "Select a marker first";
            return;
        }

        PushUndo();
        _project.Segments = Project.RemoveMarker(_project.Segments, index);
        _selectedMarker = -1;
        _selected = null;
        AfterEdit();
        FooterLabel.Status = "Marker deleted";
    }

    private void OnKeep(object sender, RoutedEventArgs e) => SetSelected(enabled: true);

    private void OnCut(object sender, RoutedEventArgs e) => SetSelected(enabled: false);

    private void SetSelected(bool enabled)
    {
        if (_project is null) return;

        var target = _selected ?? SegmentAt(_position);
        if (target is null) return;

        PushUndo();
        _project.Segments = Project.SetEnabled(_project.Segments, target, enabled, _project.Duration);
        _selected = _project.Segments.FirstOrDefault(s => s.Start <= _position && s.End > _position);
        AfterEdit();
    }

    private Segment? SegmentAt(double time)
    {
        return _project?.Segments.FirstOrDefault(s => time >= s.Start - Project.Epsilon && time <= s.End + Project.Epsilon);
    }

    private void OnInvert(object sender, RoutedEventArgs e)
    {
        if (_project is null) return;
        PushUndo();
        _project.Segments = Project.Invert(_project.Segments, _project.Duration);
        AfterEdit();
    }

    private void CutPrevious()
    {
        if (_project is null) return;

        var target = _selected ?? SegmentAt(_position);
        if (target is null) return;

        PushUndo();
        _project.Segments = Project.CutBefore(_project.Segments, target, _project.Duration);
        AfterEdit();
    }

    private void AfterEdit()
    {
        if (_project is null) return;

        if (_selectedMarker >= _project.Segments.Count - 1) _selectedMarker = -1;

        Timeline.Segments = _project.Segments;
        Timeline.SelectedId = _selected?.Id;
        Timeline.SelectedMarker = _selectedMarker;
        Timeline.Refresh();
        UpdateInfo();
        UpdateRail();
        RefreshProjectBox();
        UpdateMarkerButtons();
        ScheduleCutlistSave();
    }

    private void UpdateMarkerButtons()
    {
        if (DeleteMarkerButton is null) return;

        var before = _project?.Segments.FindIndex(s => s.Id == _selected?.Id) ?? -1;
        DeleteMarkerButton.IsEnabled = _selectedMarker >= 0 || before > 0;
        ClearMarkersButton.IsEnabled = _project is not null && _project.Segments.Count > 1;
        CutPreviousButton.IsEnabled = before > 0;
    }

    private void OnSegmentPicked(string id)
    {
        _selected = _project?.Segments.FirstOrDefault(s => s.Id == id);
        _selectedMarker = -1;
        Timeline.SelectedId = _selected?.Id;
        Timeline.SelectedMarker = -1;
        Timeline.Refresh();
        RenderFragments();
        UpdateMarkerButtons();
    }

    private void OnMarkerPicked(int index)
    {
        _selectedMarker = index;
        _selected = null;
        Timeline.SelectedId = null;
        Timeline.SelectedMarker = index;
        Timeline.Refresh();
        RenderFragments();
        UpdateMarkerButtons();
    }

    private void OnMarkerMoved(int index, double time)
    {
        if (_project is null || index < 0 || index >= _project.Segments.Count - 1) return;

        // A marker drag sticks to keyframes and the playhead inside the room it
        // has, the same range Project.MoveMarker would clamp it into anyway.
        var minimum = 1 / Fps;
        var left = _project.Segments[index];
        var right = _project.Segments[index + 1];
        time = Timeline.SnapTime(time, left.Start + minimum, Math.Max(left.Start + minimum, right.End - minimum));

        _project.Segments = Project.MoveMarker(_project.Segments, index, time, minimum);
        _selected = null;
        _selectedMarker = index;

        Timeline.Segments = _project.Segments;
        Timeline.SelectedId = null;
        Timeline.SelectedMarker = index;
        Timeline.Refresh();
        UpdateInfo();
        UpdateRail();
        ScheduleCutlistSave();
    }

    /// <summary>
    /// A fragment boundary is one cut shared by two fragments, so moving either
    /// handle has to move both sides. Setting only one leaves a gap, which the
    /// normaliser then fills with a new fragment — a drag would make a cut
    /// instead of moving one. The project's own ends are not cuts and do not move.
    /// </summary>
    private void OnEdgeMoved(string id, bool isStart, double time)
    {
        if (_project is null) return;

        var index = _project.Segments.FindIndex(s => s.Id == id);
        if (index < 0) return;
        if (isStart ? index == 0 : index == _project.Segments.Count - 1) return;

        var left = _project.Segments[isStart ? index - 1 : index];
        var right = _project.Segments[isStart ? index : index + 1];
        var step = 1 / Math.Max(1, Fps);
        var lower = left.Start + step;
        var upper = Math.Max(lower, right.End - step);

        var clamped = Timeline.SnapTime(time, lower, upper);
        left.End = clamped;
        right.Start = clamped;

        _project.Segments = Project.Normalize(_project.Segments, _project.Duration);
        _selected = right;

        Timeline.Segments = _project.Segments;
        Timeline.SelectedId = _selected.Id;
        Timeline.Refresh();
        UpdateInfo();
        UpdateRail();
        RefreshProjectBox();
        ScheduleCutlistSave();
    }

    private void Undo()
    {
        if (_project is null || _undo.Count == 0) return;
        _redo.Push(_project.Segments.Select(s => s.Clone()).ToList());
        _project.Segments = _undo.Pop();
        AfterEdit();
    }

    private void Redo()
    {
        if (_project is null || _redo.Count == 0) return;
        _undo.Push(_project.Segments.Select(s => s.Clone()).ToList());
        _project.Segments = _redo.Pop();
        AfterEdit();
    }

    // ---- stage -------------------------------------------------------------

    private void SetupTransport()
    {
        RateBox.ItemsSource = Rates.Select(rate => $"{rate:0.00}×").ToArray();
        RateBox.SelectedIndex = Array.IndexOf(Rates, 1d);

        _suppressVolume = true;
        VolumeSlider.Value = 1;
        _suppressVolume = false;
    }

    private void UpdateChrome()
    {
        Title = _project is null ? "CrossCut" : $"CrossCut — {_project.Name}";
        if (_project is null) UpdateInfo();
    }

    /// <summary>Player.tsx's buffering line, restored when the picture moves again.</summary>


    private void ShowToast(string text)
    {
        if (ToastHost is null) return;
        _toastTimer.Stop();

        if (string.IsNullOrWhiteSpace(text))
        {
            ToastHost.Visibility = Visibility.Collapsed;
            return;
        }

        ToastHost.Visibility = Visibility.Visible;
        _toastTimer.Start();
    }

    private void RenderClips()
    {
        if (ClipItems is null) return;

        ClipItems.Children.Clear();
        var count = _project?.Clips.Count ?? 0;
        ClipEmpty.Visibility = count == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (_project is null) return;

        for (var i = 0; i < _project.Clips.Count; i++)
        {
            var clip = _project.Clips[i];
            var info = i < _medias.Count ? _medias[i] : null;
            var active = i == _clipIndex;

            var row = new Border
            {
                Background = active ? (Brush)FindResource("Panel3") : Brushes.Transparent,
                BorderBrush = active ? (Brush)FindResource("Raised") : Brushes.Transparent,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(7),
                Margin = new Thickness(0, 0, 0, 2),
                Padding = new Thickness(7, 7, 8, 7),
                Cursor = Cursors.Hand,
                ToolTip = $"{clip.Path}\nPart {i + 1} · {TimelineControl.Clock(ClipStart(i))} → " +
                          TimelineControl.Clock(ClipStart(i) + clip.Duration),
            };

            var text = new StackPanel();

            var nameRow = new Grid();
            nameRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            nameRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var pill = new Border
            {
                Background = (Brush)FindResource("AccentSoft"),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(3, 0, 3, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 5, 0),
            };
            pill.Child = new TextBlock
            {
                Text = (i + 1).ToString(CultureInfo.InvariantCulture),
                FontSize = 9.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = (Brush)FindResource("Accent"),
            };
            Grid.SetColumn(pill, 0);
            nameRow.Children.Add(pill);

            var nameText = new TextBlock
            {
                Text = info?.Name ?? Path.GetFileName(clip.Path),
                FontSize = 12.5,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
            };
            Grid.SetColumn(nameText, 1);
            nameRow.Children.Add(nameText);

            text.Children.Add(nameRow);

            var meta = $"{TimelineControl.Clock(ClipStart(i))} → {TimelineControl.Clock(ClipStart(i) + clip.Duration)}";
            if (info?.Video is { } video) meta += $" · {video.Width}×{video.Height}";
            if (info?.Video is { IsHdr: true }) meta += " · HDR";

            text.Children.Add(new TextBlock
            {
                Text = meta,
                FontSize = 10.5,
                Margin = new Thickness(0, 1, 0, 0),
                Foreground = (Brush)FindResource("Muted"),
                TextTrimming = TextTrimming.CharacterEllipsis,
            });

            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.Children.Add(text);

            var actions = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(4, 0, 0, 0),
            };

            var index = i;
            actions.Children.Add(RailAction("↑", "Move earlier on the timeline", i > 0, () => MoveClip(index, -1)));
            actions.Children.Add(RailAction("↓", "Move later on the timeline", i < _project.Clips.Count - 1, () => MoveClip(index, 1)));
            actions.Children.Add(RailAction("✕", "Remove from the timeline", true, () => RemoveClip(index)));
            Grid.SetColumn(actions, 1);
            grid.Children.Add(actions);

            row.Child = grid;
            text.MouseLeftButtonDown += (_, e) =>
            {
                SeekTo(ClipStart(index));
                RenderClips();
                e.Handled = true;
            };

            ClipItems.Children.Add(row);
        }
    }

    private Button RailAction(string glyph, string tip, bool enabled, Action action)
    {
        var button = new Button
        {
            Style = (Style)FindResource("IconBtn"),
            Content = glyph,
            Width = 24,
            Height = 24,
            Padding = new Thickness(0),
            FontSize = 11,
            Margin = new Thickness(2, 0, 0, 0),
            ToolTip = tip,
            IsEnabled = enabled,
            Focusable = false,
        };

        button.Click += (_, e) =>
        {
            e.Handled = true;
            action();
        };

        return button;
    }

    /// <summary>Moves one recording earlier or later; its cuts travel with it.</summary>
    private void MoveClip(int index, int direction) => ReorderClip(index, index + direction);

    private void OnClipReordered(string path, int toIndex)
    {
        var from = IndexOfClip(path);
        if (from >= 0) ReorderClip(from, toIndex);
    }

    /// <summary>Puts the recording at <paramref name="index"/> where <paramref name="target"/> is.</summary>
    private void ReorderClip(int index, int target)
    {
        if (_project is null) return;
        if (index < 0 || index >= _project.Clips.Count) return;
        if (target < 0 || target >= _project.Clips.Count || target == index) return;

        var before = _project.Clips.Select(CopyClip).ToList();
        var clips = _project.Clips.ToList();
        var moved = clips[index];
        clips.RemoveAt(index);
        clips.Insert(target, moved);

        var medias = _medias.ToList();
        if (index < medias.Count)
        {
            var info = medias[index];
            medias.RemoveAt(index);
            if (target <= medias.Count) medias.Insert(target, info);
        }

        _project.Clips = clips;
        _medias.Clear();
        _medias.AddRange(medias);
        _project.Segments = Project.Remap(_project.Segments, before, clips);
        AfterClipOrder();
        FooterLabel.Status = target > index ? "Moved that recording later." : "Moved that recording earlier.";
    }

    /// <summary>Takes a recording off the timeline, leaving the rest gap-free.</summary>
    private void RemoveClip(int index)
    {
        if (_project is null || index < 0 || index >= _project.Clips.Count) return;

        var before = _project.Clips.Select(CopyClip).ToList();
        var removed = _project.Clips[index];
        var start = ClipStart(index);

        var clips = _project.Clips.ToList();
        clips.RemoveAt(index);

        var medias = _medias.ToList();
        if (index < medias.Count) medias.RemoveAt(index);

        _project.Clips = clips;
        _medias.Clear();
        _medias.AddRange(medias);
        _project.Segments = Project.Remap(_project.Segments, before, clips);
        _project.Duration = clips.Sum(clip => clip.Duration);

        if (clips.Count == 0)
        {
            ResetToEmpty();
            FooterLabel.Status = $"Removed {Path.GetFileName(removed.Path)} · the timeline is empty";
            return;
        }

        if (_position >= start) _position = Math.Min(start, _project.Duration);
        AfterClipOrder();
        FooterLabel.Status = $"Removed {Path.GetFileName(removed.Path)} from the timeline";
    }

    private static ClipRef CopyClip(ClipRef clip) => new()
    {
        Path = clip.Path,
        Offset = clip.Offset,
        Duration = clip.Duration,
    };

    /// <summary>Re-reads everything that depends on the recordings' order.</summary>
    private void AfterClipOrder()
    {
        if (_project is null) return;

        _project.Duration = _project.Clips.Sum(clip => clip.Duration);
        _project.Segments = Project.Normalize(_project.Segments, _project.Duration);

        Timeline.Segments = _project.Segments;
        Timeline.Duration = _project.Duration;
        Timeline.SelectedId = null;
        Timeline.SelectedMarker = -1;
        Timeline.ViewEnd = Math.Min(Math.Max(0.5, Timeline.ViewEnd), Math.Max(0.5, _project.Duration));
        Timeline.ViewStart = Math.Clamp(Timeline.ViewStart, 0, Math.Max(0, Timeline.ViewEnd - 0.5));

        _selected = null;
        _selectedMarker = -1;
        // -1 forces the preview onto whatever recording is now under the playhead.
        _clipIndex = -1;
        SeekTo(Math.Min(_position, _project.Duration));
        _media = _medias.ElementAtOrDefault(Math.Max(0, _clipIndex)) ?? _medias.FirstOrDefault();

        Timeline.Refresh();
        UpdateInfo();
        UpdateRail();
        RefreshProjectBox();
        ScheduleCutlistSave();
        ScheduleTimelineMedia();
    }

    /// <summary>The last recording was removed: back to the empty stage.</summary>
    private void ResetToEmpty()
    {
        _playing = false;
        _ticker.Stop();
        SetPlayGlyph(false);

        ResetPreviewAudio();
        _video.Stop();
        PreviewImage.Source = null;

        _project = null;
        _media = null;
        _medias.Clear();
        _undo.Clear();
        _redo.Clear();
        _selected = null;
        _selectedMarker = -1;
        _position = 0;
        _clipIndex = 0;

        EmptyHint.Visibility = Visibility.Visible;
        Timeline.Clips = Array.Empty<MediaInfo>();
        Timeline.Segments = Array.Empty<Segment>();
        Timeline.Duration = 0;
        Timeline.Position = 0;
        Timeline.SelectedId = null;
        Timeline.Filmstrip = Array.Empty<FilmFrame>();
        Timeline.Waveform = null;
        Timeline.Refresh();

        ProjectNameBox.Text = "";
        UpdateChrome();
        UpdateInfo();
        UpdateTimeLabel();
        UpdateRail();
        RefreshProjectBox();
        RenderHighlights();
    }

    private void RenderFragments()
    {
        if (FragmentList is null) return;

        FragmentList.Children.Clear();
        if (CutOutButton is not null)
        {
            CutOutButton.IsEnabled = _selected is not null;
            KeepButton.IsEnabled = _selected is not null;
        }

        if (_project is null || _project.Segments.Count == 0)
        {
            FragmentList.Children.Add(new TextBlock
            {
                Text = "Open a clip to start.",
                Style = (Style)FindResource("HintText"),
            });
            return;
        }

        var keptStripe = new SolidColorBrush(Color.FromArgb(0xCC, 0xF0, 0xA3, 0x3C));
        var cutStripe = new SolidColorBrush(Color.FromArgb(0xD9, 0xD6, 0x60, 0x4E));

        for (var index = 0; index < _project.Segments.Count; index++)
        {
            var segment = _project.Segments[index];
            var selected = segment.Id == _selected?.Id;

            var shell = new Border
            {
                Background = selected
                    ? (Brush)FindResource("AccentSoft")
                    : segment.Enabled
                        ? (Brush)FindResource("Panel2")
                        : new SolidColorBrush(Color.FromArgb(0x1F, 0x96, 0x3E, 0x34)),
                BorderBrush = selected ? (Brush)FindResource("Accent") : (Brush)FindResource("Line"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Margin = new Thickness(0, 0, 0, 5),
                Cursor = Cursors.Hand,
                ToolTip = $"{TimelineControl.Clock(segment.Start)} → {TimelineControl.Clock(segment.End)}",
            };

            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(3) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(15) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var stripe = new Rectangle { Fill = segment.Enabled ? keptStripe : cutStripe };
            Grid.SetColumn(stripe, 0);
            grid.Children.Add(stripe);

            // The Electron row leads with its number, then the fragment body.
            var number = new TextBlock
            {
                Text = (index + 1).ToString("00", CultureInfo.InvariantCulture),
                FontSize = 10,
                Foreground = (Brush)FindResource("Muted"),
                Margin = new Thickness(6, 8, 0, 0),
                VerticalAlignment = VerticalAlignment.Top,
            };
            Grid.SetColumn(number, 1);
            grid.Children.Add(number);

            var body = new StackPanel { Margin = new Thickness(4, 6, 6, 6) };

            var top = new DockPanel();
            var badge = new Border
            {
                Background = segment.Enabled
                    ? new SolidColorBrush(Color.FromArgb(0x29, 0xF0, 0xA3, 0x3C))
                    : new SolidColorBrush(Color.FromArgb(0x29, 0xD6, 0x60, 0x4E)),
                BorderBrush = segment.Enabled
                    ? new SolidColorBrush(Color.FromArgb(0x61, 0xF0, 0xA3, 0x3C))
                    : new SolidColorBrush(Color.FromArgb(0x61, 0xD6, 0x60, 0x4E)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(5, 0, 5, 1),
                VerticalAlignment = VerticalAlignment.Center,
            };
            badge.Child = new TextBlock
            {
                Text = segment.Enabled ? "KEPT" : "CUT OUT",
                FontSize = 8.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = segment.Enabled
                    ? (Brush)FindResource("Accent")
                    : new SolidColorBrush(Color.FromRgb(0xE0, 0x91, 0x7F)),
            };
            DockPanel.SetDock(badge, Dock.Left);
            top.Children.Add(badge);

            var duration = new TextBlock
            {
                Text = TimelineControl.Clock(segment.End - segment.Start),
                FontSize = 10.5,
                Foreground = (Brush)FindResource("Muted"),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(6, 0, 0, 0),
            };
            DockPanel.SetDock(duration, Dock.Right);
            top.Children.Add(duration);

            var slot = index;

            var labelShell = new Grid
            {
                Margin = new Thickness(6, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
            };

            // The Electron input shows "Part 3" / "fragment" until it is typed in.
            var placeholder = new TextBlock
            {
                Text = segment.Enabled ? $"Part {index + 1}" : "fragment",
                FontSize = 12,
                Margin = new Thickness(5, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
                IsHitTestVisible = false,
                Foreground = (Brush)FindResource("Muted"),
                Visibility = segment.Label.Length == 0 ? Visibility.Visible : Visibility.Collapsed,
            };
            labelShell.Children.Add(placeholder);

            var labelBox = new TextBox
            {
                Text = segment.Label,
                FontSize = 12,
                Height = 22,
                Padding = new Thickness(4, 0, 4, 0),
                Background = Brushes.Transparent,
                BorderBrush = Brushes.Transparent,
                VerticalAlignment = VerticalAlignment.Center,
                ToolTip = "Name this fragment",
            };
            labelBox.TextChanged += (_, _) =>
            {
                placeholder.Visibility = labelBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
                if (!labelBox.IsFocused) return;

                segment.Label = labelBox.Text;
                ScheduleCutlistSave();
            };
            labelShell.Children.Add(labelBox);
            top.Children.Add(labelShell);

            body.Children.Add(top);

            // The two editable boundaries: a marker moved by typing a timecode.
            var times = new Grid { Margin = new Thickness(0, 4, 0, 0) };
            times.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            times.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            times.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            times.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var startBox = TimeBox(
                segment.Start,
                slot > 0,
                slot == 0 ? "The clip starts here" : "Moves this marker",
                seconds => MoveBoundary(slot - 1, seconds));
            Grid.SetColumn(startBox, 0);
            times.Children.Add(startBox);

            var arrow = new TextBlock
            {
                Text = "→",
                FontSize = 10.5,
                Margin = new Thickness(5, 0, 5, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = (Brush)FindResource("Muted"),
            };
            Grid.SetColumn(arrow, 1);
            times.Children.Add(arrow);

            var endBox = TimeBox(
                segment.End,
                slot < _project.Segments.Count - 1,
                slot == _project.Segments.Count - 1 ? "The clip ends here" : "Moves this marker",
                seconds => MoveBoundary(slot, seconds));
            Grid.SetColumn(endBox, 2);
            times.Children.Add(endBox);

            var sideToggle = new Button
            {
                Style = (Style)FindResource("IconBtn"),
                Content = segment.Enabled ? "✕" : "✓",
                Width = 22,
                Height = 22,
                FontSize = 11,
                Margin = new Thickness(2, 0, 0, 0),
                ToolTip = segment.Enabled ? "Cut this fragment out" : "Keep this fragment",
            };
            sideToggle.Click += (_, _) => ToggleSegment(segment);
            Grid.SetColumn(sideToggle, 3);
            times.Children.Add(sideToggle);

            body.Children.Add(times);

            // Per-fragment audio override: only offered when there is a choice.
            var tracks = _project.AudioTracks.Count > 0 ? _project.AudioTracks : _media?.AudioTracks ?? new List<AudioTrack>();
            if (tracks.Count > 1 && segment.Enabled)
            {
                var audioRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 4, 0, 0) };

                var choices = new List<AudioChoice> { new() { Value = "", Label = "Audio: same as the export" } };
                for (var position = 0; position < tracks.Count; position++)
                {
                    choices.Add(new AudioChoice
                    {
                        Value = $"track:{tracks[position].Index}",
                        Label = $"Audio: {Batch.DescribeTrack(tracks[position], position)}",
                    });
                }

                var picker = new ComboBox
                {
                    Height = 22,
                    FontSize = 11,
                    MinWidth = 150,
                    ItemsSource = choices,
                    SelectedItem = choices.FirstOrDefault(choice => choice.Value == segment.Audio) ?? choices[0],
                    ToolTip = "Audio track for this fragment only",
                };

                picker.SelectionChanged += (_, _) =>
                {
                    if (picker.SelectedItem is not AudioChoice choice || choice.Value == segment.Audio) return;

                    PushUndo();
                    segment.Audio = choice.Value;
                    ScheduleCutlistSave();
                    FooterLabel.Status = choice.Value.Length == 0
                        ? "This fragment follows the export's audio track"
                        : $"This fragment uses {choice.Label.Replace("Audio: ", "")}";

                    Dispatcher.BeginInvoke(new Action(RenderFragments));
                };

                audioRow.Children.Add(picker);

                if (segment.Audio.Length > 0)
                {
                    audioRow.Children.Add(new TextBlock
                    {
                        Text = "this fragment re-encodes to switch track",
                        FontSize = 10,
                        Margin = new Thickness(6, 0, 0, 0),
                        VerticalAlignment = VerticalAlignment.Center,
                        Foreground = (Brush)FindResource("Muted"),
                    });
                }

                body.Children.Add(audioRow);
            }

            Grid.SetColumn(body, 2);
            grid.Children.Add(body);

            shell.Child = grid;
            shell.MouseLeftButtonDown += (_, args) =>
            {
                // A click inside the audio picker must not also select the row.
                if (args.OriginalSource is DependencyObject source && HasAncestor<ComboBox>(source)) return;

                _selected = segment;
                Timeline.SelectedId = segment.Id;
                Timeline.Refresh();
                SeekTo(segment.Start);
                RenderFragments();
            };

            FragmentList.Children.Add(shell);
        }
    }

    private void ToggleSegment(Segment segment)
    {
        _selected = segment;
        SetSelected(!segment.Enabled);
    }

    /// <summary>The source's real frame rate, used for frame steps and timecodes.</summary>
    private double Fps
    {
        get
        {
            var video = _media?.Video;
            if (video is null) return 30;
            var rate = video.RFps > 0 ? video.RFps : video.Fps;
            return rate > 0 ? rate : 30;
        }
    }

    /// <summary>A fragment boundary as an editable HH:MM:SS:FF field.</summary>
    private TextBox TimeBox(double value, bool enabled, string tip, Action<double> commit)
    {
        var box = new TextBox
        {
            Text = Timecode.Format(value, Fps),
            FontFamily = (FontFamily)FindResource("MonoFont"),
            FontSize = 10.5,
            Height = 22,
            Padding = new Thickness(4, 0, 4, 0),
            IsEnabled = enabled,
            ToolTip = tip,
        };

        void Commit() => commit(Timecode.Parse(box.Text, Fps));

        box.LostFocus += (_, _) => Commit();
        box.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                Commit();
                Keyboard.ClearFocus();
                e.Handled = true;
            }
            else if (e.Key == Key.Escape)
            {
                box.Text = Timecode.Format(value, Fps);
                Keyboard.ClearFocus();
                e.Handled = true;
            }
        };

        return box;
    }

    /// <summary>Move the marker between two fragments, clamping to both neighbours.</summary>
    private void MoveBoundary(int index, double time)
    {
        if (_project is null) return;
        if (index < 0 || index >= _project.Segments.Count - 1) return;

        PushUndo();
        _project.Segments = Project.MoveMarker(_project.Segments, index, time, 1 / Fps);
        _selected = null;
        _selectedMarker = index;
        AfterEdit();
    }

    private void UpdateRail()
    {
        if (ViewRail is null) return;

        ViewRail.Segments = _project?.Segments ?? (IReadOnlyList<Segment>)Array.Empty<Segment>();
        ViewRail.Duration = _project?.Duration ?? 0;
        ViewRail.ViewStart = Timeline.ViewStart;
        ViewRail.ViewEnd = Timeline.ViewEnd;
        ViewRail.Position = _position;
        ViewRail.Refresh();

        // The page buttons only make sense when there is somewhere to page to.
        if (RailBack is not null && RailForward is not null)
        {
            var span = Timeline.ViewEnd - Timeline.ViewStart;
            var room = Math.Max(0, (_project?.Duration ?? 0) - span);
            RailBack.IsEnabled = Timeline.ViewStart > 0.0005;
            RailForward.IsEnabled = Timeline.ViewStart < room - 0.0005;
        }

        if (ZoomSpanLabel is not null)
        {
            ZoomSpanLabel.Text = TimelineControl.Clock(Math.Max(0, Timeline.ViewEnd - Timeline.ViewStart));
            ZoomStartLabel.Text = TimelineControl.Clock(Timeline.ViewStart);
        }

        UpdateWaveAffordances();
    }

    /// <summary>
    /// The whole-file waveform a `waveform` job builds, for a project with one
    /// recording. Cached, because the rail asks for it on every tick.
    /// </summary>
    private float[]? Overview()
    {
        if (_project is not { Clips.Count: 1 } project) return null;

        var clip = project.Clips[0];
        var track = Math.Max(0, PreviewTrackPosition(_medias.FirstOrDefault()));
        var key = $"{clip.Path}|{clip.Duration:0.00}|{track}";
        if (_overviewKey == key) return _overview;

        _overviewKey = key;
        _overview = TimelineCache.Overview(clip.Path, clip.Duration, 4000, track);
        return _overview;
    }

    /// <summary>
    /// The zoombar's waveform state: a long view offers the background overview,
    /// a built one is labelled, and a queued or running job says it is reading.
    /// </summary>
    private void UpdateWaveAffordances()
    {
        if (WaveBuildButton is null || WaveStateLabel is null) return;

        var span = Math.Max(0, Timeline.ViewEnd - Timeline.ViewStart);
        var single = _project is { Clips.Count: 1 };
        var overview = single ? Overview() : null;
        var reading = _queue.Snapshot().Any(job =>
            job.Type == "waveform" && job.Status is JobStatus.Queued or JobStatus.Running);

        WaveBuildButton.Visibility = single && overview is null && !reading && span > MaxWaveSpan
            ? Visibility.Visible
            : Visibility.Collapsed;

        WaveStateLabel.Text = reading
            ? "reading audio…"
            : overview is not null && span > OverviewSpan ? "overview" : "";
        WaveStateLabel.Visibility = WaveStateLabel.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnBuildWaveform(object sender, RoutedEventArgs e)
    {
        if (_project is not { Clips.Count: 1 } project) return;

        var clip = project.Clips[0];
        var track = Math.Max(0, PreviewTrackPosition(_medias.FirstOrDefault()));
        _queue.AddWaveform($"Waveform · {System.IO.Path.GetFileName(clip.Path)}", clip.Path, 4000, track);
        _queue.Start();
        FooterLabel.Status = "Reading the full waveform in the background";
    }

    // ---- transport ---------------------------------------------------------

    private void OnTransportStart(object sender, RoutedEventArgs e) => SeekTo(0);

    private void OnTransportEnd(object sender, RoutedEventArgs e)
    {
        if (_project is not null) SeekTo(_project.Duration);
    }

    private void OnStepBack(object sender, RoutedEventArgs e) => StepFrame(-1);

    private void OnStepForward(object sender, RoutedEventArgs e) => StepFrame(1);

    private void OnClipStartClick(object sender, RoutedEventArgs e) => SeekTo(ClipStart(_clipIndex));

    private void OnClipEndClick(object sender, RoutedEventArgs e)
    {
        if (_project?.Clips.ElementAtOrDefault(_clipIndex) is not { } clip) return;
        SeekTo(ClipStart(_clipIndex) + clip.Duration);
    }

    private void OnClearSelection(object sender, RoutedEventArgs e)
    {
        _selected = null;
        Timeline.SelectedId = null;
        Timeline.Refresh();
        RenderFragments();
    }

    private void OnRateChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_uiReady || RateBox.SelectedIndex < 0) return;
        var rate = Rates[Math.Clamp(RateBox.SelectedIndex, 0, Rates.Length - 1)];
        _video.SetRate(rate);
        try
        {
            if (AltAudio is not null) AltAudio.SpeedRatio = rate;
            if (AltAudioB is not null) AltAudioB.SpeedRatio = rate;
        }
        catch
        {
            // Changing the rate before the media is open is harmless.
        }
    }

    private void OnVolumeChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressVolume || MuteButton is null) return;
        SetAudioVolume(e.NewValue);
        SetMuteGlyph(e.NewValue <= 0.001);
    }

    /// <summary>The pulled-out track is the only sound, so both players follow the slider.</summary>
    private void SetAudioVolume(double volume)
    {
        if (AltAudio is not null) AltAudio.Volume = volume;
        if (AltAudioB is not null) AltAudioB.Volume = volume;
    }

    /// <summary>Swaps the speaker's sound waves for a cross, like the Electron icon.</summary>
    private void SetMuteGlyph(bool muted)
    {
        if (MuteButton is null) return;
        VolumeWaves.Visibility = muted ? Visibility.Collapsed : Visibility.Visible;
        MuteGlyph.Visibility = muted ? Visibility.Visible : Visibility.Collapsed;
        MuteButton.ToolTip = muted ? "Unmute" : "Mute";
    }

    private void OnMute(object sender, RoutedEventArgs e)
    {
        _suppressVolume = true;
        if (PreviewVolume > 0.001)
        {
            VolumeSlider.Value = 0;
            SetAudioVolume(0);
            SetMuteGlyph(true);
        }
        else
        {
            VolumeSlider.Value = 1;
            SetAudioVolume(1);
            SetMuteGlyph(false);
        }

        _suppressVolume = false;
    }

    // ---- cut tools ---------------------------------------------------------

    private void OnUndoClick(object sender, RoutedEventArgs e) => Undo();

    private void OnRedoClick(object sender, RoutedEventArgs e) => Redo();

    private void OnCutPreviousClick(object sender, RoutedEventArgs e) => CutPrevious();

    private void OnResetCuts(object sender, RoutedEventArgs e) => ClearCuts();

    private void OnTrimStart(object sender, RoutedEventArgs e) => TrimTo(before: true);

    private void OnTrimEnd(object sender, RoutedEventArgs e) => TrimTo(before: false);

    private void TrimTo(bool before)
    {
        if (_project is null) return;
        if (before ? _position <= 0.05 : _position >= _project.Duration - 0.05)
        {
            FooterLabel.Status = "Move the playhead away from the end first.";
            return;
        }

        PushUndo();
        var segments = Project.SplitAt(_project.Segments, _position, _project.Duration);
        foreach (var piece in segments)
        {
            if (before && piece.End <= _position + 0.06) piece.Enabled = false;
            if (!before && piece.Start >= _position - 0.06) piece.Enabled = false;
        }

        _project.Segments = Project.Normalize(segments, _project.Duration);
        _selected = null;
        AfterEdit();
    }

    private void OnDivideClick(object sender, RoutedEventArgs e)
    {
        if (_project is null) return;

        var parts = ParseInt(TrimPartsBox.Text, 4);
        if (parts < 2 || parts > 200)
        {
            FooterLabel.Status = "Divide needs between 2 and 200 parts.";
            return;
        }

        PushUndo();
        var segments = _project.Segments.Select(s => s.Clone()).ToList();
        for (var i = 1; i < parts; i++)
            segments = Project.SplitAt(segments, _project.Duration * i / parts, _project.Duration);

        _project.Segments = segments;
        _selected = null;
        AfterEdit();
        FooterLabel.Status = $"Divided into {parts} fragments.";
    }

    private void OnShortcuts(object sender, RoutedEventArgs e) => ShowShortcuts();

    private void ShowShortcuts(bool firstRun = false)
    {
        // The walkthrough is a one-time thing, whichever way it is closed: the
        // header ✕ and Esc both bypass the dialog's own dismiss event, so mark
        // it as seen the moment it is opened rather than when it is dismissed.
        if (firstRun && !Settings.Current.SeenTour)
        {
            Settings.Current.SeenTour = true;
            Settings.Save();
        }

        var dialog = new ShortcutsDialog(firstRun);
        dialog.CloseRequested += CloseModal;
        dialog.DismissRequested += () =>
        {
            Settings.Current.SeenTour = true;
            Settings.Save();
            CloseModal();
        };

        ShowModal(dialog);
    }

    private void OnAbout(object sender, RoutedEventArgs e)
    {
        var dialog = new AboutDialog(Ffmpeg.Tools);
        dialog.CloseRequested += CloseModal;
        // The installer needs the app gone. Close through the normal quit path,
        // which saves the queue and settings and stops a running encode.
        dialog.InstallRequested += () =>
        {
            _allowClose = true;
            Close();
        };
        ShowModal(dialog);
    }

    private void ShowSettings()
    {
        var dialog = new SettingsDialog(Settings.Current, Ffmpeg.Tools, Project.Directory, AppPaths.Data);

        dialog.CloseRequested += CloseModal;

        dialog.AccentPreview += PreviewAccent;
        dialog.Rescan = async dir =>
        {
            var report = await Ffmpeg.LocateAsync(dir);
            RefreshToolChrome(report);
            return report;
        };
        dialog.StartFfmpegUpdate += version =>
        {
            _queue.AddToolUpdate($"FFmpeg · update to {version}");
            _queue.Start();
        };
        dialog.SaveRequested += draft =>
        {
            CloseModal();
            ApplySettings(draft);
        };

        ShowModal(dialog);
    }

    private async void ApplySettings(SettingsDraft draft)
    {
        var settings = Settings.Current;
        var projectsMoved = !string.Equals(settings.ProjectsDir, draft.ProjectsDir, StringComparison.OrdinalIgnoreCase);
        var ffmpegMoved = !string.Equals(settings.FfmpegDir, draft.FfmpegDir, StringComparison.OrdinalIgnoreCase);

        settings.FfmpegDir = draft.FfmpegDir;
        settings.OutDir = draft.OutDir;
        settings.ProjectsDir = draft.ProjectsDir;
        settings.Concurrency = draft.Concurrency;
        settings.Accent = draft.Accent;
        settings.ReopenLastProject = draft.ReopenLastProject;
        Settings.Save();

        Settings.ApplyAccent(settings.Accent);
        Timeline.Refresh();
        ViewRail.Refresh();
        _queue.SetConcurrency(draft.Concurrency);
        UpdateConcurrencyLabel();

        if (projectsMoved && _project is not null)
        {
            // The open timeline keeps its cuts, but it is no longer the record
            // the old folder holds: the next save writes a record in the new one.
            _project.Id = Project.NewId();
        }

        RefreshProjects();
        RefreshProjectBox();

        if (ffmpegMoved) await EnsureToolsAsync();

        FooterLabel.Status = "Settings saved";
    }

    // ---- modal host --------------------------------------------------------

    private void ShowModal(FrameworkElement content)
    {
        ModalHost.Content = content;
        ModalLayer.Visibility = Visibility.Visible;
    }

    private void CloseModal()
    {
        // A previewed accent must not outlive a cancelled Settings window, no
        // matter whether it was closed with Cancel, Escape or the backdrop.
        if (ModalHost.Content is SettingsDialog) PreviewAccent(Settings.Current.Accent);

        ModalHost.Content = null;
        ModalLayer.Visibility = Visibility.Collapsed;
    }

    /// <summary>
    /// The timeline and the rail paint themselves, so a new accent has to be
    /// followed by a redraw; a DynamicResource never reaches a canvas.
    /// </summary>
    private void PreviewAccent(string hex)
    {
        Settings.ApplyAccent(hex);
        Timeline?.Refresh();
        ViewRail?.Refresh();
    }

    private void OnModalBackdrop(object sender, MouseButtonEventArgs e)
    {
        // Only a press on the backdrop itself closes; presses inside the card
        // bubble up with a different original source.
        if (!ReferenceEquals(e.OriginalSource, ModalLayer)) return;
        CloseModal();
    }

    private static bool SupportPrompt =>
        Environment.GetEnvironmentVariable("CROSSCUT_NO_DONATION") != "1" && DonationPromptEnabled;

    /// <summary>
    /// The support card belongs to the installer build only. The portable local
    /// build compiles it out with `-p:DonationPrompt=false`, so closing it there
    /// never asks for money.
    /// </summary>
    private static bool DonationPromptEnabled
    {
        get
        {
#if DONATION_PROMPT
            return true;
#else
            return false;
#endif
        }
    }

    private void ShowQuitDialog()
    {
        var jobs = _queue.Snapshot();
        var running = jobs.Count(j => j.Status == JobStatus.Running);
        var queued = jobs.Count(j => j.Status == JobStatus.Queued);

        var dialog = new QuitDialog(running, queued, SupportPrompt);
        dialog.CancelRequested += CloseModal;
        dialog.QuitRequested += () =>
        {
            // The checkbox only exists on the support card, so only that card
            // can be switched off; a running job always asks first.
            if (SupportPrompt && dialog.DontShowAgain)
                Settings.Current.SkipQuitPrompt = true;

            CloseModal();
            FinishClose();
        };

        ShowModal(dialog);
    }

    /// <summary>Closes for real; OnClosing then saves settings and the queue.</summary>
    private void FinishClose()
    {
        _allowClose = true;
        Close();
    }

    // ---- export ------------------------------------------------------------

    private sealed class AudioOption
    {
        public string Value { get; init; } = "first";
        public string Label { get; init; } = "";
        public override string ToString() => Label.Length > 0 ? Label : Value;
    }

    private static readonly string[] TransitionLabels = { "Hard cut", "Fade to black", "Soft wipe", "Blur dissolve" };
    private static readonly string[] ScopeLabels = { "Every cut + start & end", "Every cut only", "Start & end only" };
    private static readonly string[] TransitionLengthLabels = { "0.25s", "0.5s", "0.75s", "1s" };
    private static readonly double[] TransitionLengths = { 0.25, 0.5, 0.75, 1 };
    private static readonly string[] ContainerLabels = { "Same as source", "MP4", "MKV", "MOV", "MPEG-TS" };
    private static readonly string[] SliceLabels =
    {
        "No slicing — one export per cut",
        "Divide the result into equal parts",
        "Divide every N minutes",
    };

    private void SetupExportUi()
    {
        TransitionBox.ItemsSource = TransitionLabels;
        TransitionBox.SelectedIndex = 0;
        ScopeBox.ItemsSource = ScopeLabels;
        ScopeBox.SelectedIndex = 0;
        TransitionSecondsBox.ItemsSource = TransitionLengthLabels;
        TransitionSecondsBox.SelectedIndex = 1;
        ContainerBox.ItemsSource = ContainerLabels;
        ContainerBox.SelectedIndex = 0;
        SliceBox.ItemsSource = SliceLabels;
        SliceBox.SelectedIndex = 0;

        OutDirBox.Text = Settings.Current.OutDir;
        TemplateBox.Text = "{name}";

        ExportPreset.Changed += () =>
        {
            // A preset changes the encoder, never the container: the page always
            // reads "Same as source".
            if (ContainerBox.SelectedIndex != 0) ContainerBox.SelectedIndex = 0;
            if (_uiReady && !_applyingConfig) RefreshExport();
        };

        _uiReady = true;
        SetMode(0);
        SetOutput(true);
        _export = ReadConfig();
        RefreshExport();
    }

    /// <summary>The three cards at the top of the panel, as ExportPanel's MODES list.</summary>
    private int ModeIndex =>
        ModeEncode.Tag as string == "active" ? 2 :
        ModeSmart.Tag as string == "active" ? 1 : 0;

    private void SetMode(int index)
    {
        ModeLossless.Tag = index == 0 ? "active" : null;
        ModeSmart.Tag = index == 1 ? "active" : null;
        ModeEncode.Tag = index == 2 ? "active" : null;
    }

    private bool OutputIsSingle => OutputSingle.Tag as string == "active";

    private void SetOutput(bool single)
    {
        OutputSeparate.Tag = single ? null : "active";
        OutputSingle.Tag = single ? "active" : null;
    }

    private void OnModePick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button picked) return;

        foreach (var button in new[] { ModeLossless, ModeSmart, ModeEncode })
            button.Tag = button == picked ? "active" : null;

        RefreshExport();
    }

    private void OnOutputPick(object sender, RoutedEventArgs e)
    {
        SetOutput(sender == OutputSingle);
        RefreshExport();
    }

    private void OnExportOptionChanged(object sender, RoutedEventArgs e)
    {
        if (_uiReady && !_applyingConfig) RefreshExport();
    }

    private void OnAudioChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_uiReady && !_applyingConfig) RefreshExport();
    }

    private void OnSliceChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_uiReady && !_applyingConfig) RefreshExport();
    }

    private string CurrentAudioMode => (AudioBox.SelectedItem as AudioOption)?.Value ?? "first";

    /// <summary>Rebuilds the audio menu for the recordings on the timeline.</summary>
    private void RefreshAudioOptions()
    {
        if (AudioBox is null) return;

        var tracks = _project is { AudioTracks.Count: > 0 } project
            ? project.AudioTracks
            : _media?.AudioTracks ?? new List<AudioTrack>();
        var clips = _project?.Clips.Count ?? 0;
        var chosen = (AudioBox.SelectedItem as AudioOption)?.Value;
        var options = new List<AudioOption>();

        if (tracks.Count > 0)
        {
            options.Add(new AudioOption { Value = "first", Label = $"Track 1 — {Batch.DescribeTrack(tracks[0], 0)}" });
            for (var i = 1; i < tracks.Count; i++)
                options.Add(new AudioOption { Value = $"track:{tracks[i].Index}", Label = $"Track {i + 1} — {Batch.DescribeTrack(tracks[i], i)}" });

            if (clips > 1 || chosen == "clip")
                options.Add(new AudioOption { Value = "clip", Label = "Each recording's own track" });
            if (tracks.Count > 1)
            {
                options.Add(new AudioOption { Value = "all", Label = $"All {tracks.Count} tracks in one file" });
                options.Add(new AudioOption { Value = "both", Label = $"Every track as its own file ({tracks.Count} runs)" });
            }
        }

        AudioBox.ItemsSource = options;
        AudioBox.SelectedItem = options.FirstOrDefault(option => option.Value == chosen) ?? options.FirstOrDefault();
        AudioSection.Visibility = tracks.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        RefreshTrackFolderRows();

        if (_uiReady && !_applyingConfig) RefreshExport();
    }

    /// <summary>
    /// One default folder row per audio track. The choice is saved in settings
    /// and picked up by the batch builder when that track is exported on its
    /// own or as part of "every track as its own file".
    /// </summary>
    private void RefreshTrackFolderRows()
    {
        if (TrackFolderRows is null) return;

        var tracks = _project is { AudioTracks.Count: > 0 } project
            ? project.AudioTracks
            : _media?.AudioTracks ?? new List<AudioTrack>();

        TrackFolderRows.Children.Clear();
        TrackFolderSection.Visibility = tracks.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        if (tracks.Count < 2) return;

        for (var i = 0; i < tracks.Count; i++)
        {
            var track = tracks[i];
            var key = track.Index.ToString(CultureInfo.InvariantCulture);
            var block = new StackPanel { Margin = new Thickness(0, i == 0 ? 0 : 8, 0, 0) };
            block.Children.Add(new TextBlock
            {
                Text = $"Track {i + 1} — {Batch.DescribeTrack(track, i)}",
                Style = (Style)FindResource("DimText"),
                TextTrimming = TextTrimming.CharacterEllipsis,
            });

            var grid = new Grid { Margin = new Thickness(0, 4, 0, 0) };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            Settings.Current.TrackOutDirs.TryGetValue(key, out var current);
            var box = new TextBox { Text = current ?? "", Height = 26, VerticalContentAlignment = VerticalAlignment.Center };
            box.LostFocus += (_, _) => SaveTrackOutDir(key, box.Text);
            box.KeyDown += (_, args) =>
            {
                if (args.Key != Key.Enter) return;
                SaveTrackOutDir(key, box.Text);
                args.Handled = true;
            };
            Grid.SetColumn(box, 0);
            grid.Children.Add(box);

            var browse = new Button
            {
                Content = "Browse",
                Style = (Style)FindResource("BtnSm"),
                Margin = new Thickness(6, 0, 0, 0),
            };
            browse.Click += (_, _) =>
            {
                var initial = Directory.Exists(box.Text) ? box.Text
                    : box.Text.Trim().Length > 0 ? box.Text.Trim()
                    : Settings.Current.LastDir;
                var dialog = Pickers.Folder($"Choose the default folder for audio track {i + 1}", initial);
                if (dialog.ShowDialog(this) != true) return;
                box.Text = dialog.FolderName;
                SaveTrackOutDir(key, box.Text);
            };
            Grid.SetColumn(browse, 1);
            grid.Children.Add(browse);

            block.Children.Add(grid);
            TrackFolderRows.Children.Add(block);
        }
    }

    private static void SaveTrackOutDir(string key, string value)
    {
        Settings.Current.TrackOutDirs ??= new Dictionary<string, string>();
        var dir = value.Trim();
        if (dir.Length == 0) Settings.Current.TrackOutDirs.Remove(key);
        else Settings.Current.TrackOutDirs[key] = dir;
        Settings.Save();
    }

    /// <summary>Updates the whole panel from the controls, as ExportPanel re-renders.</summary>
    private void RefreshExport()
    {
        if (ExportBody is null || !_uiReady) return;

        var open = _media is not null;
        ExportEmpty.Visibility = open ? Visibility.Collapsed : Visibility.Visible;
        ExportBody.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        if (!open) return;

        var mode = ModeIndex;
        var single = OutputIsSingle;
        var accent = (Brush)FindResource("Accent");
        var plain = (Brush)FindResource("Text");
        ModeLosslessLabel.Foreground = mode == 0 ? accent : plain;
        ModeSmartLabel.Foreground = mode == 1 ? accent : plain;
        ModeEncodeLabel.Foreground = mode == 2 ? accent : plain;
        var transition = Math.Clamp(TransitionBox.SelectedIndex, 0, TransitionLabels.Length - 1);
        var tracks = _project is { AudioTracks.Count: > 0 } project
            ? project.AudioTracks
            : _media?.AudioTracks ?? new List<AudioTrack>();
        var clips = _project?.Clips.Count ?? 0;
        var audioRuns = CurrentAudioMode == "both" && tracks.Count > 1 ? tracks.Count : 1;

        LosslessHint.Visibility = mode == 0 ? Visibility.Visible : Visibility.Collapsed;

        OutputSeparate.Tag = single ? null : "active";
        OutputSingle.Tag = single ? "active" : null;
        OutputHint.Text = single
            ? "Every cut is written and joined into one file in a single stream-copy pass — no second workflow, and audio cannot drift between parts."
            : "Every cut becomes its own file. A cut that spans two recordings is still cut and joined in one pass.";

        TransitionBox.IsEnabled = single;
        ScopeBox.IsEnabled = single && transition != 0;
        TransitionSecondsBox.IsEnabled = single && transition != 0;
        TransitionHint.Text = !single
            ? "Transitions apply to a merged export — separate files have no join to soften."
            : transition == 0
                ? "Each cut lands on the join exactly. Lossless cuts still snap to the nearest keyframe."
                : $"{(transition is 2 or 3 ? $"A {(transition == 3 ? "blur dissolve" : "soft wipe")} overlaps the two sides, so the result gets shorter by {TransitionLengthLabels[Math.Clamp(TransitionSecondsBox.SelectedIndex, 0, 3)]} at every cut it touches. " : "A fade to black does not change the length. ")}The opening and closing frames always fade through black. " +
                  "The split second either side of each point is re-encoded; everything else is still copied, so a long export stays near its current speed.";

        AudioSection.Visibility = tracks.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        AudioHint.Text = CurrentAudioMode == "clip"
            ? "Every recording exports the track picked beside it in the Clips list, so a two-track capture and a six-track OBS file can each keep the right one."
            : audioRuns > 1
                ? $"The project is queued {audioRuns} times, once per track, with the track name added to each file."
                : "Only the selected audio track is written to the output. Other tracks are dropped.";

        FormatSection.Visibility = mode == 2 ? Visibility.Visible : Visibility.Collapsed;
        ContainerSection.Visibility = mode == 2 ? Visibility.Collapsed : Visibility.Visible;
        KeepExtrasHint.Text = KeepExtrasBox.IsChecked == true
            ? "Subtitle tracks are copied as-is and every kept fragment becomes a chapter named after it. Matroska only: other containers cannot hold subtitles without converting them, so the export falls back to picture and audio only."
            : "Subtitle tracks and chapter marks are dropped. Nothing else changes either way.";

        var slicing = Math.Clamp(SliceBox.SelectedIndex, 0, 2);
        SlicePartsRow.Visibility = slicing == 1 ? Visibility.Visible : Visibility.Collapsed;
        SliceMinutesRow.Visibility = slicing == 2 ? Visibility.Visible : Visibility.Collapsed;
        SliceHint.Visibility = slicing == 0 ? Visibility.Collapsed : Visibility.Visible;
        SliceHint.Text = $"Each part becomes its own queued job and its own file, named “{{name}} - part 01”. Parts follow the kept timeline, so cut fragments stay cut.";

        var projectName = _project?.Name ?? "";
        NameHint.Text = (projectName.Length > 0
            ? $"A merged file is named “{projectName}”."
            : "A merged file is named after the first recording.") +
            " An index is added only when exporting separate files or slicing the result.";

        var segments = _project?.Segments ?? new List<Segment>();
        var kept = segments.Where(segment => segment.Enabled).ToList();
        var total = kept.Sum(segment => segment.End - segment.Start);
        var files = slicing switch
        {
            1 => $"{ParseInt(SlicePartsBox.Text, 4)} parts",
            2 => "timed parts",
            _ => single ? "1 file" : $"{kept.Count} files",
        };

        ExportSummary.Inlines.Clear();
        ExportSummary.Inlines.Add(new Run(kept.Count.ToString(CultureInfo.InvariantCulture)) { FontWeight = FontWeights.SemiBold });
        ExportSummary.Inlines.Add(new Run(
            $" cut{(kept.Count == 1 ? "" : "s")} · {Timecode.Format(total, Fps)} · {files}" +
            (audioRuns > 1 ? $" × {audioRuns} audio" : "") +
            (clips > 1 ? $" · {clips} recordings joined" : "")));

        ExportModeBlurb.Text = mode switch
        {
            0 => "Streams are copied, never re-encoded. Instant, exact quality, cuts land on keyframes.",
            1 => "Copy everywhere it can, re-encode only the cuts that fall inside a GOP. Frame accurate, still fast.",
            _ => "Every frame is encoded with the chosen format. Use when you need a new codec or exact cuts.",
        };

        // Transitions and re-encodes rebuild picture, which is when colour tags matter.
        var reencodes = mode != 0 || (single && transition != 0);
        var hdr = _medias.Where(media => media.Video is { IsHdr: true }).ToList();
        HdrWarning.Visibility = hdr.Count > 0 && reencodes ? Visibility.Visible : Visibility.Collapsed;
        if (hdr.Count > 0 && reencodes)
        {
            var names = string.Join(", ", hdr.Select(media =>
                $"{Path.GetFileNameWithoutExtension(media.Name)} ({HdrKind(media.Video)})"));
            HdrWarning.Inlines.Clear();
            HdrWarning.Inlines.Add(new Run(hdr.Count == 1 ? "One recording is HDR" : $"{hdr.Count} recordings are HDR")
            {
                FontWeight = FontWeights.SemiBold,
            });
            HdrWarning.Inlines.Add(new Run(
                $" {names}. This export re-encodes picture. CrossCut carries the source colour tags across but does not tone-map, " +
                "so the result stays HDR: right on an HDR display, washed out on an SDR one. Lossless copy leaves the original frames untouched."));
        }
    }

    /// <summary>
    /// The container the recording itself uses, so "Same as source" writes the
    /// same kind of file it read instead of forcing the preset's MP4 on it.
    /// </summary>
    private string SourceContainer(Preset? preset = null)
    {
        var path = _project?.Clips.FirstOrDefault(clip => clip.Path.Length > 0)?.Path
                   ?? (_media is { Path.Length: > 0 } media ? media.Path : "");
        if (path.Length > 0) return Exporter.LosslessExt(path);

        return (preset ?? ExportPreset?.Current ?? Presets.Get(_export.PresetId)).Ext;
    }

    private static string HdrKind(VideoStream? video)
    {
        if (video is null) return "HDR";
        if (video.ColorTransfer.Contains("2084", StringComparison.OrdinalIgnoreCase)) return "HDR10";
        if (video.ColorTransfer.Contains("arib-std-b67", StringComparison.OrdinalIgnoreCase)) return "HLG";
        return "HDR";
    }

    private ExportConfig ReadConfig()
    {
        var preset = ExportPreset?.Current ?? Presets.Get(_export.PresetId);
        var options = ExportPreset?.Options.Clone() ?? Presets.DefaultOptions(preset, "auto");
        var mode = ModeIndex;
        var single = OutputIsSingle;

        return new ExportConfig
        {
            Mode = mode switch { 0 => "lossless", 1 => "smart", _ => "encode" },
            Output = single ? "single" : "separate",
            PresetId = preset.Id,
            PresetLabel = preset.Label,
            PresetExt = preset.Ext,
            Options = options,
            Container = mode == 2
                ? preset.Ext
                : ContainerBox.SelectedIndex switch
                {
                    1 => "mp4",
                    2 => "mkv",
                    3 => "mov",
                    4 => "ts",
                    _ => SourceContainer(preset),
                },
            NameTemplate = TemplateBox.Text.Trim().Length > 0 ? TemplateBox.Text.Trim() : "{name}",
            OutDir = OutDirBox.Text.Trim(),
            Overwrite = OverwriteBox.IsChecked == true,
            AudioMode = CurrentAudioMode,
            Faststart = FaststartBox.IsChecked == true,
            KeepExtras = KeepExtrasBox.IsChecked == true,
            Transition = transition(),
            TransitionScope = ScopeBox.SelectedIndex switch { 1 => "joins", 2 => "ends", _ => "both" },
            TransitionSeconds = TransitionLengths[Math.Clamp(TransitionSecondsBox.SelectedIndex, 0, 3)],
            SliceMode = SliceBox.SelectedIndex switch { 1 => "parts", 2 => "duration", _ => "none" },
            SliceParts = ParseInt(SlicePartsBox.Text, 4),
            SliceMinutes = ParseDouble(SliceMinutesBox.Text, 120),
        };

        string transition()
        {
            var index = Math.Clamp(TransitionBox.SelectedIndex, 0, 3);
            return index switch { 1 => "dip", 2 => "wipe", 3 => "blur", _ => "none" };
        }
    }

    private static int ParseInt(string text, int fallback) =>
        int.TryParse(text, NumberStyles.Any, CultureInfo.InvariantCulture, out var value) && value > 0 ? value : fallback;

    private static double ParseDouble(string text, double fallback) =>
        double.TryParse(text, NumberStyles.Any, CultureInfo.InvariantCulture, out var value) && value > 0 ? value : fallback;

    /// <summary>Accepts zero, which an audio offset has to allow.</summary>
    private static double ParseDouble(string text, double fallback, bool allowZero) =>
        allowZero && double.TryParse(text, NumberStyles.Any, CultureInfo.InvariantCulture, out var value)
            ? value
            : ParseDouble(text, fallback);

    private void OnBrowseOutDir(object sender, RoutedEventArgs e)
    {
        var dialog = Pickers.Folder("Where should exports go?",
            Directory.Exists(OutDirBox.Text) ? OutDirBox.Text : Settings.Current.LastDir);

        if (dialog.ShowDialog(this) == true) OutDirBox.Text = dialog.FolderName;
    }

    /// <summary>Writes the current panel to a portable `.crosscut-preset.json`.</summary>
    private void OnSavePreset(object sender, RoutedEventArgs e)
    {
        var config = ReadConfig();
        var baseName = new string((config.PresetLabel.Length > 0 ? config.PresetLabel : "crosscut")
            .Select(character => char.IsLetterOrDigit(character) || character is '.' or '-' or '_' ? character : '-')
            .ToArray());

        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Save export preset",
            Filter = "CrossCut preset (*.crosscut-preset.json)|*.json|JSON (*.json)|*.json|All files (*.*)|*.*",
            FileName = $"{baseName}.crosscut-preset.json",
            DefaultExt = ".json",
            AddExtension = true,
        };
        if (dialog.ShowDialog(this) != true) return;

        try
        {
            var file = new
            {
                app = "crosscut",
                kind = "export-preset",
                version = 1,
                savedAt = DateTimeOffset.Now,
                name = config.PresetLabel,
                config,
            };
            File.WriteAllText(dialog.FileName, JsonSerializer.Serialize(file, new JsonSerializerOptions
            {
                PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
                WriteIndented = true,
            }));
            FooterLabel.Status = "Export preset saved";
        }
        catch (Exception ex)
        {
            FooterLabel.Status = $"Could not save that preset: {ex.Message}";
        }
    }

    private void OnLoadPreset(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Load export preset",
            Filter = "CrossCut preset (*.json)|*.json|All files (*.*)|*.*",
            CheckFileExists = true,
        };
        if (dialog.ShowDialog(this) != true) return;

        try
        {
            var root = JsonNode.Parse(File.ReadAllText(dialog.FileName)) as JsonObject;
            if (root?["app"]?.GetValue<string>() != "crosscut" ||
                root["kind"]?.GetValue<string>() != "export-preset" ||
                root["config"] is not JsonObject configNode)
            {
                throw new InvalidOperationException("That is not a CrossCut preset file");
            }

            var loaded = configNode.Deserialize<ExportConfig>(new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true,
            }) ?? throw new InvalidOperationException("That preset has no settings");

            // Folder and name pattern belong to this machine, not the preset.
            loaded.OutDir = OutDirBox.Text;
            loaded.NameTemplate = TemplateBox.Text;
            ApplyExportConfig(loaded);
            FooterLabel.Status = "Export preset loaded";
        }
        catch (Exception ex)
        {
            FooterLabel.Status = $"Could not load that preset: {ex.Message}";
        }
    }

    private void OnAddToQueue(object sender, RoutedEventArgs e) => EnqueueExport(StartNowBox.IsChecked == true);

    private void EnqueueExport(bool start)
    {
        if (_project is null)
        {
            FooterLabel.Status = "Open a recording first.";
            return;
        }

        if (!_project.Kept.Any())
        {
            FooterLabel.Status = "Nothing is kept, so there is nothing to export.";
            return;
        }

        try
        {
            _export = ReadConfig();
            _project.Export = JsonSerializer.SerializeToNode(_export) as JsonObject ?? new JsonObject();

            var jobs = Batch.BuildJobs(_project, _export, _media?.AudioTracks);
            if (jobs.Count == 0)
            {
                FooterLabel.Status = "Nothing to queue.";
                return;
            }

            foreach (var (label, request) in jobs) _queue.Add(label, request);

            if (start) _queue.Start();

            FooterLabel.Status = $"{jobs.Count} job{(jobs.Count == 1 ? "" : "s")} queued";
            RenderQueue();
        }
        catch (Exception ex)
        {
            FooterLabel.Status = $"Could not queue that export: {ex.Message}";
        }
    }

    // ---- tools: analyse / convert / join / sync ----------------------------

    private void SetupToolsPanels()
    {
        AnalyzeNoiseBox.ItemsSource = new[] { "-25 dB", "-30 dB", "-35 dB", "-40 dB", "-45 dB", "-50 dB" };
        AnalyzeNoiseBox.SelectedItem = "-35 dB";

        AnalyzeMinSilenceBox.ItemsSource = new[] { "0.5s", "1s", "1.5s", "2s", "3s", "5s", "10s", "30s", "60s" };
        AnalyzeMinSilenceBox.SelectedItem = "1.5s";

        AnalyzeMinBlackBox.ItemsSource = new[] { "0.2s", "0.5s", "1s", "2s", "5s" };
        AnalyzeMinBlackBox.SelectedItem = "0.5s";

        SyncContainerBox.ItemsSource = new[] { "MKV", "MP4", "MOV" };
        SyncContainerBox.SelectedIndex = 0;

        ConvertDirBox.Text = Settings.Current.OutDir;
        JoinDirBox.Text = Settings.Current.OutDir;
        SyncDirBox.Text = Settings.Current.OutDir;

        ConvertPreset.Changed += () =>
        {
            ConvertSummary.Text = $"{_convertFiles.Count} file{(_convertFiles.Count == 1 ? "" : "s")} → {ConvertPreset.Current.Label}";
        };

        JoinPreset.Changed += () =>
        {
            if (JoinCopy.Tag as string == "active") return;
            JoinExtHint.Text = $"Output extension: .{JoinPreset.Current.Ext}";
        };

        JoinExtHint.Text = $"Output extension: .{JoinPreset.Current.Ext}";

        RenderConvert();
        RenderJoin();
        RenderAnalyze();
        RenderSyncFiles();
        RefreshModeCardLabels();
    }

    /// <summary>Electron colours the active mode card's label with the accent.</summary>
    private void RefreshModeCardLabels()
    {
        var accent = (Brush)FindResource("Accent");
        var plain = (Brush)FindResource("Text");

        AnalyzeSilenceLabel.Foreground = AnalyzeSilence.Tag as string == "active" ? accent : plain;
        AnalyzeBlackLabel.Foreground = AnalyzeBlack.Tag as string == "active" ? accent : plain;
        AnalyzeSceneLabel.Foreground = AnalyzeScene.Tag as string == "active" ? accent : plain;
        SyncCopyLabel.Foreground = SyncCopy.Tag as string == "active" ? accent : plain;
        SyncStretchLabel.Foreground = SyncStretch.Tag as string == "active" ? accent : plain;
        SyncTrimLabel.Foreground = SyncTrim.Tag as string == "active" ? accent : plain;
    }

    private static string ShortPath(string path, int length)
    {
        if (path.Length <= length) return path;

        var file = Path.GetFileName(path);
        var parent = Path.GetFileName(Path.GetDirectoryName(path) ?? "");
        var compact = parent.Length > 0 ? $"{parent}\\{file}" : file;
        if (compact.Length + 1 <= length) return "…\\" + compact;
        return file.Length <= length ? file : "…" + file[^(length - 1)..];
    }

    private void ShowToolsError(TextBlock target, string message)
    {
        target.Text = message;
        target.Visibility = message.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    // -- analyse --------------------------------------------------------------

    private string AnalyzeKindLabel => _analyzeKind switch
    {
        "black" => "black frames",
        "scene" => "scene changes",
        _ => "silence",
    };

    private void OnAnalyzeKind(object sender, RoutedEventArgs e)
    {
        if (sender is not Button picked) return;

        _analyzeKind = picked.Name switch
        {
            "AnalyzeBlack" => "black",
            "AnalyzeScene" => "scene",
            _ => "silence",
        };

        foreach (var button in new[] { AnalyzeSilence, AnalyzeBlack, AnalyzeScene })
            button.Tag = button == picked ? "active" : null;
        RefreshModeCardLabels();

        AnalyzeSilenceFields.Visibility = _analyzeKind == "silence" ? Visibility.Visible : Visibility.Collapsed;
        AnalyzeBlackFields.Visibility = _analyzeKind == "black" ? Visibility.Visible : Visibility.Collapsed;
        AnalyzeSceneFields.Visibility = _analyzeKind == "scene" ? Visibility.Visible : Visibility.Collapsed;

        if (!_uiReady) return;
        AnalyzeRunButton.Content = $"Analyse {AnalyzeKindLabel}";
        RenderAnalyze();
    }

    private void OnAnalyzeSensitivity(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (AnalyzeSensitivityValue is not null)
            AnalyzeSensitivityValue.Text = e.NewValue.ToString("0.00", CultureInfo.InvariantCulture);
    }

    private void OnAnalyzeRun(object sender, RoutedEventArgs e)
    {
        if (_media is null)
        {
            ShowToolsError(AnalyzeError, "Open a clip first");
            return;
        }

        var minSilence = ParseDouble((AnalyzeMinSilenceBox.SelectedItem as string)?.TrimEnd('s') ?? "", 1.5, allowZero: false);
        var minBlack = ParseDouble((AnalyzeMinBlackBox.SelectedItem as string)?.TrimEnd('s') ?? "", 0.5, allowZero: false);

        var request = new AnalyzeRequest
        {
            Source = _media.Path,
            Kind = _analyzeKind,
            NoiseDb = ParseDouble((AnalyzeNoiseBox.SelectedItem as string)?.Replace(" dB", "") ?? "", -35, allowZero: true),
            MinDuration = _analyzeKind == "black" ? minBlack : minSilence,
            Threshold = AnalyzeSensitivity.Value,
        };

        _analyzeJob = _queue.AddAnalyze(
            $"{Path.GetFileNameWithoutExtension(_media.Path)} · analyse {AnalyzeKindLabel}", request);
        _queue.Start();
        ShowToolsError(AnalyzeError, "");
        RenderAnalyze();
    }

    private void OnAnalyzeLog(object sender, RoutedEventArgs e)
    {
        if (_analyzeJob is null) return;
        ShowLog(_analyzeJob);
    }

    private void RenderAnalyze()
    {
        if (AnalyzeBody is null) return;

        var open = _media is not null;
        AnalyzeEmpty.Visibility = open ? Visibility.Collapsed : Visibility.Visible;
        AnalyzeBody.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        if (!open) return;

        var job = _analyzeJob;
        if (job is not null && job.Analyze?.Source != _media!.Path) job = null;

        var running = job is { Status: JobStatus.Running or JobStatus.Queued };
        AnalyzeRunButton.IsEnabled = !running;
        AnalyzeRunButton.Content = running
            ? $"Analysing… {Math.Round(job!.Progress)}%"
            : $"Analyse {AnalyzeKindLabel}";

        if (job is { Status: JobStatus.Error })
            ShowToolsError(AnalyzeError, job.Error);
        else if (job is not { Status: JobStatus.Running or JobStatus.Queued })
            ShowToolsError(AnalyzeError, "");

        var result = job is { Status: JobStatus.Done } ? job.Analysis : null;
        AnalyzeResults.Visibility = result is null ? Visibility.Collapsed : Visibility.Visible;
        if (result is null) return;

        AnalyzeCounts.Children.Clear();
        AnalyzeCounts.ColumnDefinitions.Clear();

        var stats = new List<(string Value, string Label)>();
        if (result.Kind == "silence")
        {
            stats.Add((result.Silences.Count.ToString(CultureInfo.InvariantCulture), "silences"));
            stats.Add((result.Speech.Count.ToString(CultureInfo.InvariantCulture), "speech blocks"));
        }
        else if (result.Kind == "black")
        {
            stats.Add((result.Black.Count.ToString(CultureInfo.InvariantCulture), "black spans"));
        }
        else
        {
            stats.Add((result.Scenes.Count.ToString(CultureInfo.InvariantCulture), "scene cuts"));
        }

        for (var i = 0; i < stats.Count + 1; i++)
            AnalyzeCounts.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        for (var i = 0; i < stats.Count; i++)
        {
            var card = new StackPanel { Margin = new Thickness(0, 0, 6, 0) };
            card.Children.Add(new TextBlock
            {
                Text = stats[i].Value,
                FontSize = 20,
                FontWeight = FontWeights.SemiBold,
            });
            card.Children.Add(new TextBlock
            {
                Text = stats[i].Label,
                FontSize = 10.5,
                Foreground = (Brush)FindResource("Muted"),
            });

            Grid.SetColumn(card, i);
            AnalyzeCounts.Children.Add(card);
        }

        var hasSpeech = result.Kind == "silence" && result.Speech.Count > 0;
        AnalyzeSpeechActions.Visibility = hasSpeech ? Visibility.Visible : Visibility.Collapsed;
        AnalyzeBlackActions.Visibility = result.Kind == "black" && result.Black.Count > 0
            ? Visibility.Visible
            : Visibility.Collapsed;
        AnalyzeSceneActions.Visibility = result.Kind == "scene" && result.Scenes.Count > 0
            ? Visibility.Visible
            : Visibility.Collapsed;

        if (result.Kind == "scene")
            AnalyzeChaptersButton.Content = $"Split into {result.Scenes.Count + 1} chapters";

        if (hasSpeech)
        {
            AnalyzeSpeechHint.Text =
                $"First speech starts at {Timecode.Short(result.Speech[0].Start)}, last ends at " +
                $"{Timecode.Short(result.Speech[^1].End)}. Segments replace the current cut list.";
        }
    }

    private void ApplyAnalyzeSegments(IEnumerable<Segment> segments)
    {
        if (_project is null) return;

        PushUndo();
        _project.Segments = Project.Normalize(segments.ToList(), _project.Duration);
        _selected = _project.Segments.FirstOrDefault(s => s.Enabled);
        _selectedMarker = -1;
        AfterEdit();

        FooterLabel.Status = $"Cut list replaced · {_project.Segments.Count(s => s.Enabled)} fragment(s) kept";
    }

    private void OnKeepSpeech(object sender, RoutedEventArgs e)
    {
        var result = _analyzeJob?.Analysis;
        if (result is null || result.Kind != "silence") return;

        ApplyAnalyzeSegments(result.Speech.Select((block, index) => new Segment
        {
            Start = block.Start,
            End = block.End,
            Enabled = true,
            Label = $"Keep {index + 1}",
        }));
    }

    private void OnTrimToSpeech(object sender, RoutedEventArgs e)
    {
        var result = _analyzeJob?.Analysis;
        if (result is null || result.Speech.Count == 0) return;

        ApplyAnalyzeSegments(new[]
        {
            new Segment
            {
                Start = result.Speech[0].Start,
                End = result.Speech[^1].End,
                Enabled = true,
                Label = "Trimmed",
            },
        });
    }

    private void OnMarkSilences(object sender, RoutedEventArgs e)
    {
        var result = _analyzeJob?.Analysis;
        if (result is null) return;

        ApplyAnalyzeSegments(result.Silences.Select((span, index) => new Segment
        {
            Start = span.Start,
            End = span.End,
            Enabled = true,
            Label = $"Silence {index + 1}",
        }));
    }

    private void OnRemoveBlack(object sender, RoutedEventArgs e)
    {
        var result = _analyzeJob?.Analysis;
        if (result is null) return;

        var sorted = result.Black.OrderBy(span => span.Start).ToList();
        var kept = new List<Segment>();
        var cursor = 0d;
        var index = 1;

        foreach (var span in sorted)
        {
            if (span.Start - cursor > 0.2)
                kept.Add(new Segment { Start = cursor, End = span.Start, Enabled = true, Label = $"Keep {index}" });

            cursor = Math.Max(cursor, span.End);
            index++;
        }

        if (result.Duration - cursor > 0.2)
            kept.Add(new Segment { Start = cursor, End = result.Duration, Enabled = true, Label = $"Keep {index}" });

        ApplyAnalyzeSegments(kept);
    }

    private void OnMarkBlack(object sender, RoutedEventArgs e)
    {
        var result = _analyzeJob?.Analysis;
        if (result is null) return;

        ApplyAnalyzeSegments(result.Black.Select((span, index) => new Segment
        {
            Start = span.Start,
            End = span.End,
            Enabled = true,
            Label = $"Black {index + 1}",
        }));
    }

    private void OnSplitChapters(object sender, RoutedEventArgs e)
    {
        var result = _analyzeJob?.Analysis;
        if (result is null) return;

        var points = new List<double> { 0 };
        points.AddRange(result.Scenes);
        points.Add(result.Duration);

        var segments = new List<Segment>();
        for (var i = 0; i < points.Count - 1; i++)
        {
            segments.Add(new Segment
            {
                Start = points[i],
                End = points[i + 1],
                Enabled = true,
                Label = $"Chapter {i + 1}",
            });
        }

        ApplyAnalyzeSegments(segments);
    }

    // -- convert --------------------------------------------------------------

    private void OnConvertAdd(object sender, RoutedEventArgs e)
    {
        var dialog = Pickers.Media("Add files to convert", Settings.Current.LastDir, multiple: true);
        if (dialog.ShowDialog(this) != true) return;

        foreach (var file in dialog.FileNames)
            if (!_convertFiles.Contains(file, StringComparer.OrdinalIgnoreCase))
                _convertFiles.Add(file);

        Settings.Current.LastDir = Path.GetDirectoryName(dialog.FileName) ?? Settings.Current.LastDir;
        RenderConvert();
    }

    private void RenderConvert()
    {
        if (ConvertFiles is null) return;

        ConvertFiles.Children.Clear();
        ConvertEmpty.Visibility = _convertFiles.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        ConvertQueueButton.IsEnabled = _convertFiles.Count > 0;
        ConvertSummary.Text = $"{_convertFiles.Count} file{(_convertFiles.Count == 1 ? "" : "s")} → {ConvertPreset.Current.Label}";

        foreach (var file in _convertFiles)
        {
            var row = new Grid { Margin = new Thickness(0, 0, 0, 3) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var link = new Button
            {
                Style = (Style)FindResource("LinkButton"),
                Content = ShortPath(file, 40),
                ToolTip = file,
                HorizontalAlignment = HorizontalAlignment.Left,
            };
            var path = file;
            link.Click += async (_, _) => await OpenPathAsync(path);
            Grid.SetColumn(link, 0);
            row.Children.Add(link);

            var remove = new Button
            {
                Style = (Style)FindResource("IconBtn"),
                Content = "✕",
                Width = 22,
                Height = 22,
                ToolTip = "Remove",
            };
            remove.Click += (_, _) =>
            {
                _convertFiles.Remove(path);
                RenderConvert();
            };
            Grid.SetColumn(remove, 1);
            row.Children.Add(remove);

            ConvertFiles.Children.Add(row);
        }
    }

    private void OnConvertBrowse(object sender, RoutedEventArgs e)
    {
        var dialog = Pickers.Folder("Choose output folder",
            Directory.Exists(ConvertDirBox.Text) ? ConvertDirBox.Text : Settings.Current.LastDir);

        if (dialog.ShowDialog(this) == true) ConvertDirBox.Text = dialog.FolderName;
    }

    private async void OnConvertQueue(object sender, RoutedEventArgs e)
    {
        if (_convertFiles.Count == 0)
        {
            FooterLabel.Status = "Add at least one file";
            return;
        }

        var preset = ConvertPreset.Current;
        var folder = ConvertDirBox.Text.Trim();
        var destination = ConvertSubfolderBox.IsChecked == true ? Path.Combine(folder, "converted") : folder;
        var queued = 0;

        foreach (var file in _convertFiles.ToList())
        {
            MediaInfo info;
            try
            {
                info = await Probe.ReadAsync(file);
            }
            catch (Exception ex)
            {
                FooterLabel.Status = $"{Path.GetFileName(file)}: {ex.Message}";
                continue;
            }

            var request = new ExportRequest
            {
                Name = Path.GetFileNameWithoutExtension(file),
                Clips = new List<ClipRef> { new() { Path = file, Offset = 0, Duration = info.Duration } },
                Duration = info.Duration,
                Segments = new List<Segment> { new() { Start = 0, End = info.Duration, Enabled = true } },
                AudioTracks = info.AudioTracks,
                Mode = "encode",
                Preset = preset.Id,
                Container = preset.Ext,
                OutDir = destination,
                NameTemplate = "{name}",
                AudioTrack = "first",
                Options = ConvertPreset.Options.Clone(),
            };

            _queue.Add($"{Path.GetFileNameWithoutExtension(file)} · {preset.Label}", request);
            queued++;
        }

        if (ConvertStartBox.IsChecked == true) _queue.Start();

        _convertFiles.Clear();
        RenderConvert();
        FooterLabel.Status = $"{queued} file{(queued == 1 ? "" : "s")} queued to convert";
    }

    // -- join -----------------------------------------------------------------

    private void OnJoinAdd(object sender, RoutedEventArgs e)
    {
        var dialog = Pickers.Media("Add files to join", Settings.Current.LastDir, multiple: true);
        if (dialog.ShowDialog(this) != true) return;

        var before = _joinFiles.Count;
        foreach (var file in dialog.FileNames)
            if (!_joinFiles.Contains(file, StringComparer.OrdinalIgnoreCase))
                _joinFiles.Add(file);

        if (before == 0 && _joinFiles.Count == 1)
            JoinNameBox.Text = Path.GetFileNameWithoutExtension(_joinFiles[0]);

        Settings.Current.LastDir = Path.GetDirectoryName(dialog.FileName) ?? Settings.Current.LastDir;
        RenderJoin();
    }

    private void RenderJoin()
    {
        if (JoinFiles is null) return;

        JoinFiles.Children.Clear();
        JoinEmpty.Visibility = _joinFiles.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        JoinQueueButton.IsEnabled = _joinFiles.Count >= 2;
        JoinSummary.Text = $"{_joinFiles.Count} file{(_joinFiles.Count == 1 ? "" : "s")} joined into one";

        for (var i = 0; i < _joinFiles.Count; i++)
        {
            var file = _joinFiles[i];
            var index = i;

            var row = new Grid { Margin = new Thickness(0, 0, 0, 3) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var number = new TextBlock
            {
                Text = (index + 1).ToString("00", CultureInfo.InvariantCulture),
                Style = (Style)FindResource("MonoText"),
                Margin = new Thickness(0, 0, 6, 0),
                VerticalAlignment = VerticalAlignment.Center,
            };
            Grid.SetColumn(number, 0);
            row.Children.Add(number);

            var label = new TextBlock
            {
                Text = ShortPath(file, 34),
                ToolTip = file,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
            };
            Grid.SetColumn(label, 1);
            row.Children.Add(label);

            var buttons = new StackPanel { Orientation = Orientation.Horizontal };

            void AddButton(string text, string tip, bool enabled, Action action)
            {
                var button = new Button
                {
                    Style = (Style)FindResource("IconBtn"),
                    Content = text,
                    ToolTip = tip,
                    Width = 22,
                    Height = 22,
                    IsEnabled = enabled,
                };
                button.Click += (_, _) => action();
                buttons.Children.Add(button);
            }

            AddButton("▴", "Move up", index > 0, () =>
            {
                (_joinFiles[index - 1], _joinFiles[index]) = (_joinFiles[index], _joinFiles[index - 1]);
                RenderJoin();
            });

            AddButton("▾", "Move down", index < _joinFiles.Count - 1, () =>
            {
                (_joinFiles[index + 1], _joinFiles[index]) = (_joinFiles[index], _joinFiles[index + 1]);
                RenderJoin();
            });

            AddButton("✕", "Remove", true, () =>
            {
                _joinFiles.RemoveAt(index);
                RenderJoin();
            });

            Grid.SetColumn(buttons, 2);
            row.Children.Add(buttons);

            JoinFiles.Children.Add(row);
        }
    }

    private void OnJoinStrategy(object sender, RoutedEventArgs e)
    {
        if (sender is not Button picked) return;

        foreach (var button in new[] { JoinAuto, JoinCopy, JoinEncode })
            button.Tag = button == picked ? "active" : null;

        JoinFormat.Visibility = JoinCopy.Tag as string == "active" ? Visibility.Collapsed : Visibility.Visible;
        var copy = JoinCopy.Tag as string == "active";
        JoinExtHint.Text = copy ? "" : $"Output extension: .{JoinPreset.Current.Ext}";
        JoinExtHint.Visibility = copy ? Visibility.Collapsed : Visibility.Visible;
    }

    private void OnJoinBrowse(object sender, RoutedEventArgs e)
    {
        var dialog = Pickers.Folder("Choose output folder",
            Directory.Exists(JoinDirBox.Text) ? JoinDirBox.Text : Settings.Current.LastDir);

        if (dialog.ShowDialog(this) == true) JoinDirBox.Text = dialog.FolderName;
    }

    private void OnJoinQueue(object sender, RoutedEventArgs e)
    {
        if (_joinFiles.Count < 2)
        {
            FooterLabel.Status = "Add at least two files to join";
            return;
        }

        var strategy = JoinCopy.Tag as string == "active" ? "copy"
            : JoinEncode.Tag as string == "active" ? "encode"
            : "auto";

        var request = new ConcatRequest
        {
            Files = _joinFiles.ToList(),
            Strategy = strategy,
            Preset = JoinPreset.PresetId,
            Options = JoinPreset.Options.Clone(),
            Name = JoinNameBox.Text.Trim(),
            OutDir = JoinDirBox.Text.Trim(),
        };

        _queue.AddConcat($"Join · {_joinFiles.Count} files", request);
        if (JoinStartBox.IsChecked == true) _queue.Start();

        _joinFiles.Clear();
        RenderJoin();
        FooterLabel.Status = "Join queued";
    }

    // -- sync -----------------------------------------------------------------

    private void RenderSyncFiles()
    {
        if (SyncVideoBox is null) return;

        if (SyncVideoBox.Text.Trim().Length == 0 && _media is not null) SyncVideoBox.Text = _media.Path;
        if (SyncNameBox.Text.Trim().Length == 0)
        {
            var stem = SyncVideoBox.Text.Trim().Length > 0
                ? Path.GetFileNameWithoutExtension(SyncVideoBox.Text.Trim())
                : "merged";
            SyncNameBox.Text = $"{stem} synced";
        }

        SyncUseCurrentButton.Visibility = _media is null ? Visibility.Collapsed : Visibility.Visible;
        SyncKeepBox.Visibility = _media?.Audio is not null ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnSyncVideoBrowse(object sender, RoutedEventArgs e) => PickSyncSource(SyncVideoBox, rename: false);

    private void OnSyncAudioBrowse(object sender, RoutedEventArgs e) => PickSyncSource(SyncAudioBox, rename: true);

    private void PickSyncSource(TextBox target, bool rename)
    {
        var dialog = Pickers.Media(rename ? "Select the audio" : "Select the video",
            Settings.Current.LastDir, multiple: false);
        if (dialog.ShowDialog(this) != true) return;

        target.Text = dialog.FileName;
        Settings.Current.LastDir = Path.GetDirectoryName(dialog.FileName) ?? Settings.Current.LastDir;

        if (rename)
        {
            var stem = SyncVideoBox.Text.Trim().Length > 0
                ? Path.GetFileNameWithoutExtension(SyncVideoBox.Text.Trim())
                : Path.GetFileNameWithoutExtension(dialog.FileName);
            SyncNameBox.Text = $"{stem} synced";
        }

        RenderSyncFiles();
    }

    private void OnSyncUseCurrent(object sender, RoutedEventArgs e)
    {
        if (_media is null) return;
        SyncVideoBox.Text = _media.Path;
        RenderSyncFiles();
    }

    private async void OnSyncCompare(object sender, RoutedEventArgs e)
    {
        var video = SyncVideoBox.Text.Trim();
        var audio = SyncAudioBox.Text.Trim();

        if (video.Length == 0 || audio.Length == 0)
        {
            ShowToolsError(SyncError, "Pick both a video and an audio file");
            return;
        }

        SyncCheckButton.IsEnabled = false;
        SyncCheckButton.Content = "Checking…";

        try
        {
            var comparison = await Muxer.CompareAsync(video, audio);
            _syncComparison = comparison;

            SyncDriftCard.Visibility = Visibility.Visible;
            SyncVideoSpan.Text = Timecode.Short(comparison.VideoDuration);
            SyncAudioSpan.Text = Timecode.Short(comparison.AudioDuration);
            SyncDriftValue.Text = $"{comparison.DriftMs:+0;-0;0} ms";
            SyncDriftValue.Foreground = Math.Abs(comparison.DriftMs) > 50
                ? (Brush)FindResource("Warn")
                : (Brush)FindResource("Ok");
            SyncRateValue.Text = comparison.DriftMs == 0
                ? "1.000000"
                : $"{comparison.SuggestedRatio.ToString("0.000000", CultureInfo.InvariantCulture)}×";
            SyncSuggestion.Text = comparison.Suggestion;

            SyncRatioBox.Text = Math.Round(comparison.SuggestedRatio, 8).ToString(CultureInfo.InvariantCulture);
            if (Math.Abs(comparison.DriftSeconds) > 0.05) OnSyncMode(SyncStretch, new RoutedEventArgs());

            SyncSummary.Text = $"Drift {comparison.DriftMs} ms · {SyncModeLabel}";
            ShowToolsError(SyncError, "");
        }
        catch (Exception ex)
        {
            ShowToolsError(SyncError, ex.Message);
        }
        finally
        {
            SyncCheckButton.IsEnabled = true;
            SyncCheckButton.Content = "Check drift";
        }
    }

    private string SyncModeLabel => _syncMode switch
    {
        "stretch" => "stretch",
        "trim" => "trim",
        _ => "copy",
    };

    private void OnSyncMode(object sender, RoutedEventArgs e)
    {
        if (sender is not Button picked) return;

        _syncMode = picked.Name switch
        {
            "SyncStretch" => "stretch",
            "SyncTrim" => "trim",
            _ => "copy",
        };

        foreach (var button in new[] { SyncCopy, SyncStretch, SyncTrim })
            button.Tag = button == picked ? "active" : null;
        RefreshModeCardLabels();

        SyncRatioRow.Visibility = _syncMode == "stretch" ? Visibility.Visible : Visibility.Collapsed;

        if (SyncSummary is not null)
            SyncSummary.Text = _syncComparison is null
                ? "No check run yet"
                : $"Drift {_syncComparison.DriftMs} ms · {SyncModeLabel}";
    }

    private void OnSyncBrowseDir(object sender, RoutedEventArgs e)
    {
        var dialog = Pickers.Folder("Choose output folder",
            Directory.Exists(SyncDirBox.Text) ? SyncDirBox.Text : Settings.Current.LastDir);

        if (dialog.ShowDialog(this) == true) SyncDirBox.Text = dialog.FolderName;
    }

    private void OnSyncQueue(object sender, RoutedEventArgs e)
    {
        var video = SyncVideoBox.Text.Trim();
        var audio = SyncAudioBox.Text.Trim();

        if (video.Length == 0 || audio.Length == 0)
        {
            ShowToolsError(SyncError, "Pick both a video and an audio file");
            return;
        }

        var request = new MuxRequest
        {
            Video = video,
            Audio = audio,
            Sync = _syncMode,
            Offset = ParseDouble(SyncOffsetBox.Text, 0, allowZero: true),
            Ratio = ParseDouble(SyncRatioBox.Text, 1),
            KeepOriginalAudio = SyncKeepBox.IsChecked == true,
            Container = SyncContainerBox.SelectedItem as string ?? "MKV",
            Name = SyncNameBox.Text.Trim(),
            OutDir = SyncDirBox.Text.Trim(),
            AudioBitrate = 320,
        };

        request.Container = request.Container.ToLowerInvariant();

        _queue.AddMux($"{Path.GetFileNameWithoutExtension(video)} · merge audio", request);
        _queue.Start();

        ShowToolsError(SyncError, "");
        FooterLabel.Status = "Merge queued";
    }

    // ---- queue -------------------------------------------------------------

    private void SetupQueue()
    {
        _queue.Changed += () => Dispatcher.BeginInvoke(new Action(() =>
        {
            RenderQueue();
            if (_tab == "highlights") RenderHighlights();
            if (_tab == "analyze") RenderAnalyze();

            // A waveform job changes what the timeline can draw, so redraw once
            // its state moves rather than on every progress tick.
            var mark = string.Join(",", _queue.Snapshot()
                .Where(job => job.Type == "waveform")
                .Select(job => $"{job.Id}:{job.Status}"));
            if (mark != _waveJobMark)
            {
                _waveJobMark = mark;
                _overviewKey = "";
                ScheduleTimelineMedia();
                UpdateWaveAffordances();
            }
        }));
        UpdateConcurrencyLabel();
        ApplyQueueOpen(Settings.Current.QueueOpen);
        RenderQueue();

        if (_queue.Snapshot().Any(j => j.Status == JobStatus.Interrupted))
            FooterLabel.Status = "Some jobs were interrupted — use Resume interrupted to run them again.";
    }

    private void RenderQueue()
    {
        if (QueueItems is null) return;

        var jobs = _queue.Snapshot();
        var stats = _queue.Stats();
        var queued = stats["queued"];
        var running = stats["running"];
        var finished = stats["done"] + stats["error"] + stats["canceled"];
        var interrupted = stats["interrupted"];

        // Electron's badge says whether work is live; the line beside it counts it.
        // The whole live work, not just one job: the running jobs averaged
        // together, so a folded queue still says how far the export has got.
        var live = jobs.Where(job => job.Status == JobStatus.Running).ToList();
        var percent = live.Count == 0
            ? 0
            : (int)Math.Round(live.Average(job => Math.Clamp(job.Progress, 0, 100)));

        QueueBadgeText.Text = running > 0 ? $"{running} running {percent}%" : _queue.Running ? "starting" : "idle";
        QueueBadgeText.Foreground = (Brush)FindResource(running > 0 ? "Accent" : "Muted");
        QueueBadge.Background = (Brush)FindResource(running > 0 ? "AccentSoft" : "Panel3");
        QueueBadge.BorderBrush = (Brush)FindResource(running > 0 ? "Accent" : "Line");
        QueueStats.Text = $"{queued} waiting · {finished} finished" +
                          (stats["error"] > 0 ? $" · {stats["error"]} failed" : "");

        QueueRunButton.Content = _queue.Running ? "Pause" : "Start";
        QueueRunButton.IsEnabled = _queue.Running || queued > 0;
        QueueCancelAllButton.IsEnabled = queued + running > 0;
        QueueClearButton.IsEnabled = finished + interrupted > 0;

        QueueResumeBar.Visibility = interrupted > 0 ? Visibility.Visible : Visibility.Collapsed;
        QueueResumeText.Text = interrupted == 1
            ? "1 job was interrupted when CrossCut closed"
            : $"{interrupted} jobs were interrupted when CrossCut closed";
        QueueResumeButton.Content = interrupted == 1 ? "Run it again" : "Run them again";

        UpdateConcurrencyLabel();

        // The list reads top to bottom in run order, the way the Electron panel
        // does, so the move arrows mean what they say. A new job lands at the
        // bottom; the view follows only if it was already there.
        var wasAtBottom = QueueScroll.ScrollableHeight <= 0 ||
                          QueueScroll.VerticalOffset >= QueueScroll.ScrollableHeight - 4;
        var offset = QueueScroll.VerticalOffset;

        QueueItems.Children.Clear();
        foreach (var job in jobs) QueueItems.Children.Add(BuildQueueRow(job));
        if (jobs.Count == 0) QueueItems.Children.Add(BuildQueueEmpty());

        // One job at a time: the list is exactly as tall as one row, so the
        // expanded queue cannot keep eating the player's height.
        if (QueueItems.Children.OfType<FrameworkElement>().FirstOrDefault() is { } row)
        {
            var width = QueueScroll.ActualWidth > 40 ? QueueScroll.ActualWidth : 800;
            row.Measure(new Size(width, double.PositiveInfinity));
            if (row.DesiredSize.Height > 1)
            {
                // Whole rows only: the view is one row tall and every wheel step
                // lands on a row edge, so no job is ever left cut in half.
                _queueRowHeight = row.DesiredSize.Height;
                QueueScroll.MaxHeight = Math.Ceiling(_queueRowHeight);
            }
        }

        // The rows are rebuilt on every progress report, which drops the view
        // back to the top; it is put back where the reader left it.
        if (wasAtBottom)
            Dispatcher.BeginInvoke(new Action(() => QueueScroll.ScrollToEnd()), DispatcherPriority.Background);
        else if (offset > 0)
            Dispatcher.BeginInvoke(new Action(() => QueueScroll.ScrollToVerticalOffset(offset)), DispatcherPriority.Background);
    }

    /// <summary>
    /// One job per wheel notch. The queue shows a single row at a time, so a
    /// pixel scroll left the list cut mid-row a little further every time.
    /// </summary>
    private void OnQueueWheel(object sender, MouseWheelEventArgs e)
    {
        if (_queueRowHeight <= 1) return;

        e.Handled = true;
        _queueWheelDelta += e.Delta;

        var steps = (int)(_queueWheelDelta / 120);
        if (steps == 0) return;
        _queueWheelDelta -= steps * 120;

        var rows = Math.Max(1, (int)Math.Round(QueueScroll.ExtentHeight / _queueRowHeight));
        var index = (int)Math.Round(QueueScroll.VerticalOffset / _queueRowHeight);
        index = Math.Clamp(index - steps, 0, rows - 1);

        var limit = Math.Max(0, QueueScroll.ExtentHeight - QueueScroll.ViewportHeight);
        QueueScroll.ScrollToVerticalOffset(Math.Min(index * _queueRowHeight, limit));
    }

    private void UpdateConcurrencyLabel()
    {
        if (QueueConcurrencyLabel is null) return;
        QueueConcurrencyLabel.Text = _queue.Concurrency.ToString(CultureInfo.InvariantCulture);
    }

    private Border BuildQueueRow(QueueJob job)
    {
        var border = new Border
        {
            Background = (Brush)FindResource("Panel"),
            BorderBrush = (Brush)FindResource("Line"),
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(10, 6, 10, 6),
        };

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        // The icon column says what kind of job this is before the label is read.
        var glyph = new TextBlock
        {
            Text = JobGlyph(job.Type),
            FontSize = 12,
            Margin = new Thickness(0, 2, 9, 0),
            VerticalAlignment = VerticalAlignment.Top,
            Foreground = (Brush)FindResource("Dim"),
            ToolTip = job.Type,
        };
        Grid.SetColumn(glyph, 0);
        grid.Children.Add(glyph);

        var main = new StackPanel { VerticalAlignment = VerticalAlignment.Center };

        var top = new StackPanel { Orientation = Orientation.Horizontal };
        var status = new Border
        {
            Background = (Brush)FindResource("Panel3"),
            CornerRadius = new CornerRadius(9),
            Padding = new Thickness(7, 1, 7, 1),
            Margin = new Thickness(8, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = JobStatusLabel(job.Status),
                FontSize = 9.5,
                Foreground = job.Status switch
                {
                    JobStatus.Error => (Brush)FindResource("Err"),
                    JobStatus.Done => (Brush)FindResource("Ok"),
                    JobStatus.Running => (Brush)FindResource("Accent"),
                    JobStatus.Interrupted => (Brush)FindResource("Warn"),
                    _ => (Brush)FindResource("Muted"),
                },
            },
        };
        top.Children.Add(new TextBlock
        {
            Text = job.Label,
            MaxWidth = 520,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            ToolTip = job.Error.Length > 0 ? job.Error : job.Label,
        });
        top.Children.Add(status);
        main.Children.Add(top);

        // Green when the job finished, red when it failed, accent while it runs.
        var meter = new ProgressBar
        {
            Value = job.Status == JobStatus.Done ? 100 : job.Progress,
            Height = 4,
            Margin = new Thickness(0, 5, 0, 0),
        };
        if (job.Status == JobStatus.Done)
            meter.Style = (Style)FindResource("QueueProgressDone");
        else if (job.Status == JobStatus.Error)
            meter.Style = (Style)FindResource("QueueProgressFailed");
        main.Children.Add(meter);

        var detail = new WrapPanel { Margin = new Thickness(0, 4, 0, 0) };
        detail.Children.Add(new TextBlock
        {
            Text = JobDetail(job),
            FontSize = 10,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = (Brush)FindResource("Muted"),
        });

        if (job.Status == JobStatus.Done && job.Outputs.Count > 0)
        {
            var output = job.Outputs[^1];
            detail.Children.Add(InlineButton("reveal", "Show the output in Explorer",
                () => Links.Reveal(output.Path)));
            detail.Children.Add(InlineButton("verify",
                "Decode the whole output and compare the video and audio durations",
                () => VerifyOutput(output.Path)));

            var drift = job.Outputs
                .Where(o => o.Sync is { Ok: false })
                .Select(o => Math.Abs(o.Sync!.DeltaMs))
                .DefaultIfEmpty(0)
                .Max();
            if (drift > 0)
                detail.Children.Add(new TextBlock
                {
                    Text = $"A/V drift {drift:0} ms",
                    FontSize = 10,
                    Margin = new Thickness(8, 0, 0, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                    Foreground = (Brush)FindResource("Warn"),
                    ToolTip = "The audio and video tracks in this file are a different length",
                });
        }

        main.Children.Add(detail);
        Grid.SetColumn(main, 1);
        grid.Children.Add(main);

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 0, 0),
        };

        // Only jobs that have not started can change places: the rest have run.
        if (job.Status is JobStatus.Queued or JobStatus.Interrupted)
        {
            actions.Children.Add(SmallButton("▴", "Move up", (_, _) => MoveJob(job, -1)));
            actions.Children.Add(SmallButton("▾", "Move down", (_, _) => MoveJob(job, 1)));
        }

        if (job.Status is JobStatus.Queued or JobStatus.Running)
            actions.Children.Add(SmallButton("■", "Cancel", (_, _) => _queue.Cancel(job.Id)));
        else
            actions.Children.Add(SmallButton("↻", "Run again", (_, _) => _queue.Retry(job.Id)));

        actions.Children.Add(SmallButton("≡", "Log", (_, _) => ShowLog(job)));

        // A running job is the one thing a remove must never yank out from under.
        var remove = SmallButton("✕", "Remove", (_, _) => _queue.Remove(job.Id));
        remove.IsEnabled = job.Status != JobStatus.Running;
        actions.Children.Add(remove);

        Grid.SetColumn(actions, 2);
        grid.Children.Add(actions);

        border.Child = grid;
        return border;
    }

    private Button InlineButton(string text, string tip, Action click)
    {
        var button = new Button
        {
            Style = (Style)FindResource("BtnGhost"),
            Content = text,
            FontSize = 10,
            Height = 17,
            Padding = new Thickness(5, 0, 5, 0),
            Margin = new Thickness(6, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = (Brush)FindResource("Accent"),
            ToolTip = tip,
        };
        button.Click += (_, _) => click();
        return button;
    }

    /// <summary>The strip with nothing in it: what it is for and where jobs come from.</summary>
    private FrameworkElement BuildQueueEmpty()
    {
        var panel = new StackPanel { Margin = new Thickness(12, 10, 12, 12) };
        panel.Children.Add(new TextBlock { Text = "Nothing queued." });
        panel.Children.Add(new TextBlock
        {
            Text = "Add exports from the Export panel — several cuts, several sources, all processed in order.",
            FontSize = 10.5,
            Margin = new Thickness(0, 3, 0, 0),
            TextWrapping = TextWrapping.Wrap,
            Foreground = (Brush)FindResource("Muted"),
        });
        return panel;
    }

    // ---- highlights --------------------------------------------------------

    private void RenderHighlights()
    {
        if (HighlightEmpty is null) return;

        var hasVideo = _media?.Video is not null;
        HighlightEmpty.Visibility = hasVideo ? Visibility.Collapsed : Visibility.Visible;
        HighlightBody.Visibility = hasVideo ? Visibility.Visible : Visibility.Collapsed;
        HighlightEmpty.Text = _media is null
            ? "Open a recording to pull Shorts out of it."
            : "This file has no picture to cut.";

        if (!hasVideo || _media is null)
        {
            _highlightJob = null;
            _highlightRenderKey = "";
            _highlightSelected.Clear();
            return;
        }

        var job = _queue.Snapshot().LastOrDefault(j => j.Type == "highlights" && j.Source == _media.Path);
        _highlightJob = job;

        var running = job?.Status is JobStatus.Queued or JobStatus.Running;
        var result = job is { Status: JobStatus.Done } ? job.Result : null;

        HighlightFit.Tag = _highlightLayout == "fit" ? "active" : null;
        HighlightCrop.Tag = _highlightLayout == "crop" ? "active" : null;
        HighlightFitLabel.Foreground = (Brush)FindResource(_highlightLayout == "fit" ? "Accent" : "Text");
        HighlightCropLabel.Foreground = (Brush)FindResource(_highlightLayout == "crop" ? "Accent" : "Text");
        HighlightLayouts.IsEnabled = !running;

        HighlightScanBtn.IsEnabled = !running;
        HighlightScanBtn.Content = running
            ? $"Scanning… {Math.Round(job!.Progress)}%"
            : result is not null ? "Scan again" : "Scan this recording";

        HighlightRescanBtn.Visibility = result is not null ? Visibility.Visible : Visibility.Collapsed;
        HighlightRescanBtn.IsEnabled = !running;

        var error = job is { Status: JobStatus.Error } ? job.Error : "";
        HighlightError.Text = error;
        HighlightError.Visibility = error.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

        HighlightResults.Visibility = result is not null ? Visibility.Visible : Visibility.Collapsed;
        if (result is null)
        {
            _highlightRenderKey = "";
            return;
        }

        var resultKey = $"{job!.Id}:{result.Windows.Count}";
        if (resultKey != _highlightResultKey)
        {
            // A fresh scan starts with every window ticked: the point is to take
            // what the analyser found, then drop the ones that do not fit.
            _highlightResultKey = resultKey;
            _highlightSelected.Clear();
            foreach (var entry in result.Windows) _highlightSelected.Add(entry.Id);
        }

        var key = $"{job.Id}|{job.Status}|{Math.Round(job.Progress)}|{_highlightLayout}|" +
                  $"{string.Join(",", _highlightSelected.OrderBy(id => id, StringComparer.Ordinal))}";

        UpdateHighlightSelection(result);
        if (key == _highlightRenderKey) return;
        _highlightRenderKey = key;

        HighlightFound.Text = $"FOUND {result.Windows.Count}";
        HighlightFrozen.Text =
            $"{Math.Round(result.FrozenSeconds / 60.0)} min of still picture (menus, loads, pauses) was left out of the ranking.";
        HighlightNone.Visibility = result.Windows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        HighlightActions.Visibility = result.Windows.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        BuildHighlightStats(result);
        BuildHighlightGroups(result);
    }

    private void BuildHighlightStats(HighlightsResult result)
    {
        HighlightStats.Children.Clear();
        HighlightStats.ColumnDefinitions.Clear();

        var cards = new (string Value, string Label)[]
        {
            (result.Cap.ToString(CultureInfo.InvariantCulture), "fps held"),
            (result.Windows.Count(w => w.Kind == "solid").ToString(CultureInfo.InvariantCulture), "rock solid"),
            (result.Windows.Count(w => w.Kind != "solid").ToString(CultureInfo.InvariantCulture), "worth a look"),
        };

        for (var index = 0; index < cards.Length; index++)
        {
            HighlightStats.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var stack = new StackPanel();
            stack.Children.Add(new TextBlock
            {
                Text = cards[index].Value,
                FontSize = 17,
                FontWeight = FontWeights.SemiBold,
                Foreground = (Brush)FindResource("Accent"),
            });
            stack.Children.Add(new TextBlock
            {
                Text = cards[index].Label,
                FontSize = 10.5,
                Foreground = (Brush)FindResource("Muted"),
            });

            var card = new Border
            {
                Background = (Brush)FindResource("PanelRaised"),
                BorderBrush = (Brush)FindResource("Line"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(7),
                Padding = new Thickness(10, 8, 10, 8),
                Margin = new Thickness(index == 0 ? 0 : 4, 0, index == cards.Length - 1 ? 0 : 4, 0),
                Child = stack,
            };

            Grid.SetColumn(card, index);
            HighlightStats.Children.Add(card);
        }
    }

    private void BuildHighlightGroups(HighlightsResult result)
    {
        HighlightGroups.Children.Clear();

        var groups = new (string Kind, string Label)[]
        {
            ("solid", "Rock solid"),
            ("shaky", "Shaky"),
            ("dip", "Heavy dip"),
        };

        foreach (var (kind, label) in groups)
        {
            var entries = result.Windows
                .Where(w => w.Kind == kind)
                .OrderByDescending(w => w.Score)
                .ToList();

            if (entries.Count == 0) continue;

            var head = new TextBlock { Margin = new Thickness(0, HighlightGroups.Children.Count == 0 ? 6 : 12, 0, 6) };
            head.Inlines.Add(new Run(label.ToUpperInvariant())
            {
                Foreground = (Brush)FindResource("Dim"),
                FontSize = 10,
                FontWeight = FontWeights.SemiBold,
            });
            head.Inlines.Add(new Run($" · {entries.Count}")
            {
                Foreground = (Brush)FindResource("Muted"),
                FontSize = 10,
            });
            HighlightGroups.Children.Add(head);

            foreach (var entry in entries) HighlightGroups.Children.Add(BuildHighlightRow(entry));
        }
    }

    private Border BuildHighlightRow(HighlightWindow entry)
    {
        var selected = _highlightSelected.Contains(entry.Id);

        var row = new Border
        {
            Background = (Brush)FindResource(selected ? "AccentSoft" : "PanelRaised"),
            BorderBrush = (Brush)FindResource(selected ? "Accent" : "Line"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(7),
            Padding = new Thickness(7),
            Margin = new Thickness(0, 0, 0, 6),
            Cursor = Cursors.Hand,
        };

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(78) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var check = new CheckBox
        {
            IsChecked = selected,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 9, 0),
        };

        void Toggle(bool on)
        {
            if (on) _highlightSelected.Add(entry.Id);
            else _highlightSelected.Remove(entry.Id);

            row.Background = (Brush)FindResource(on ? "AccentSoft" : "PanelRaised");
            row.BorderBrush = (Brush)FindResource(on ? "Accent" : "Line");

            if (_highlightJob?.Result is { } current) UpdateHighlightSelection(current);

            // The next refresh rebuilds the list from the new selection.
            _highlightRenderKey = "";
        }

        check.Checked += (_, _) => Toggle(true);
        check.Unchecked += (_, _) => Toggle(false);
        Grid.SetColumn(check, 0);
        grid.Children.Add(check);

        var thumb = new Border
        {
            Width = 78,
            Height = 44,
            CornerRadius = new CornerRadius(4),
            Background = Brushes.Black,
            ClipToBounds = true,
        };

        var image = new Image { Stretch = Stretch.UniformToFill };
        thumb.Child = image;
        Grid.SetColumn(thumb, 1);
        grid.Children.Add(thumb);

        var body = new StackPanel
        {
            Margin = new Thickness(9, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };

        var title = new TextBlock { FontSize = 12 };
        title.Inlines.Add(new Run($"{Timecode.Short(entry.Start)} – {Timecode.Short(entry.End)}"));
        title.Inlines.Add(new Run($" · {Math.Round(entry.End - entry.Start)}s")
        {
            Foreground = (Brush)FindResource("Muted"),
            FontSize = 10.5,
        });
        body.Children.Add(title);

        var (badgeLabel, color) = entry.Kind switch
        {
            "dip" => ("Heavy dip", (Color)FindResource("ErrColor")),
            "shaky" => ("Shaky", (Color)FindResource("WarnColor")),
            _ => ("Rock solid", (Color)FindResource("OkColor")),
        };

        body.Children.Add(new Border
        {
            HorizontalAlignment = HorizontalAlignment.Left,
            CornerRadius = new CornerRadius(7),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(6, 1, 6, 1),
            Margin = new Thickness(0, 3, 0, 0),
            Background = new SolidColorBrush(Color.FromArgb(0x21, color.R, color.G, color.B)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x66, color.R, color.G, color.B)),
            Child = new TextBlock
            {
                Text = badgeLabel.ToUpperInvariant(),
                FontSize = 9,
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(color),
            },
        });

        body.Children.Add(new TextBlock
        {
            Text = entry.Note,
            FontSize = 11,
            Foreground = (Brush)FindResource("Muted"),
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 14.8,
            Margin = new Thickness(0, 3, 0, 0),
        });

        Grid.SetColumn(body, 2);
        grid.Children.Add(body);
        row.Child = grid;

        row.MouseEnter += (_, _) =>
        {
            if (!_highlightSelected.Contains(entry.Id)) row.BorderBrush = (Brush)FindResource("Raised");
        };
        row.MouseLeave += (_, _) =>
        {
            if (!_highlightSelected.Contains(entry.Id)) row.BorderBrush = (Brush)FindResource("Line");
        };
        row.MouseLeftButtonUp += (_, args) =>
        {
            if (args.OriginalSource is DependencyObject source && HasAncestor<CheckBox>(source)) return;
            check.IsChecked = check.IsChecked != true;
        };

        var time = entry.Start + Math.Min(4, (entry.End - entry.Start) / 3);
        if (_media is { Path.Length: > 0 } media) _ = LoadThumbAsync(media.Path, time, image);

        return row;
    }

    private static bool HasAncestor<T>(DependencyObject? node) where T : DependencyObject
    {
        while (node is not null)
        {
            if (node is T) return true;
            node = node is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(node)
                : LogicalTreeHelper.GetParent(node);
        }

        return false;
    }

    private static async Task LoadThumbAsync(string source, double time, Image target)
    {
        try
        {
            var file = await Task.Run(() => Highlights.Thumbnail(source, time, 240));
            if (file is null) return;

            if (!ThumbBitmaps.TryGetValue(file, out var bitmap))
            {
                bitmap = new BitmapImage();
                bitmap.BeginInit();
                bitmap.CacheOption = BitmapCacheOption.OnLoad;
                bitmap.UriSource = new Uri(file);
                bitmap.EndInit();
                bitmap.Freeze();
                ThumbBitmaps[file] = bitmap;
            }

            target.Source = bitmap;
        }
        catch
        {
            // A thumbnail that will not render leaves the black tile behind.
        }
    }

    private void UpdateHighlightSelection(HighlightsResult result)
    {
        var chosen = result.Windows.Count(w => _highlightSelected.Contains(w.Id));
        HighlightCount.Text = $"{chosen} of {result.Windows.Count} selected";
        HighlightExportBtn.IsEnabled = chosen > 0;
        HighlightExportBtn.Content = $"Export {chosen} vertical clip{(chosen == 1 ? "" : "s")}";
        HighlightExportHint.Text = _highlightLayout == "fit"
            ? "1080×1920 with the whole frame at full width and the overlay pinned near the top. Queued like any other export, into your output folder."
            : "1080×1920 filled with picture, overlay pinned near the top. Queued like any other export, into your output folder.";
    }

    private void OnHighlightLayout(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button) return;

        _highlightLayout = button.Name == "HighlightCrop" ? "crop" : "fit";
        _highlightRenderKey = "";
        RenderHighlights();
    }

    private void OnScanHighlights(object sender, RoutedEventArgs e) => StartHighlightScan(force: false);

    private void OnRescanHighlights(object sender, RoutedEventArgs e) => StartHighlightScan(force: true);

    private void StartHighlightScan(bool force)
    {
        if (_media is null)
        {
            FooterLabel.Status = "Open a recording first";
            return;
        }

        if (_media.Video is null)
        {
            FooterLabel.Status = "This file has no picture to cut.";
            return;
        }

        if (!Ffmpeg.Ready)
        {
            FooterLabel.Status = "FFmpeg is not set up yet.";
            return;
        }

        _queue.AddScan($"Scan · {_media.Name}", _media.Path, force);
        _queue.Start();
        RenderHighlights();
    }

    private void OnHighlightAll(object sender, RoutedEventArgs e)
    {
        if (_highlightJob?.Result is not { } result) return;

        _highlightSelected.Clear();
        foreach (var entry in result.Windows) _highlightSelected.Add(entry.Id);
        _highlightRenderKey = "";
        RenderHighlights();
    }

    private void OnHighlightNone(object sender, RoutedEventArgs e)
    {
        _highlightSelected.Clear();
        _highlightRenderKey = "";
        RenderHighlights();
    }

    private void OnHighlightLog(object sender, RoutedEventArgs e)
    {
        if (_highlightJob is not null) ShowLog(_highlightJob);
    }

    private void OnExportShorts(object sender, RoutedEventArgs e)
    {
        if (_media is null || _highlightJob?.Result is not { } result) return;

        var chosen = result.Windows.Where(w => _highlightSelected.Contains(w.Id)).ToList();
        if (chosen.Count == 0) return;

        for (var index = 0; index < chosen.Count; index++)
        {
            var entry = chosen[index];
            _queue.AddShort($"Short · {_media.Name} {index + 1}", new ShortRequest
            {
                Source = _media.Path,
                Start = entry.Start,
                End = entry.End,
                Kind = entry.Kind,
                Label = entry.Kind == "dip" ? "Heavy dip" : entry.Kind == "shaky" ? "Shaky" : "Rock solid",
                Index = index + 1,
                Name = _media.Name,
                Layout = _highlightLayout,
                Overlay = result.Overlay,
                OutDir = Settings.Current.OutDir,
            });
        }

        _queue.Start();
        FooterLabel.Status = $"{chosen.Count} vertical clip{(chosen.Count == 1 ? "" : "s")} queued";
        RenderHighlights();
    }

    private static string FormatSize(long bytes) => bytes switch
    {
        >= 1_073_741_824 => $"{bytes / 1_073_741_824d:0.##} GB",
        >= 1_048_576 => $"{bytes / 1_048_576d:0.#} MB",
        >= 1024 => $"{bytes / 1024d:0.#} KB",
        _ => $"{bytes} B",
    };

    private Button SmallButton(string content, string tip, RoutedEventHandler click)
    {
        var button = new Button
        {
            Content = content,
            ToolTip = tip,
            Style = (Style)FindResource("BtnGhost"),
            Margin = new Thickness(4, 0, 0, 0),
            Padding = new Thickness(6, 2, 6, 2),
            FontSize = 11,
        };

        button.Click += click;
        return button;
    }

    /// <summary>
    /// Decode a finished export end to end. Reading every frame is slow on a long
    /// file, so it runs as a queue job like the Electron build's "verify" action.
    /// </summary>
    private void VerifyOutput(string path)
    {
        if (!File.Exists(path)) return;

        var name = Path.GetFileName(path);
        _queue.AddVerify($"Verify · {name}", path);
        _queue.Start();
        FooterLabel.Status = $"Checking {name} for decode errors — this reads the whole file";
    }

    private static string JobGlyph(string type) => type switch
    {
        "cut" => "✂",
        "concat" => "⇥",
        "mux" => "⧉",
        "analyze" => "⌁",
        "verify" => "✓",
        "short" => "▯",
        "highlights" => "✦",
        _ => "•",
    };

    private static string JobStatusLabel(JobStatus status) => status switch
    {
        JobStatus.Queued => "Queued",
        JobStatus.Running => "Running",
        JobStatus.Done => "Done",
        JobStatus.Error => "Failed",
        JobStatus.Canceled => "Canceled",
        JobStatus.Interrupted => "Interrupted",
        _ => status.ToString(),
    };

    /// <summary>"45s left" for a short step, "1:40 left" for a long one.</summary>
    private static string TimeLeft(double seconds) => seconds < 60
        ? $"{Math.Max(1, Math.Round(seconds)):0}s left"
        : $"{TimelineControl.Clock(seconds)} left";

    /// <summary>The second line of a queue row: what it is doing, or what it made.</summary>
    private static string JobDetail(QueueJob job)
    {
        if (job.Status == JobStatus.Error)
        {
            var first = job.Error.Split('\n').FirstOrDefault() ?? "";
            return first.Length > 120 ? first[..120] : first;
        }

        if (job.Status == JobStatus.Running)
        {
            // "Fading each cut · 3.2x · 40s left", the way the Electron queue
            // reads: what it is doing, how fast, and how long that step needs.
            var bits = new List<string> { job.Stage.Length > 0 ? job.Stage : "Working" };
            // The join at the end is one long FFmpeg pass with no other sign of
            // life, so its own clock is shown as a percentage.
            if (job.Stage.StartsWith("Joining the cut", StringComparison.Ordinal))
                bits.Add($"{Math.Round(job.Progress):0}%");
            if (job.Speed.Length > 0) bits.Add(job.Speed);
            if (job.Eta > 1) bits.Add(TimeLeft(job.Eta));
            return string.Join(" · ", bits);
        }

        if (job.Status == JobStatus.Interrupted) return "Interrupted by the last quit";
        if (job.Status == JobStatus.Canceled) return "Canceled";
        if (job.Status != JobStatus.Done) return "Waiting";

        if (job.Type == "verify")
            return job.Verified?.Sync is { AudioDuration: > 0 } verdict
                ? $"no decode errors · {(verdict.Ok ? "audio in sync" : $"A/V off {Math.Abs(verdict.DeltaMs):0} ms")}"
                : "no decode errors · no audio track";

        if (job.Outputs.Count == 0) return "Done";

        var size = job.Outputs.Sum(o => o.Size);
        var took = job.FinishedAt > job.StartedAt && job.StartedAt > 0
            ? TimeSpan.FromMilliseconds(job.FinishedAt - job.StartedAt)
            : TimeSpan.Zero;
        var drift = job.Outputs
            .Where(o => o.Sync is { Ok: false })
            .Select(o => Math.Abs(o.Sync!.DeltaMs))
            .DefaultIfEmpty(0)
            .Max();

        var text = $"{job.Outputs.Count} file{(job.Outputs.Count == 1 ? "" : "s")}" +
                   (size > 0 ? $" · {FormatSize(size)}" : "") +
                   (took > TimeSpan.Zero ? $" · took {TimelineControl.Clock(took.TotalSeconds)}" : "");

        return drift > 0 ? text + $" · A/V drift {drift:0} ms" : text;
    }

    private void ShowLog(QueueJob job)
    {
        var dialog = new Dialogs.JobLogDialog(job);
        dialog.CloseRequested += CloseModal;
        ShowModal(dialog);
    }

    private void MoveJob(QueueJob job, int direction)
    {
        var ids = _queue.Snapshot().Select(j => j.Id).ToList();
        var index = ids.IndexOf(job.Id);
        var target = index + direction;
        if (index < 0 || target < 0 || target >= ids.Count) return;

        ids.RemoveAt(index);
        ids.Insert(target, job.Id);
        _queue.Reorder(ids);
    }

    private void OnQueueRun(object sender, RoutedEventArgs e)
    {
        if (_queue.Running) _queue.Pause();
        else _queue.Start();
    }

    private void OnConcurrencyDown(object sender, RoutedEventArgs e) => ChangeConcurrency(-1);
    private void OnConcurrencyUp(object sender, RoutedEventArgs e) => ChangeConcurrency(1);

    private void ChangeConcurrency(int delta)
    {
        var next = _queue.SetConcurrency(_queue.Concurrency + delta);
        Settings.Current.Concurrency = next;
        Settings.Save();
        UpdateConcurrencyLabel();
    }

    private void OnQueueCancelAll(object sender, RoutedEventArgs e) => _queue.CancelAll();
    private void OnQueueClear(object sender, RoutedEventArgs e) => _queue.Clear();

    private void OnQueueResume(object sender, RoutedEventArgs e)
    {
        var resumed = _queue.ResumeInterrupted();
        FooterLabel.Status = resumed > 0 ? $"Resumed {resumed} job{(resumed == 1 ? "" : "s")}" : "Nothing was interrupted.";
    }

    private void OnQueueToggle(object sender, RoutedEventArgs e)
    {
        var open = QueueScroll.Visibility != Visibility.Visible;
        ApplyQueueOpen(open);
        Settings.Current.QueueOpen = open;
        Settings.Save();
    }

    /// <summary>
    /// Folded, the queue keeps the Electron app's 30px bar so the job count is
    /// still visible instead of the whole strip disappearing.
    /// </summary>
    private void ApplyQueueOpen(bool open)
    {
        QueueScroll.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        QueueActions.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        // Folded, the badge is the only sign that anything is still running.
        QueueBadge.Visibility = Visibility.Visible;
        QueueToggle.Content = open ? "▾" : "▸";
        QueueToggle.ToolTip = open ? "Collapse queue" : "Expand queue";
        QueueToggle.Padding = open ? new Thickness(4, 0, 4, 0) : new Thickness(12, 0, 12, 0);
        QueueToggle.Height = open ? double.NaN : 30;
    }

    // ---- view --------------------------------------------------------------

    private void OnZoomIn(object sender, RoutedEventArgs e) => StepZoom(1);
    private void OnZoomOut(object sender, RoutedEventArgs e) => StepZoom(-1);

    /// <summary>The narrowest view kept: a few frames across, as App.tsx has it.</summary>
    private double MinZoomSpan() => Math.Max(0.3, FrameStep() * 4);

    /// <summary>
    /// The fixed zoom ladder, widest first — the whole project down to frames,
    /// the same levels the Electron build's zoom menu lists.
    /// </summary>
    private List<(string Id, string Label, double Span)> ZoomLevels()
    {
        var duration = _project?.Duration ?? 0;
        var min = MinZoomSpan();

        double Fit(double seconds) =>
            Math.Max(min, Math.Min(duration > 0 ? duration : seconds, seconds));

        var levels = new List<(string Id, string Label, double Span)>
        {
            ("fit", "Reset zoom", Math.Max(min, duration > 0 ? duration : 60)),
            ("300", "5 minutes", Fit(300)),
            ("60", "1 minute", Fit(60)),
            ("30", "30 seconds", Fit(30)),
            ("15", "15 seconds", Fit(15)),
            ("5", "5 seconds", Fit(5)),
            ("1", "1 second", Fit(1)),
            ("frame", "Frame mode", Math.Max(min, FrameStep() * 12)),
        };

        // A short recording makes several rungs identical, so keep the first.
        return levels
            .Where((entry, index) => levels.FindIndex(other => Math.Abs(other.Span - entry.Span) < 1e-6) == index)
            .ToList();
    }

    private double ZoomSpanFor(string id)
    {
        var levels = ZoomLevels();
        var match = levels.FirstOrDefault(entry => entry.Id == id);
        return match.Span > 0 ? match.Span : levels.Count > 0 ? levels[0].Span : 60;
    }

    /// <summary>
    /// Shows <paramref name="seconds"/> of the project, keeping the playhead at
    /// the same share of the view — the anchor the Electron zoom menu uses.
    /// </summary>
    private void SetZoomSpan(double seconds)
    {
        if (_project is null) return;

        var min = MinZoomSpan();
        var span = Math.Clamp(seconds, min, Math.Max(min, _project.Duration));
        var ratio = (_position - Timeline.ViewStart) / Math.Max(0.001, Timeline.ViewEnd - Timeline.ViewStart);
        var start = Math.Clamp(_position - span * ratio, 0, Math.Max(0, _project.Duration - span));

        Timeline.ViewStart = start;
        Timeline.ViewEnd = start + span;
        Timeline.Refresh();
        UpdateRail();
        ScheduleTimelineMedia();
    }

    private void StepZoom(int direction)
    {
        if (_project is null) return;

        var levels = ZoomLevels();
        if (levels.Count == 0) return;

        var live = Timeline.ViewEnd - Timeline.ViewStart;
        var current = levels.FindIndex(entry => Math.Abs(entry.Span - live) <= Math.Max(0.0005, entry.Span * 0.005));

        if (current >= 0)
        {
            var next = levels[Math.Clamp(current + direction, 0, levels.Count - 1)];
            if (Math.Abs(next.Span - live) > 1e-6) SetZoomSpan(next.Span);
            return;
        }

        // The wheel can leave the view between rungs; step to the next one over.
        var narrower = levels.FirstOrDefault(entry => entry.Span < live - 1e-6);
        var wider = levels.LastOrDefault(entry => entry.Span > live + 1e-6);
        var target = direction > 0
            ? (narrower.Span > 0 ? narrower.Span : levels[^1].Span)
            : (wider.Span > 0 ? wider.Span : levels[0].Span);
        SetZoomSpan(target);
    }

    private void OnZoomMenuClick(object sender, RoutedEventArgs e)
    {
        if (ZoomMenu is null || ZoomMenuButton is null) return;

        ZoomMenu.PlacementTarget = ZoomMenuButton;
        ZoomMenu.Placement = PlacementMode.Top;
        ZoomMenu.IsOpen = true;
    }

    /// <summary>Ticks the rung the timeline is sitting on, like the zoom menu in App.tsx.</summary>
    private void OnZoomMenuOpened(object sender, RoutedEventArgs e)
    {
        if (_project is null || ZoomMenu is null) return;

        var live = Timeline.ViewEnd - Timeline.ViewStart;
        foreach (var item in ZoomMenu.Items.OfType<MenuItem>())
        {
            if (item.Tag is not string id) continue;
            var span = ZoomSpanFor(id);
            item.IsChecked = Math.Abs(span - live) <= Math.Max(0.0005, span * 0.005);
        }
    }

    private void OnZoomLevel(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: string id }) SetZoomSpan(ZoomSpanFor(id));
    }

    private void OnZoomFit(object sender, RoutedEventArgs e)
    {
        if (_project is null) return;
        Timeline.ViewStart = 0;
        Timeline.ViewEnd = Math.Max(0.5, _project.Duration);
        Timeline.Refresh();
        UpdateRail();
        ScheduleTimelineMedia();
    }

    private void OnTabClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button) return;

        SwitchTab(button.Name switch
        {
            "TabCuts" => "cuts",
            "TabProjects" => "projects",
            "TabExport" => "export",
            "TabHighlights" => "highlights",
            _ => "cuts",
        });
    }

    private void OnMoreClick(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: string id }) SwitchTab(id);
    }

    /// <summary>
    /// Electron opens the More tab menu on a left click; a WPF context menu only
    /// answers a right click unless it is asked to open here.
    /// </summary>
    private void OnMoreButtonClick(object sender, RoutedEventArgs e)
    {
        if (MoreButton.ContextMenu is not { } menu) return;
        menu.PlacementTarget = MoreButton;
        menu.Placement = PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    private void SwitchTab(string id)
    {
        _tab = id;

        var tabs = new Dictionary<string, Button>
        {
            ["cuts"] = TabCuts,
            ["projects"] = TabProjects,
            ["export"] = TabExport,
            ["highlights"] = TabHighlights,
        };

        foreach (var (key, button) in tabs)
        {
            button.Tag = key == id ? "active" : null;
        }

        var isCuts = id == "cuts";
        var isExport = id == "export";
        var isProjects = id == "projects";
        var isHighlights = id == "highlights";
        var isAnalyze = id == "analyze";
        var isConvert = id == "convert";
        var isJoin = id == "join";
        var isSync = id == "sync";

        CutsView.Visibility = isCuts ? Visibility.Visible : Visibility.Collapsed;
        ExportView.Visibility = isExport ? Visibility.Visible : Visibility.Collapsed;
        ProjectsView.Visibility = isProjects ? Visibility.Visible : Visibility.Collapsed;
        HighlightsView.Visibility = isHighlights ? Visibility.Visible : Visibility.Collapsed;
        AnalyzeView.Visibility = isAnalyze ? Visibility.Visible : Visibility.Collapsed;
        ConvertView.Visibility = isConvert ? Visibility.Visible : Visibility.Collapsed;
        JoinView.Visibility = isJoin ? Visibility.Visible : Visibility.Collapsed;
        SyncView.Visibility = isSync ? Visibility.Visible : Visibility.Collapsed;
        MoreButton.Tag = isAnalyze || isConvert || isJoin || isSync ? "active" : null;
        SoonView.Visibility = isCuts || isExport || isProjects || isHighlights || isAnalyze || isConvert || isJoin || isSync
            ? Visibility.Collapsed
            : Visibility.Visible;

        if (isProjects)
        {
            // The folder is shared, so the list is re-read every time it is opened.
            RefreshProjects();
            RefreshProjectBox();
            return;
        }

        if (isHighlights)
        {
            _highlightRenderKey = "";
            RenderHighlights();
            return;
        }

        if (isAnalyze)
        {
            RenderAnalyze();
            return;
        }

        if (isConvert)
        {
            RenderConvert();
            return;
        }

        if (isJoin)
        {
            RenderJoin();
            return;
        }

        if (isSync)
        {
            RenderSyncFiles();
            return;
        }

        if (isCuts || isExport) return;

        var (title, body) = id switch
        {
            "projects" => ("Projects", "Saved projects, reopening the last one at launch, and cut-list import and export."),
            "highlights" => ("Highlights", "Scanning a capture into Rock solid / Shaky / Heavy dip windows and exporting vertical shorts."),
            "convert" => ("Convert", "Container and codec conversion outside a cut."),
            "join" => ("Join", "Merging separate files into one export."),
            "analyze" => ("Analyse", "Silence, speech, black frames and scene detection with suggestions."),
            "sync" => ("Sync", "Comparing video and audio duration to catch drift."),
            _ => ("Not yet", ""),
        };

        SoonTitle.Text = title;
        SoonBody.Text = body;
    }

    private void OnSettings(object sender, RoutedEventArgs e) => ShowSettings();

    // ---- window chrome -----------------------------------------------------

    private void OnMinimise(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void OnMaximise(object sender, RoutedEventArgs e)
    {
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
        // A hidden or not-yet-shown window does not raise StateChanged promptly,
        // so the caption is told directly as well as by the event.
        UpdateMaximiseGlyph();
    }

    private void UpdateMaximiseGlyph()
    {
        if (MaximiseButton is null) return;

        var maximized = WindowState == WindowState.Maximized;
        MaximiseButton.Content = maximized ? "❐" : "□";
        MaximiseButton.ToolTip = maximized ? "Restore" : "Maximise";
    }

    private void OnClose(object sender, RoutedEventArgs e) => Close();

    /// <summary>The first frame of a newly opened recording is on the stage.</summary>
    private void OnPreviewOpened()
    {
        if (_project is null) return;
        if (_video.Duration <= 0)
            FooterLabel.Status = "This file has no playable video.";

        // The sound can only be landed once the picture is really there, so the
        // jump into this recording is repeated for it here.
        var local = Math.Max(0, _position - ClipStart(_clipIndex));
        _pictureSeek = local;
        MarkSeek();
        SyncPreviewAudio(reset: true);
    }

    /// <summary>
    /// Opens a recording on the stage at a source time. The frame size follows
    /// the file, so a 1440p capture is decoded at the widest size the preview
    /// draws rather than copied through the pipe whole.
    /// </summary>
    private void OpenVideo(string path, double at)
    {
        var info = ActiveInfo;
        var video = info?.Video;
        _video.Open(path, info?.Duration ?? 0, video?.Width ?? 0, video?.Height ?? 0, video?.Fps ?? 0, at);
        PreviewImage.Source = _video.Surface;
    }

    /// <summary>Paints the newest decoded frame, once per display refresh.</summary>
    private void OnCompositorTick(object? sender, EventArgs e) => _video.Pump();

    // ---- drag and drop -----------------------------------------------------

    protected override void OnDragOver(DragEventArgs e)
    {
        base.OnDragOver(e);
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    protected override async void OnDrop(DragEventArgs e)
    {
        base.OnDrop(e);
        if (e.Data.GetData(DataFormats.FileDrop) is not string[] { Length: > 0 } files) return;
        await OpenPathAsync(files[0]);
    }

    // ---- keyboard ----------------------------------------------------------

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e);

        // A dialog owns the keyboard while it is up; Escape is the way out.
        if (ModalLayer.Visibility == Visibility.Visible)
        {
            if (e.Key == Key.Escape)
            {
                CloseModal();
                e.Handled = true;
            }

            return;
        }

        // Cinema is a window mode, not an edit, so it works without a project.
        if (e.Key == Key.F11)
        {
            ToggleCinema(!_cinema);
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Escape && _cinema)
        {
            ToggleCinema(false);
            e.Handled = true;
            return;
        }

        // Typing in a text field must never trigger a cut.
        if (Keyboard.FocusedElement is TextBox) return;

        var ctrl = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
        var shift = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
        var alt = Keyboard.Modifiers.HasFlag(ModifierKeys.Alt);

        if (ctrl)
        {
            switch (e.Key)
            {
                case Key.Z when shift: Redo(); e.Handled = true; return;
                case Key.Z: Undo(); e.Handled = true; return;
                case Key.S: SaveProject(); e.Handled = true; return;
                case Key.Y: Redo(); e.Handled = true; return;
                case Key.C: ClearCuts(); e.Handled = true; return;
                case Key.O: OnOpenMedia(this, new RoutedEventArgs()); e.Handled = true; return;
            }

            return;
        }

        if (_project is null) return;

        switch (e.Key)
        {
            case Key.Space: TogglePlay(); e.Handled = true; return;

                            case Key.OemComma: SeekTo(_position - (shift ? 1 : FrameStep())); e.Handled = true; return;
            case Key.OemPeriod: SeekTo(_position + (shift ? 1 : FrameStep())); e.Handled = true; return;

            case Key.M or Key.L: AddMarker(); e.Handled = true; return;
            case Key.D: SetSelected(false); e.Handled = true; return;
            case Key.S: SetSelected(true); e.Handled = true; return;
            case Key.F: CutPrevious(); e.Handled = true; return;
            case Key.I: OnInvert(this, new RoutedEventArgs()); e.Handled = true; return;

            case Key.Delete: DeleteMarker(); e.Handled = true; return;

            case Key.Home:
                SeekTo(alt ? ClipStart(_clipIndex) : 0);
                e.Handled = true;
                return;

            case Key.End:
                SeekTo(alt ? ClipStart(_clipIndex) + (_project.Clips.ElementAtOrDefault(_clipIndex)?.Duration ?? 0) : _project.Duration);
                e.Handled = true;
                return;

            case Key.Left when alt: ScrollView(-0.1); e.Handled = true; return;
            case Key.Right when alt: ScrollView(0.1); e.Handled = true; return;

            case Key.Left: SeekTo(_position - (shift ? 1 : FrameStep())); e.Handled = true; return;
            case Key.Right: SeekTo(_position + (shift ? 1 : FrameStep())); e.Handled = true; return;

            case Key.Add or Key.OemPlus: StepZoom(1); e.Handled = true; return;
            case Key.Subtract or Key.OemMinus: StepZoom(-1); e.Handled = true; return;
            case Key.D0 or Key.NumPad0: OnZoomFit(this, new RoutedEventArgs()); e.Handled = true; return;

            case Key.OemQuestion or Key.F1:
                ShowShortcuts();
                e.Handled = true;
                return;
        }
    }

    private void OnRailBack(object sender, RoutedEventArgs e) => ScrollView(-0.9);

    private void OnRailForward(object sender, RoutedEventArgs e) => ScrollView(0.9);

    private void ScrollView(double fraction)
    {
        if (_project is null) return;

        var span = Timeline.ViewEnd - Timeline.ViewStart;
        var start = Math.Clamp(Timeline.ViewStart + span * fraction, 0, Math.Max(0, _project.Duration - span));

        Timeline.ViewStart = start;
        Timeline.ViewEnd = start + span;
        Timeline.Refresh();
        ScheduleTimelineMedia();
    }

    private void ClearCuts()
    {
        if (_project is null) return;
        PushUndo();
        _project.Segments = Project.ClearCuts(_project.Segments, _project.Duration);
        _selected = null;
        _selectedMarker = -1;
        AfterEdit();
    }

    private void SaveProject()
    {
        if (_project is null) return;
        if (ProjectNameBox.Text.Trim().Length == 0) ProjectNameBox.Text = _project.Name;
        SaveCurrentProject(asCopy: false);
    }

    // ---- projects ----------------------------------------------------------

    private void SetupProjects()
    {
        RefreshProjects();
        RefreshProjectBox();
    }

    private void RefreshProjects()
    {
        if (ProjectItems is null) return;

        var current = _project?.Id;
        _projects.Clear();
        _projects.AddRange(Project.List());
        _projectPicks.RemoveWhere(id => _projects.All(p => p.Id != id));

        ProjectItems.Children.Clear();
        ProjectListEmpty.Visibility = _projects.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (ProjectScroll is not null)
            ProjectScroll.Visibility = _projects.Count == 0 ? Visibility.Collapsed : Visibility.Visible;

        foreach (var doc in _projects)
        {
            ProjectItems.Children.Add(BuildProjectRow(doc, doc.Id == current));
        }

        ProjectScroll?.ScrollToTop();
        UpdateProjectSelection();
    }

    private Border BuildProjectRow(ProjectDoc doc, bool current)
    {
        var border = new Border
        {
            Background = current ? (Brush)FindResource("PanelRaised") : Brushes.Transparent,
            BorderBrush = (Brush)FindResource("Line"),
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(8, 6, 4, 6),
            ToolTip = doc.Source.Length > 0 ? doc.Source : doc.Name,
        };

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };

        var pick = new CheckBox
        {
            IsChecked = _projectPicks.Contains(doc.Id),
            Content = new TextBlock { Text = doc.Name, TextTrimming = TextTrimming.CharacterEllipsis },
        };
        pick.Checked += (_, _) =>
        {
            _projectPicks.Add(doc.Id);
            UpdateProjectSelection();
        };
        pick.Unchecked += (_, _) =>
        {
            _projectPicks.Remove(doc.Id);
            UpdateProjectSelection();
        };
        text.Children.Add(pick);

        text.Children.Add(new TextBlock
        {
            Text = ProjectMeta(doc),
            FontSize = 10,
            Margin = new Thickness(22, 1, 0, 0),
            TextTrimming = TextTrimming.CharacterEllipsis,
            Foreground = (Brush)FindResource("Muted"),
        });

        Grid.SetColumn(text, 0);
        grid.Children.Add(text);

        var actions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        actions.Children.Add(SmallButton("Load", "Open this project", async (_, _) => await LoadProjectSafeAsync(doc)));
        actions.Children.Add(SmallButton("✕", "Delete this project", (_, _) => DeleteProject(doc)));
        Grid.SetColumn(actions, 1);
        grid.Children.Add(actions);

        border.Child = grid;
        return border;
    }

    private static string ProjectMeta(ProjectDoc doc)
    {
        var source = doc.Source.Length > 0 ? doc.Source : doc.Clips.FirstOrDefault()?.Path ?? "";
        var bits = new List<string>
        {
            doc.Clips.Count > 1 ? $"{doc.Clips.Count} clips" : Path.GetFileName(source),
            $"keeps {TimelineControl.Clock(doc.KeptDuration)}",
        };

        var config = Project.ConfigFrom(doc.Export);
        bits.Add(config.Mode switch { "smart" => "smart render", "encode" => "re-encode", _ => "lossless" });

        var audio = config.AudioMode switch
        {
            "both" when doc.AudioTracks.Count > 1 => $"{doc.AudioTracks.Count} audio runs",
            "all" => "all audio",
            var mode when mode.StartsWith("track:", StringComparison.Ordinal) => "one track",
            _ => "",
        };
        if (audio.Length > 0) bits.Add(audio);

        return string.Join(" · ", bits.Where(b => b.Length > 0));
    }

    private void RefreshProjectBox()
    {
        var has = _project is not null;
        ProjectEmpty.Visibility = has ? Visibility.Collapsed : Visibility.Visible;
        ProjectSaveBox.Visibility = has ? Visibility.Visible : Visibility.Collapsed;
        if (_project is null || ProjectSaveButton is null) return;

        var saved = _projects.Any(p => p.Id == _project.Id);
        ProjectSaveButton.Content = saved ? "Update project" : "Save project";
        ProjectCopyButton.Visibility = saved ? Visibility.Visible : Visibility.Collapsed;

        var clips = _project.Clips.Count;
        var fragments = _project.Segments.Count;
        ProjectSaveHint.Text =
            $"Saves {(clips > 1 ? $"all {clips} recordings and their order" : "the recording")}, the " +
            $"{fragments} fragment{(fragments == 1 ? "" : "s")} and the export settings " +
            "(mode, audio track, naming, folder). Load it later or send it to the batch.";
    }

    private void UpdateProjectSelection()
    {
        var chosen = ChosenProjects();
        var seconds = chosen.Sum(p => p.KeptDuration);
        ProjectSelection.Text = $"{chosen.Count} selected · {(seconds > 0 ? TimelineControl.Clock(seconds) : "0:00")} to process";
        ProjectQueueButton.Content = chosen.Count > 0 ? $"Add {chosen.Count} to batch" : "Add to batch";
        ProjectQueueButton.IsEnabled = chosen.Count > 0;
    }

    private List<ProjectDoc> ChosenProjects() => _projects.Where(p => _projectPicks.Contains(p.Id)).ToList();

    private void OnSaveProjectClick(object sender, RoutedEventArgs e) => SaveCurrentProject(asCopy: false);

    private void OnSaveProjectCopy(object sender, RoutedEventArgs e) => SaveCurrentProject(asCopy: true);

    private bool SaveCurrentProject(bool asCopy)
    {
        if (_project is null) return false;

        var name = ProjectNameBox.Text.Trim();
        if (name.Length == 0)
        {
            FooterLabel.Status = "Give the project a name first.";
            return false;
        }

        try
        {
            _project.Name = name;
            if (_project.Source.Length == 0) _project.Source = _project.Clips.FirstOrDefault()?.Path ?? "";
            _project.Export = Project.ConfigTo(ReadConfig());

            // A copy is a new record, so it never overwrites the one it came from.
            if (asCopy) _project.Id = Project.NewId();

            Project.Save(_project);
            Settings.Current.LastProjectId = _project.Id;
            Settings.Save();

            RefreshProjects();
            RefreshProjectBox();
            FooterLabel.Status = $"Saved “{name}”";
            return true;
        }
        catch (Exception ex)
        {
            FooterLabel.Status = "Could not save the project";
            MessageBox.Show(this, ex.Message, "Save failed", MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }
    }

    private void DeleteProject(ProjectDoc doc)
    {
        try
        {
            Project.Delete(doc.Id);
            _projectPicks.Remove(doc.Id);

            if (Settings.Current.LastProjectId == doc.Id)
            {
                Settings.Current.LastProjectId = "";
                Settings.Save();
            }

            FooterLabel.Status = $"Deleted “{doc.Name}”";
            RefreshProjects();
            RefreshProjectBox();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, $"Could not delete “{doc.Name}”",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async Task LoadProjectSafeAsync(ProjectDoc doc)
    {
        try
        {
            await LoadProjectAsync(doc, silent: false);
        }
        catch (Exception ex)
        {
            FooterLabel.Status = $"Could not load “{doc.Name}”";
            MessageBox.Show(this, ex.Message, $"Could not load “{doc.Name}”",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async Task LoadProjectAsync(ProjectDoc doc, bool silent)
    {
        var clips = doc.Clips.Where(c => c.Path.Length > 0).ToList();
        if (clips.Count == 0 && doc.Source.Length > 0)
            clips.Add(new ClipRef { Path = doc.Source, Offset = 0, Duration = doc.Duration });
        if (clips.Count == 0) throw new InvalidOperationException("This project has no clips.");

        var infos = new List<MediaInfo>();
        var missing = new List<string>();
        foreach (var clip in clips)
        {
            try
            {
                infos.Add(await Probe.ReadAsync(clip.Path));
            }
            catch
            {
                missing.Add(Path.GetFileName(clip.Path));
            }
        }

        // Loading the rest would silently move every cut, so a missing recording
        // is reported instead of skipped.
        if (missing.Count > 0)
        {
            throw new InvalidOperationException(
                $"Could not open {string.Join(", ", missing)}. Put the file{(missing.Count == 1 ? "" : "s")} " +
                "back at the saved path, then load the project again.");
        }

        Pause();

        // Every recording is probed again, so the timeline follows the files as
        // they are now, exactly as the Electron build does.
        var duration = infos.Sum(i => i.Duration);
        if (!(duration > 0)) duration = clips.Sum(c => c.Duration);

        _project = doc;
        _media = infos[0];
        _project.Clips = clips;
        _project.Duration = duration;
        _project.Segments = Project.Normalize(doc.Segments, duration);
        if (_project.AudioTracks.Count == 0) _project.AudioTracks = infos[0].AudioTracks;
        _medias.Clear();
        _medias.AddRange(infos);

        _undo.Clear();
        _redo.Clear();
        _selected = null;
        _clipIndex = 0;
        _position = 0;

        EmptyHint.Visibility = Visibility.Collapsed;
        OpenVideo(clips[0].Path, 0);
        ResetPreviewAudio();
        RefreshPreviewAudio();

        Timeline.Clips = infos;
        Timeline.Segments = _project.Segments;
        Timeline.Duration = duration;
        Timeline.ViewStart = 0;
        // Open on a workable window, not the whole project: a twelve-hour
        // timeline drawn edge to edge hides the playhead and asks the waveform
        // read to decode every hour of it. One minute is the default rung.
        var opening = Math.Min(duration, 60);
        Timeline.ViewEnd = Math.Max(0.5, opening);
        Timeline.Position = 0;
        Timeline.SelectedId = null;
        Timeline.Refresh();
        // The rail keeps its own copy of the project, so a freshly loaded
        // timeline has to hand it over or the scrubber stays empty until a zoom
        // or Fit redraws it.
        UpdateRail();

        _ = LoadKeyframesAsync();
        ScheduleTimelineMedia();

        RefreshAudioOptions();
        ApplyExportConfig(Project.ConfigFrom(_project.Export));
        UpdateInfo();
        UpdateTimeLabel();

        ProjectNameBox.Text = _project.Name;
        FooterLabel.Status = silent ? "" : $"Loaded “{doc.Name}”";
        RenderHighlights();
        RenderAnalyze();
        RenderSyncFiles();
        Settings.Current.LastProjectId = _project.Id;
        Settings.Save();
        RefreshProjects();
        RefreshProjectBox();
        ScheduleCutlistSave();

        // Reopening at launch shows the cuts too: a restored project should open
        // where the work is, not on the project list.
        SwitchTab("cuts");
    }

    private async Task ReopenLastProjectAsync()
    {
        var id = Settings.Current.LastProjectId;
        if (id.Length == 0) return;

        var doc = _projects.FirstOrDefault(p => p.Id == id) ?? Project.Load(id);
        if (doc is null) return;

        try
        {
            await LoadProjectAsync(doc, silent: true);
        }
        catch (Exception ex)
        {
            FooterLabel.Status = $"Could not reopen “{doc.Name}”: {ex.Message}";
        }
    }

    private void ApplyExportConfig(ExportConfig config)
    {
        _applyingConfig = true;
        try
        {
            ExportPreset.Load(config.PresetId, config.Options);
            SetMode(config.Mode switch { "smart" => 1, "encode" => 2, _ => 0 });
            SetOutput(config.Output != "separate");
            // The container always follows the recording, never a remembered choice.
            ContainerBox.SelectedIndex = 0;
            TemplateBox.Text = config.NameTemplate.Length > 0 ? config.NameTemplate : "{name}";
            OutDirBox.Text = config.OutDir;
            OverwriteBox.IsChecked = config.Overwrite;

            RefreshAudioOptions();
            var audio = AudioBox.Items.Cast<AudioOption>().FirstOrDefault(option => option.Value == config.AudioMode);
            AudioBox.SelectedItem = audio ?? AudioBox.Items.Cast<AudioOption>().FirstOrDefault();

            FaststartBox.IsChecked = config.Faststart;
            KeepExtrasBox.IsChecked = config.KeepExtras;
            TransitionBox.SelectedIndex = config.Transition switch { "dip" => 1, "wipe" => 2, "blur" => 3, _ => 0 };
            ScopeBox.SelectedIndex = config.TransitionScope switch { "joins" => 1, "ends" => 2, _ => 0 };
            TransitionSecondsBox.SelectedIndex = NearestTransition(config.TransitionSeconds);
            SliceBox.SelectedIndex = config.SliceMode switch { "parts" => 1, "duration" => 2, _ => 0 };
            SlicePartsBox.Text = config.SliceParts.ToString(CultureInfo.InvariantCulture);
            SliceMinutesBox.Text = config.SliceMinutes.ToString("0.##", CultureInfo.InvariantCulture);
            _export = config;
        }
        finally
        {
            _applyingConfig = false;
        }

        RefreshExport();
    }

    private static int NearestTransition(double seconds)
    {
        var best = 0;
        for (var index = 1; index < TransitionLengths.Length; index++)
        {
            if (Math.Abs(TransitionLengths[index] - seconds) < Math.Abs(TransitionLengths[best] - seconds)) best = index;
        }

        return best;
    }

    private void OnQueueProjects(object sender, RoutedEventArgs e)
    {
        var chosen = ChosenProjects();
        if (chosen.Count == 0) return;

        try
        {
            var added = 0;
            foreach (var doc in chosen)
            {
                var config = Project.ConfigFrom(doc.Export);
                foreach (var (label, request) in Batch.BuildJobs(doc, config, doc.AudioTracks))
                {
                    _queue.Add(label, request);
                    added++;
                }
            }

            if (added == 0)
            {
                FooterLabel.Status = "Nothing to queue.";
                return;
            }

            if (ProjectStartBox.IsChecked == true) _queue.Start();

            FooterLabel.Status = $"{added} job{(added == 1 ? "" : "s")} queued";
            RenderQueue();
        }
        catch (Exception ex)
        {
            FooterLabel.Status = "Could not queue those projects.";
            MessageBox.Show(this, ex.Message, "Could not queue those projects",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void ScheduleCutlistSave()
    {
        if (_project is not { Clips.Count: 1 }) return;
        _cutlistTimer.Stop();
        _cutlistTimer.Start();
    }

    private void OnCutlistTimer(object? sender, EventArgs e) => FlushCutlist();

    /// <summary>Remembers the cut list of the recording being edited, by path.</summary>
    private void FlushCutlist()
    {
        _cutlistTimer.Stop();
        if (_project is not { Clips.Count: 1 } project) return;

        try
        {
            Cutlists.Save(project.Clips[0].Path, project.Segments, project.Duration);
        }
        catch
        {
            // Remembering a cut list is a convenience; never break an edit over it.
        }
    }

    // ---- quit guard --------------------------------------------------------

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        base.OnClosing(e);
        // The picture is a child FFmpeg process; it must not outlive the window.
        _video.Stop();
        FlushCutlist();
        WindowPlacement.Save(this);

        if (_allowClose)
        {
            // A running encode is cancelled (its partial file stays); queued
            // jobs are kept, so the next launch offers to resume them.
            foreach (var job in _queue.Snapshot().Where(j => j.Status == JobStatus.Running))
            {
                _queue.Cancel(job.Id);
            }

            Settings.Save();
            return;
        }

        // A running encode or a waiting queue is always worth a warning. When
        // idle, a portable build closes straight away, and an install build
        // shows the goodbye screen until it is switched off with its checkbox.
        var jobs = _queue.Snapshot();
        var busy = jobs.Any(j => j.Status is JobStatus.Running or JobStatus.Queued);
        if (!busy && (!SupportPrompt || Settings.Current.SkipQuitPrompt))
        {
            // Let this close continue; the allow branch above saves and exits.
            _allowClose = true;
            return;
        }

        e.Cancel = true;
        ShowQuitDialog();
    }
}
