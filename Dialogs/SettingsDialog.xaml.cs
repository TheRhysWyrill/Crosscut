using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using CrossCut.Core;

namespace CrossCut.Dialogs;

/// <summary>Everything the Settings window can change, read off its controls.</summary>
public sealed record SettingsDraft(
    string FfmpegDir,
    string OutDir,
    string ProjectsDir,
    int Concurrency,
    string Accent,
    bool ReopenLastProject);

/// <summary>
/// The Settings window, ported from SettingsModal.tsx: FFmpeg location and the
/// tool report, export folder and concurrency, the accent palette, the project
/// folder and the reopen-at-launch toggle.
/// </summary>
public partial class SettingsDialog : UserControl
{
    private static readonly (string Name, string Value)[] AccentPresets =
    {
        ("Amber", "#f0a33c"),
        ("Blue", "#5aa9f0"),
        ("Teal", "#3fc4b8"),
        ("Green", "#57c07a"),
        ("Purple", "#a58bff"),
        ("Pink", "#f07ab0"),
        ("Red", "#ef6b6b"),
        ("Slate", "#93a4bd"),
    };

    private const string DefaultAccent = "#f0a33c";

    private readonly List<Button> _swatches = new();
    private string _accent;
    private bool _busy;
    private bool _ffChecking;
    private string _ffLatest = "";

    public event Action? CloseRequested;
    public event Action<SettingsDraft>? SaveRequested;
    public event Action<string>? AccentPreview;

    /// <summary>Set by the window: re-runs the FFmpeg check against the folder in the box.</summary>
    public Func<string, Task<ToolReport>>? Rescan { get; set; }

    /// <summary>Set by the window: queues the refresh the check just offered.</summary>
    public event Action<string>? StartFfmpegUpdate;

    public SettingsDialog(AppSettings settings, ToolReport tools, string projectsDir, string appData)
    {
        InitializeComponent();

        _accent = string.IsNullOrWhiteSpace(settings.Accent) ? DefaultAccent : settings.Accent;

        FfmpegBox.Text = settings.FfmpegDir;
        OutDirBox.Text = settings.OutDir;
        ProjectsDirBox.Text = settings.ProjectsDir;
        ConcurrencyBox.Text = Math.Clamp(settings.Concurrency, 1, 8).ToString(CultureInfo.InvariantCulture);
        ReopenCheck.IsChecked = settings.ReopenLastProject;
        ProjectsResolved.Text = $"Reading from {projectsDir}";
        WhereText.Text = appData;

        BuildSwatches();
        ShowTools(tools);
    }

    // ---- accent ------------------------------------------------------------

    private void BuildSwatches()
    {
        foreach (var (name, value) in AccentPresets)
        {
            var button = new Button
            {
                Style = (Style)FindResource("AccentSwatch"),
                Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString(value)),
                ToolTip = name,
                Margin = new Thickness(0, 0, 6, 0),
            };

            button.Click += (_, _) => SetAccent(value);
            _swatches.Add(button);
            Swatches.Children.Add(button);
        }

        var custom = new Button
        {
            Style = (Style)FindResource("BtnGhost"),
            Padding = new Thickness(0),
            Height = 26,
            Content = BuildCustomSwatch(),
            ToolTip = "Pick any colour",
        };
        custom.Click += (_, _) =>
        {
            var picked = ColorPicker.Pick(Window.GetWindow(this), _accent);
            if (picked is not null) SetAccent(picked);
        };
        Swatches.Children.Add(custom);

