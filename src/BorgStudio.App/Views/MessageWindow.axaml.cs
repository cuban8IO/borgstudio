using Avalonia.Controls;
using Avalonia.Interactivity;

namespace BorgStudio.App.Views;

/// <summary>
/// A message with one or two buttons – the dialog result is <c>true</c> for the confirm button – or with a second way
/// (<c>false</c>) beside "Cancel" (<c>null</c>).
/// </summary>
public partial class MessageWindow : Window
{
    // Designer only.
    public MessageWindow() : this("Title", "Message", "OK", "Cancel")
    {
    }

    public MessageWindow(string title, string message, string confirmText, string? cancelText, string? alternativeText = null)
    {
        InitializeComponent();
        Title = title;
        MessageText.Text = message;
        ConfirmButton.Content = confirmText;
        CancelButton.Content = cancelText;
        CancelButton.IsVisible = cancelText is not null;
        AlternativeButton.Content = alternativeText;
        AlternativeButton.IsVisible = _choosing = alternativeText is not null;
    }

    private readonly bool _choosing;

    /// <summary>The confirm button closed it (for windows shown without <c>ShowDialog</c>).</summary>
    public bool Confirmed { get; private set; }

    private void Confirm_Click(object? sender, RoutedEventArgs e)
    {
        Confirmed = true;
        Close(_choosing ? (bool?)true : true);
    }

    private void Alternative_Click(object? sender, RoutedEventArgs e) => Close((bool?)false);

    private void Cancel_Click(object? sender, RoutedEventArgs e)
    {
        if (_choosing)
            Close((bool?)null);
        else
            Close(false);
    }
}
