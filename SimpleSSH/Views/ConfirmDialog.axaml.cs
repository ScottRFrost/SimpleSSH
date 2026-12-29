using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace SimpleSSH.Views;

/// <summary>
/// Modal desktop confirmation dialog used before destructive actions.
/// </summary>
public partial class ConfirmDialog : Window
{
    public ConfirmDialog()
    {
        InitializeComponent();
    }

    public ConfirmDialog(string title, string message, string confirmButtonText, bool isDestructive, string cancelButtonText = "Cancel") : this()
    {
        Title = title;
        MessageText.Text = message;
        ConfirmButton.Content = string.IsNullOrWhiteSpace(confirmButtonText) ? "Confirm" : confirmButtonText;
        CancelButton.Content = string.IsNullOrWhiteSpace(cancelButtonText) ? "Cancel" : cancelButtonText;
        ConfirmButton.Classes.Add(isDestructive ? "danger" : "accent");

        Opened += (_, _) => CancelButton.Focus();
    }

    private void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            Close(false);
        }
        else if (e.Key == Key.Enter && ConfirmButton.IsFocused)
        {
            e.Handled = true;
            Close(true);
        }
    }

    private void OnConfirmClicked(object? sender, RoutedEventArgs e) => Close(true);

    private void OnCancelClicked(object? sender, RoutedEventArgs e) => Close(false);
}
