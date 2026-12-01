using System.Windows;
using System.Windows.Controls;

namespace CrossCut.Dialogs;

/// <summary>
/// The shortcut reference, and the first-run walkthrough that shares its shell.
/// Copy is the Electron build's own, so the two windows say the same thing.
/// </summary>
public partial class ShortcutsDialog : UserControl
{
    private static readonly (string Title, string Body)[] Workflow =
    {
        ("1 · Bring in recordings",
            "Open media, or drop files anywhere in the window. Every recording is appended to the timeline in order; nothing is copied or moved."),
        ("2 · Cut",
            "Space plays. Put the playhead inside a fragment and press M to split, D to cut it out, S to keep it, F to cut the fragment before it. I flips every kept and cut fragment."),
        ("3 · Zoom in",
            "Scroll on the timeline to move through the project, Ctrl+scroll to zoom around the pointer. + and − step through the zoom levels, 0 fits the whole project, and the ⋮ button lists every level from 5 minutes down to frames. Drag a fragment edge to move the cut."),
        ("4 · Export",
            "Lossless copy is instant and exact. Smart render re-encodes only the frames around a cut. Re-encode is for changing format. Everything lands in the queue, where the log for any job is one click away."),
    };

    private static readonly (string Keys, string Action)[] Keys =
    {
        ("Space", "Play / pause the preview"),
        (", · .", "One frame back / forward (Shift for a whole second)"),
        ("M or L", "Split the fragment at the playhead"),
        ("D", "Cut out the selected fragment"),
        ("S", "Keep the selected fragment"),
        ("F", "Cut out the fragment before the selected one"),
        ("I", "Invert: swap every kept and cut fragment"),
        ("Delete", "Remove the selected marker"),
        ("Home / End", "Start / end of the project"),
        ("Alt+Home / Alt+End", "Start / end of the recording under the playhead"),
        ("Alt+Left / Alt+Right", "Scroll the timeline by a tenth of the view"),
        ("+ / −", "Zoom in / out"),
        ("0", "Fit the whole project in the timeline"),
        ("Ctrl+Z / Ctrl+Shift+Z", "Undo / redo a cut"),
        ("Ctrl+S", "Save the current project"),
        ("Ctrl+C", "Clear every cut and marker"),
        ("?", "Open this reference"),
    };

    public event Action? CloseRequested;
    public event Action? DismissRequested;

    public ShortcutsDialog(bool firstRun)
    {
        InitializeComponent();

        TitleText.Text = firstRun ? "Welcome to CrossCut" : "Keyboard shortcuts";
        SubText.Text = firstRun
            ? "Four steps from a raw recording to an export. Press ? any time to see this again."
            : "Everything works from the keyboard while the timeline has focus.";

        PrimaryButton.Content = firstRun ? "Start editing" : "Close";
        DismissButton.Visibility = firstRun ? Visibility.Collapsed : Visibility.Visible;

        var body = (Style)FindResource("MutedText");
        var kbd = (Style)FindResource("Kbd");
        var kbdText = (Style)FindResource("KbdText");

        foreach (var (title, text) in Workflow)
        {
            var step = new StackPanel { Margin = new Thickness(0, 0, 0, 14) };
            step.Children.Add(new TextBlock { Text = title, FontSize = 13, FontWeight = FontWeights.SemiBold });
            step.Children.Add(new TextBlock
            {
                Text = text,
                Style = body,
                Margin = new Thickness(0, 4, 0, 0),
                LineHeight = 17,
                TextWrapping = TextWrapping.Wrap,
            });
            StepsPanel.Children.Add(step);
        }

        foreach (var (keys, action) in Keys)
        {
            var row = new Grid { Margin = new Thickness(0, 0, 0, 6) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(132) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var border = new Border { Style = kbd, HorizontalAlignment = HorizontalAlignment.Stretch };
            border.Child = new TextBlock
            {
                Text = keys,
                Style = kbdText,
                TextWrapping = TextWrapping.NoWrap,
                TextTrimming = TextTrimming.CharacterEllipsis,
            };
            Grid.SetColumn(border, 0);
            row.Children.Add(border);

            var label = new TextBlock
            {
                Text = action,
                Style = body,
                Margin = new Thickness(10, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
                TextWrapping = TextWrapping.Wrap,
            };
            Grid.SetColumn(label, 1);
            row.Children.Add(label);

            KeysPanel.Children.Add(row);
        }
    }

    private void OnClose(object sender, RoutedEventArgs e) => CloseRequested?.Invoke();

    private void OnDismiss(object sender, RoutedEventArgs e) => DismissRequested?.Invoke();
}
