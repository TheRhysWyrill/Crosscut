using System.Windows;
using System.Windows.Controls;
using CrossCut.Core;

namespace CrossCut.Dialogs;

/// <summary>
/// About CrossCut: what it is, what it does, who made it, and the support card
/// the Electron window shows beside it.
/// </summary>
public partial class AboutDialog : UserControl
{
    private static readonly string[] Features =
    {
        "Lossless cutting copies the streams straight out of the source, so trimming a huge file takes seconds instead of a re-encode.",
        "Several files on one timeline, cut, reordered and joined into a single export in one pass.",
        "Batch encoding to H.264, HEVC, AV1 and ProRes, with hardware acceleration, fades and soft wipes between fragments.",
        "No upload, no cloud, no account. Everything runs locally on the bundled FFmpeg.",
    };

    public event Action? CloseRequested;

    /// <summary>Raised once the downloaded setup is running; the window closes.</summary>
    public event Action? InstallRequested;

    public AboutDialog(ToolReport tools)
    {
        InitializeComponent();

        var version = typeof(AboutDialog).Assembly.GetName().Version;
        VersionText.Text = version is null
            ? "Lossless video cutting and batch encoding"
            : $"Version {version.Major}.{version.Minor}.{version.Build} · Lossless video cutting and batch encoding";

        foreach (var line in Features)
        {
            Bullets.Children.Add(new TextBlock
            {
                Text = $"•  {line}",
                FontSize = 12,
                Foreground = (System.Windows.Media.Brush)FindResource("Dim"),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 5),
                LineHeight = 17,
            });
        }

        FfmpegText.Text = tools.Ok
            ? $"Bundled FFmpeg {tools.Version.Split('-')[0]}, GPLv3, built by gyan.dev. Source and licence text ship next to the app."
            : "FFmpeg, GPLv3, built by gyan.dev. Source and licence text ship next to the app.";

        DonateButton.Content = Links.DonateLabel;

        // The update check runs in the background once a release build starts, so
        // the button reflects whatever state it reached before About was opened.
        AppUpdate.Changed += OnUpdateChanged;
        Unloaded += (_, _) => AppUpdate.Changed -= OnUpdateChanged;
        RenderUpdate();
    }

    private void OnUpdateChanged() => Dispatcher.BeginInvoke(new Action(RenderUpdate));

    private void RenderUpdate()
    {
        var status = AppUpdate.Status;
        var busy = status.State is AppUpdateState.Checking or AppUpdateState.Downloading;

        UpdateButton.Content = status.State switch
        {
            AppUpdateState.Checking => "Checking…",
            AppUpdateState.Downloading => $"Downloading {status.Percent}%",
            AppUpdateState.Ready => $"Restart and install {status.Version}",
            _ => "Check for updates",
        };
        UpdateButton.IsEnabled = !busy;
        UpdateText.Text = status.Message;
    }

    private async void OnUpdateButton(object sender, RoutedEventArgs e)
    {
        if (AppUpdate.Status.State == AppUpdateState.Ready)
        {
            if (AppUpdate.Install()) InstallRequested?.Invoke();
            return;
        }

        if (AppUpdate.Status.State is AppUpdateState.Checking or AppUpdateState.Downloading) return;
        await AppUpdate.CheckAsync();
        RenderUpdate();
    }

    private void OnClose(object sender, RoutedEventArgs e) => CloseRequested?.Invoke();

    private void OnDonate(object sender, RoutedEventArgs e) => Links.Open(Links.DonateUrl);
}
