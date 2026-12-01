using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using CrossCut.Core;

namespace CrossCut.Controls;

/// <summary>
/// The preset row the Convert and Join panels share: format, quality, encoder
/// and the few options the presets understand, mirroring `PresetControls.tsx`.
/// </summary>
public partial class PresetPicker : UserControl
{
    private static readonly string[] Speeds =
    {
        "ultrafast", "veryfast", "fast", "medium", "slow", "veryslow",
    };

    /// <summary>
    /// The encoder choices with the names `PresetControls.tsx` shows. The key is
    /// what `ExportOptions.hardware` stores; the label is what the user reads.
    /// </summary>
    private sealed class EncoderOption
    {
        public string Value { get; init; } = "";
        public string Label { get; init; } = "";
        public override string ToString() => Label;
    }

    private static readonly EncoderOption[] Encoders =
    {
        new() { Value = "auto", Label = "Automatic" },
        new() { Value = "none", Label = "Software (best quality)" },
        new() { Value = "nvenc", Label = "NVIDIA NVENC" },
        new() { Value = "qsv", Label = "Intel Quick Sync" },
        new() { Value = "amf", Label = "AMD AMF" },
    };

    private static readonly (int Value, string Label)[] ProresProfiles =
    {
        (0, "Proxy"), (1, "LT"), (2, "422"), (3, "422 HQ"), (4, "4444"), (5, "4444 XQ"),
    };

    private bool _ready;

    public PresetPicker()
    {
        InitializeComponent();

        ScaleBox.ItemsSource = new[] { "source", "2160", "1440", "1080", "720", "480" };
        FpsBox.ItemsSource = new[] { "source", "60", "30", "25", "24" };
        SpeedBox.ItemsSource = Speeds;
        BitrateBox.ItemsSource = new[] { 96, 128, 160, 192, 256, 320, 512 };
        AudioModeBox.ItemsSource = new[] { "Keep as is", "Stream copy", "None" };
        ProresBox.ItemsSource = ProresProfiles.Select(p => $"{p.Value} · {p.Label}").ToList();

        var view = new ListCollectionView(new List<Preset>(Presets.All));
        view.GroupDescriptions.Add(new PropertyGroupDescription(nameof(Preset.Group)));
        FormatBox.ItemsSource = view;

        _ready = true;
        Select("h264-mp4", resetOptions: true);
    }

    public Preset Current => FormatBox.SelectedItem as Preset ?? Presets.Get("h264-mp4");

    public string PresetId => Current.Id;

    /// <summary>What the user has chosen; the panels read this when queueing.</summary>
    public ExportOptions Options { get; } = new();

    public event Action? Changed;

    /// <summary>Re-reads the encoder list once the FFmpeg capability probe is done.</summary>
    public void RefreshHardware() => Apply(Current, resetOptions: false);

    /// <summary>Puts the controls where a saved project or preset file left them.</summary>
    public void Load(string id, ExportOptions options)
    {
        var preset = Presets.Get(id) ?? Presets.Get("h264-mp4");
        if (!Equals(FormatBox.SelectedItem, preset)) FormatBox.SelectedItem = preset;
        Apply(preset, resetOptions: false);

        if (preset.QualityKind == "crf")
        {
            var quality = double.IsNaN(options.Quality) ? Presets.DefaultQuality(preset) : options.Quality;
            QualitySlider.Value = Math.Clamp(quality, QualitySlider.Minimum, QualitySlider.Maximum);
        }
        else if (preset.QualityKind == "size")
        {
            var width = double.IsNaN(options.Quality) ? Presets.DefaultQuality(preset) : options.Quality;
            WidthSlider.Value = Math.Clamp(width, WidthSlider.Minimum, WidthSlider.Maximum);
        }
        else if (preset.QualityKind == "prores")
        {
            var profile = double.IsNaN(options.Quality) ? Presets.DefaultQuality(preset) : options.Quality;
            ProresBox.SelectedIndex = Math.Clamp((int)Math.Round(profile), 0, ProresProfiles.Length - 1);
        }

        if (options.Speed.Length > 0) SpeedBox.SelectedItem = options.Speed;
        if (options.AudioBitrate > 0) BitrateBox.SelectedItem = options.AudioBitrate;
        ScaleBox.SelectedItem = options.Scale.Length > 0 ? options.Scale : "source";
        FpsBox.SelectedItem = options.Fps.Length > 0 ? options.Fps : "source";
        if (options.Hardware.Length > 0) HardwareBox.SelectedItem = Encoders.FirstOrDefault(o => o.Value == options.Hardware);
        AudioModeBox.SelectedIndex = options.Audio switch { "copy" => 1, "none" => 2, _ => 0 };
        LoudnormBox.IsChecked = options.Loudnorm;

        ReadOptions();
        Changed?.Invoke();
    }

    /// <summary>Called by a panel after its preset was forced from elsewhere.</summary>
    public void Select(string id, bool resetOptions)
    {
        var preset = Presets.Get(id);
        if (!Equals(FormatBox.SelectedItem, preset))
        {
            FormatBox.SelectedItem = preset;
            return;
        }

        Apply(preset, resetOptions);
    }