        Highlight();
    }

    private FrameworkElement BuildCustomSwatch()
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal };

        var preview = new Border
        {
            Width = 26,
            Height = 26,
            CornerRadius = new CornerRadius(7),
            BorderBrush = (Brush)FindResource("Line"),
            BorderThickness = new Thickness(1),
        };
        preview.SetResourceReference(Border.BackgroundProperty, "Accent");
        row.Children.Add(preview);

        row.Children.Add(new TextBlock
        {
            Text = "Custom",
            FontSize = 11,
            Margin = new Thickness(6, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = (Brush)FindResource("Dim"),
        });

        return row;
    }

    private void SetAccent(string value)
    {
        _accent = value;
        Highlight();
        AccentPreview?.Invoke(value);
    }

    private void Highlight()
    {
        for (var index = 0; index < _swatches.Count; index++)
        {
            var match = string.Equals(AccentPresets[index].Value, _accent, StringComparison.OrdinalIgnoreCase);
            _swatches[index].Tag = match ? "active" : null;
        }
    }

    // ---- tools -------------------------------------------------------------

    private void ShowTools(ToolReport tools)
    {
        ToolStatus.Text = tools.Ok
            ? $"FFmpeg {tools.Version} · found via {tools.Source}"
            : "FFmpeg was not found. Set the folder above.";
        ToolPath.Text = tools.Ok ? tools.Ffmpeg : "";
        ToolBox.BorderBrush = tools.Ok
            ? new SolidColorBrush(Color.FromArgb(0x4D, 0x4E, 0xC9, 0xA0))
            : new SolidColorBrush(Color.FromArgb(0x59, 0xEF, 0x6B, 0x6B));

        ToolTags.Children.Clear();
        if (!tools.Ok) return;

        foreach (var name in new[]
                 {
                     tools.Nvenc ? "NVENC" : "",
                     tools.Qsv ? "QuickSync" : "",
                     tools.Amf ? "AMF" : "",
                     tools.Av1 ? "AV1" : "",
                 })
        {
            if (name.Length == 0) continue;

            var tag = new Border { Style = (Style)FindResource("TagPill") };
            tag.Child = new TextBlock
            {
                Text = name,
                FontSize = 10,
                Foreground = new SolidColorBrush(Color.FromRgb(0x9F, 0xD0, 0xFF)),
            };
            ToolTags.Children.Add(tag);
        }
    }

    private async void OnRescan(object sender, RoutedEventArgs e)
    {
        if (Rescan is null || _busy) return;

        _busy = true;
        ToolStatus.Text = "Re-scanning…";
        try
        {
            ShowTools(await Rescan(FfmpegBox.Text.Trim()));
        }
        catch (Exception ex)
        {
            ToolStatus.Text = ex.Message;
        }
        finally
        {
            _busy = false;
        }
    }

    private async void OnCheckFfmpegUpdate(object sender, RoutedEventArgs e)
    {
        // Its own flag, so a slow check does not also lock Save and Re-scan.
        if (_ffChecking) return;

        _ffChecking = true;
        _ffLatest = "";
        FfCheckButton.IsEnabled = false;
        FfCheckButton.Content = "Checking…";
        FfUpdateButton.Visibility = Visibility.Collapsed;
        FfUpdateText.Text = "Reading gyan.dev…";

        try
        {
            var info = await FfmpegUpdate.CheckAsync();
            if (info.Error.Length > 0)
            {
                FfUpdateText.Text = info.Error;
                return;
            }

            if (info.Available)
            {
                var current = info.Current.Length > 0 ? info.Current : "an older build";
                FfUpdateText.Text = $"FFmpeg {info.Latest} is available; you have {current}.";
                _ffLatest = info.Latest;
                FfUpdateButton.Content = $"Update to {info.Latest}";
                FfUpdateButton.Visibility = Visibility.Visible;
            }
            else
            {
                FfUpdateText.Text = $"FFmpeg {(info.Current.Length > 0 ? info.Current : info.Latest)} is the current release build.";
            }
        }
        catch (Exception ex)
        {
            FfUpdateText.Text = ex.Message;
        }
        finally
        {
            _ffChecking = false;
            FfCheckButton.IsEnabled = true;
            FfCheckButton.Content = "Check for a newer FFmpeg";
        }
    }

    private void OnStartFfmpegUpdate(object sender, RoutedEventArgs e)
    {
        if (_ffLatest.Length == 0) return;

        var version = _ffLatest;
        _ffLatest = "";
        FfUpdateButton.Visibility = Visibility.Collapsed;
        FfUpdateText.Text = "Downloading in the background; the queue shows the progress.";
        StartFfmpegUpdate?.Invoke(version);
    }

    // ---- folders -----------------------------------------------------------

    private void OnBrowseFfmpeg(object sender, RoutedEventArgs e)
    {
        var folder = PickFolder("Select the folder with ffmpeg.exe", FfmpegBox.Text);
        if (folder is not null) FfmpegBox.Text = folder;
    }

    private void OnBrowseOutDir(object sender, RoutedEventArgs e)
    {
        var folder = PickFolder("Choose the export folder", OutDirBox.Text);
        if (folder is not null) OutDirBox.Text = folder;
    }

    private void OnBrowseProjects(object sender, RoutedEventArgs e)
    {
        var folder = PickFolder("Choose the project folder", ProjectsDirBox.Text);
        if (folder is not null) ProjectsDirBox.Text = folder;
    }

    private void OnDefaultProjects(object sender, RoutedEventArgs e) => ProjectsDirBox.Text = "";

    private string? PickFolder(string title, string initial)
    {
        var dialog = Pickers.Folder(title, initial);
        return dialog.ShowDialog(Window.GetWindow(this)) == true ? dialog.FolderName : null;
    }

    // ---- save --------------------------------------------------------------

    private void OnSave(object sender, RoutedEventArgs e)
    {
        var concurrency = int.TryParse(ConcurrencyBox.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
            ? Math.Clamp(value, 1, 8)
            : 1;

        SaveRequested?.Invoke(new SettingsDraft(
            FfmpegBox.Text.Trim(),
            OutDirBox.Text.Trim(),
            ProjectsDirBox.Text.Trim(),
            concurrency,
            _accent,
            ReopenCheck.IsChecked == true));
    }

    private void OnCancel(object sender, RoutedEventArgs e) => CloseRequested?.Invoke();
}
