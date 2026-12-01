using System.Windows;
using System.Windows.Controls;
using CrossCut.Core;

namespace CrossCut.Dialogs;

/// <summary>
/// Shown when the window is closed, before the app actually exits: the queue
/// first, then the support card, exactly as the Electron build words it.
/// </summary>
public partial class QuitDialog : UserControl
{
    public event Action? CancelRequested;
    public event Action? QuitRequested;

    /// <summary>Set by the support card's checkbox; absent on a busy warning.</summary>
    public bool DontShowAgain =>
        DonateCard.Visibility == Visibility.Visible && HideQuitPrompt.IsChecked == true;

    public QuitDialog(int running, int queued, bool support)
    {
        InitializeComponent();

        var busy = running + queued > 0;

        Mark.Text = busy ? "⏳" : "✕";
        Mark.FontSize = busy ? 26 : 19;

        if (busy)
        {
            Title.Text = running > 0 ? "Still encoding" : "Queue still waiting";

            var message = running > 0
                ? $"{running} job{(running == 1 ? " is" : "s are")} still encoding" +
                  (queued > 0 ? $" and {queued} more {(queued == 1 ? "is" : "are")} waiting" : "") +
                  $". Closing now cancels {(running == 1 ? "it" : "them")} and leaves a partial file behind."
                : $"{queued} job{(queued == 1 ? " is" : "s are")} still in the queue. " +
                  $"{(queued == 1 ? "It has" : "They have")} not started yet, and closing keeps {(queued == 1 ? "it" : "them")} for the next launch.";

            Message.Text = message;
            Message.Visibility = Visibility.Visible;

            if (queued > 0 && running == 0)
            {
                Keeps.Visibility = Visibility.Visible;
            }

            Title.FontSize = 16;
        }
        else
        {
            Title.Text = "Thanks for using CrossCut";
            Message.Text = "It is free, has no ads and no account, and it always will be. If it saved you a few hours, you can buy me a coffee.";
            Message.Visibility = Visibility.Visible;

            if (support)
            {
                DonateCard.Visibility = Visibility.Visible;
            }
        }

        CancelButton.Content = running > 0 ? "Keep encoding" : busy ? "Keep the queue" : "Keep editing";
        QuitButton.Content = running > 0
            ? (running == 1 ? "Quit and stop the job" : "Quit and stop the jobs")
            : "Close CrossCut";
    }

    private void OnCancel(object sender, RoutedEventArgs e) => CancelRequested?.Invoke();

    private void OnQuit(object sender, RoutedEventArgs e) => QuitRequested?.Invoke();

    private void OnDonate(object sender, RoutedEventArgs e) => Links.Open(Links.DonateUrl);
}