    private void OnFormatChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_ready || FormatBox.SelectedItem is not Preset preset) return;
        Apply(preset, resetOptions: true);
    }

    private void Apply(Preset preset, bool resetOptions)
    {
        if (resetOptions)
        {
            var defaults = Presets.DefaultOptions(preset, Settings.Current.Hardware.Length > 0 ? Settings.Current.Hardware : "auto");

            QualitySlider.Value = Math.Clamp(
                double.IsNaN(defaults.Quality) ? Presets.DefaultQuality(preset) : defaults.Quality, 0, 51);
            SpeedBox.SelectedItem = defaults.Speed.Length > 0 ? defaults.Speed : "medium";
            BitrateBox.SelectedItem = defaults.AudioBitrate > 0 ? defaults.AudioBitrate : 192;
            ScaleBox.SelectedItem = "source";
            FpsBox.SelectedItem = "source";
            AudioModeBox.SelectedIndex = 0;

            Options.Quality = defaults.Quality;
            Options.Speed = defaults.Speed;
            Options.AudioBitrate = defaults.AudioBitrate;
            Options.Scale = "source";
            Options.Fps = "source";
            Options.Audio = "auto";
            Options.Loudnorm = false;
            LoudnormBox.IsChecked = false;
        }

        Note.Text = preset.Note;

        var audioOnly = preset.AudioOnly;
        var lossless = preset.Family == "copy";
        var visual = !audioOnly;

        ResolutionRow.Visibility = visual ? Visibility.Visible : Visibility.Collapsed;
        ProresRow.Visibility = preset.QualityKind == "prores" ? Visibility.Visible : Visibility.Collapsed;
        QualityRow.Visibility = preset.HasQuality && preset.QualityKind != "size" ? Visibility.Visible : Visibility.Collapsed;
        SizeRow.Visibility = preset.QualityKind == "size" ? Visibility.Visible : Visibility.Collapsed;
        SpeedRow.Visibility = preset.Family is "x264" or "x265" or "av1" or "vp9"
            ? Visibility.Visible
            : Visibility.Collapsed;
        EncoderRow.Visibility = visual && !lossless && (Ffmpeg.Tools.Nvenc || Ffmpeg.Tools.Qsv || Ffmpeg.Tools.Amf)
            ? Visibility.Visible
            : Visibility.Collapsed;
        AudioRow.Visibility = visual ? Visibility.Visible : Visibility.Collapsed;
        BitrateBox.IsEnabled = !lossless;
        LoudnormBox.Visibility = visual && !lossless ? Visibility.Visible : Visibility.Collapsed;

        switch (preset.QualityKind)
        {
            case "crf":
                QualityLabel.Text = "Quality";
                QualitySlider.Minimum = 0;
                QualitySlider.Maximum = 51;
                QualitySlider.TickFrequency = 1;
                break;
            case "size":
                QualitySlider.Minimum = 0;
                QualitySlider.Maximum = 51;
                break;
            default:
                break;
        }

        if (preset.QualityKind == "crf")
        {
            var value = double.IsNaN(Options.Quality) ? Presets.DefaultQuality(preset) : Options.Quality;
            QualitySlider.Value = Math.Clamp(value, 0, 51);
            QualityValue.Text = $"CRF {QualitySlider.Value.ToString("0.##", CultureInfo.InvariantCulture)}";
        }

        if (preset.QualityKind == "size")
        {
            var width = double.IsNaN(Options.Quality) || Options.Quality <= 0 ? Presets.DefaultQuality(preset) : Options.Quality;
            WidthSlider.Value = Math.Clamp(width, 160, 1280);
        }

        if (preset.QualityKind == "prores")
        {
            var profile = double.IsNaN(Options.Quality) ? (int)Presets.DefaultQuality(preset) : (int)Math.Round(Options.Quality);
            ProresBox.SelectedIndex = Math.Clamp(profile, 0, ProresProfiles.Length - 1);
        }

        if (!lossless)
        {
            var hardware = Settings.Current.Hardware;
            if (hardware is not ("auto" or "none" or "nvenc" or "qsv" or "amf")) hardware = "auto";
            HardwareBox.ItemsSource = Encoders;
            HardwareBox.SelectedItem = Encoders.FirstOrDefault(o => o.Value == hardware);
            Options.Hardware = hardware;
        }
        else
        {
            Options.Hardware = "none";
        }

        ReadOptions();
        Changed?.Invoke();
    }

    private void OnQualitySlid(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_ready) return;

        QualityValue.Text = $"CRF {e.NewValue.ToString("0.##", CultureInfo.InvariantCulture)}";
        Options.Quality = e.NewValue;
        Changed?.Invoke();
    }

    private void OnWidthSlid(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_ready) return;

        WidthValue.Text = $"{e.NewValue:0}px";
        Options.Quality = e.NewValue;
        Changed?.Invoke();
    }

    private void OnOptionChanged(object sender, RoutedEventArgs e)
    {
        if (!_ready) return;
        ReadOptions();
        Changed?.Invoke();
    }

    private void ReadOptions()
    {
        if (ProresBox.SelectedIndex >= 0 && ProresBox.Visibility == Visibility.Visible)
            Options.Quality = ProresBox.SelectedIndex;

        Options.Speed = SpeedBox.SelectedItem as string ?? "";
        Options.AudioBitrate = BitrateBox.SelectedItem is int bitrate ? bitrate : 192;
        Options.Scale = ScaleBox.SelectedItem as string ?? "source";
        Options.Fps = FpsBox.SelectedItem as string ?? "source";
        Options.Hardware = (HardwareBox.SelectedItem as EncoderOption)?.Value ?? "none";
        Options.Audio = AudioModeBox.SelectedIndex switch
        {
            1 => "copy",
            2 => "none",
            _ => "auto",
        };
        Options.Loudnorm = LoudnormBox.IsChecked == true;
    }
}
