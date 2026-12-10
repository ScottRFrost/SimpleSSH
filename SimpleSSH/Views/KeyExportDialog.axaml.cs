using Avalonia.Controls;
using Avalonia.Interactivity;
using SimpleSSH.Core.Abstractions;

namespace SimpleSSH.Views;

/// <summary>
/// Modal desktop dialog for exporting a public key or an optionally encrypted private SSH key.
/// </summary>
public partial class KeyExportDialog : Window
{
    public KeyExportDialog()
    {
        InitializeComponent();
    }

    public KeyExportDialog(string keyName) : this()
    {
        KeyNameText.Text = $"Export Key: {keyName}";
    }

    private void OnExportTypeChanged(object? sender, RoutedEventArgs e)
    {
        PrivatePasswordPanel.IsVisible = PrivateKeyRadio.IsChecked == true;
        ValidationErrorText.IsVisible = false;
    }

    private void OnExportClicked(object? sender, RoutedEventArgs e)
    {
        var exportPrivate = PrivateKeyRadio.IsChecked == true;
        if (!exportPrivate)
        {
            Close(new KeyExportChoice(ExportPrivateKey: false, ExportPassword: null));
            return;
        }

        var pw = PasswordBox.Text ?? string.Empty;
        var confirm = ConfirmPasswordBox.Text ?? string.Empty;
        if (!string.IsNullOrEmpty(pw) || !string.IsNullOrEmpty(confirm))
        {
            if (pw != confirm)
            {
                ValidationErrorText.Text = "Passphrase and confirmation do not match.";
                ValidationErrorText.IsVisible = true;
                return;
            }
        }

        Close(new KeyExportChoice(
            ExportPrivateKey: true,
            ExportPassword: string.IsNullOrEmpty(pw) ? null : pw));
    }

    private void OnCancelClicked(object? sender, RoutedEventArgs e)
    {
        Close(null);
    }
}
