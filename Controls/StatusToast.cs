using System.Windows;
using System.Windows.Controls;

namespace CrossCut.Controls;

/// <summary>
/// The status line the window writes into. Reporting every change lets the
/// window show it the way the Electron app shows a toast, without every call
/// site knowing about the toast.
/// </summary>
public sealed class StatusTextBlock : TextBlock
{
    public static readonly DependencyProperty StatusProperty = DependencyProperty.Register(
        nameof(Status),
        typeof(string),
        typeof(StatusTextBlock),
        new PropertyMetadata("", OnStatusChanged));

    public event Action<string>? TextSet;

    /// <summary>Alias of <see cref="TextBlock.Text"/> that reports every change.</summary>
    public string Status
    {
        get => (string)GetValue(StatusProperty);
        set => SetValue(StatusProperty, value);
    }

    private static void OnStatusChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var self = (StatusTextBlock)d;
        self.Text = e.NewValue as string ?? "";
        self.TextSet?.Invoke(self.Text);
    }
}
