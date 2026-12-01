using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using CrossCut.Controls;
using CrossCut.Core;

namespace CrossCut.Dialogs;

/// <summary>
/// One job in full: what it produced, whether the audio still lines up, why it
/// failed and every line FFmpeg printed — the Electron build's `JobLog.tsx`.
/// </summary>
public partial class JobLogDialog : UserControl
{
    public event Action? CloseRequested;

    public JobLogDialog(QueueJob job)
    {
        InitializeComponent();

        TitleText.Text = job.Label;
        SubText.Text = Describe(job);

        if (job.Outputs.Count > 0)
        {
            OutputSection.Visibility = Visibility.Visible;
            foreach (var output in job.Outputs) OutputItems.Children.Add(BuildOutput(output));
        }

        var sync = job.Outputs.Select(o => o.Sync).FirstOrDefault(s => s is not null);
        if (sync is not null)
        {
            SyncSection.Visibility = Visibility.Visible;
            SyncVideo.Text = $"{sync.VideoDuration.ToString("0.000", CultureInfo.InvariantCulture)}s";
            SyncAudio.Text = $"{sync.AudioDuration.ToString("0.000", CultureInfo.InvariantCulture)}s";
            SyncDrift.Text = $"{sync.DeltaMs} ms";
            SyncDrift.Foreground = (System.Windows.Media.Brush)FindResource(sync.Ok ? "Text" : "Err");
            SyncVerdict.Text = sync.Ok
                ? "Audio and video line up within 150 ms."
                : "Audio and video lengths differ. Use the Sync tab to repair the file without re-encoding video.";
        }

        if (job.Error.Length > 0)
        {
            ErrorBox.Visibility = Visibility.Visible;
            ErrorText.Text = job.Error;
        }

        LogText.Text = job.Log.Count == 0 ? "No output yet." : string.Join("\n", job.Log);
        if (job.Log.Count == 0) LogText.Foreground = (System.Windows.Media.Brush)FindResource("Muted");

        Loaded += (_, _) => LogScroll.ScrollToEnd();
    }

    private static string Describe(QueueJob job)
    {
        var status = job.Status switch
        {
            JobStatus.Queued => "queued",
            JobStatus.Running => "running",
            JobStatus.Done => "done",
            JobStatus.Error => "failed",
            JobStatus.Canceled => "canceled",
            _ => "interrupted",
        };

        var text = $"{job.Type} · {status}";

        if (job.Status == JobStatus.Running)
            return text + $" · {job.Progress:0}%";

        if (job.StartedAt > 0 && job.FinishedAt > job.StartedAt)
            return text + $" · took {TimelineControl.Clock((job.FinishedAt - job.StartedAt) / 1000.0)}";

        return text;
    }

    private UIElement BuildOutput(JobOutput output)
    {
        var panel = new Border
        {
            Background = (Brush)FindResource("PanelRaised"),
            BorderBrush = (Brush)FindResource("Line"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(7),
            Padding = new Thickness(10, 8, 10, 8),
            Margin = new Thickness(0, 0, 0, 6),
        };

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(new TextBlock
        {
            Text = output.Path,
            FontFamily = new System.Windows.Media.FontFamily("Consolas"),
            FontSize = 11,
            TextTrimming = TextTrimming.CharacterEllipsis,
            ToolTip = output.Path,
        });

        var bits = new List<string>();
        if (output.Size > 0) bits.Add(Size(output.Size));
        if (output.Duration > 0) bits.Add(TimelineControl.Clock(output.Duration));
        text.Children.Add(new TextBlock
        {
            Text = string.Join(" · ", bits),
            FontSize = 10,
            Margin = new Thickness(0, 2, 0, 0),
            Foreground = (Brush)FindResource("Muted"),
        });

        Grid.SetColumn(text, 0);
        grid.Children.Add(text);

        var reveal = new Button
        {
            Style = (Style)FindResource("BtnSm"),
            Content = "Show in folder",
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(10, 0, 0, 0),
        };
        reveal.Click += (_, _) => Links.Reveal(output.Path);
        Grid.SetColumn(reveal, 1);
        grid.Children.Add(reveal);

        panel.Child = grid;
        return panel;
    }


    private static string Size(long bytes)
    {
        string[] units = { "B", "KB", "MB", "GB", "TB" };
        var value = (double)bytes;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        return $"{value.ToString(value >= 100 || unit == 0 ? "0" : "0.0", CultureInfo.InvariantCulture)} {units[unit]}";
    }

    private void OnClose(object sender, RoutedEventArgs e) => CloseRequested?.Invoke();
}
