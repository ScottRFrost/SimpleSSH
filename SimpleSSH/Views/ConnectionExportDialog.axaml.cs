using Avalonia.Controls;
using Avalonia.Interactivity;
using SimpleSSH.Core.Abstractions;

namespace SimpleSSH.Views;

/// <summary>
/// Modal desktop dialog letting users choose which saved credentials to include in a connection export.
/// </summary>
public partial class ConnectionExportDialog : Window
{
    public ConnectionExportDialog()
    {
        InitializeComponent();
    }

    public ConnectionExportDialog(ConnectionExportPromptRequest request) : this()
    {
        ProfileTitleText.Text = $"Export Connection: {request.ProfileName}";
        SshKeyOptionRow.IsVisible = request.HasSavedSshKey;
        SshKeyLabelText.Text = request.SshKeyLabel ?? string.Empty;
        PasswordOptionRow.IsVisible = request.HasSavedPassword;
        TotpOptionRow.IsVisible = request.HasSavedTotpKey;

        IncludeSshKeyToggle.IsChecked = false;
        IncludePasswordToggle.IsChecked = false;
        IncludeTotpToggle.IsChecked = false;

        var hasAnySecret = request.HasSavedSshKey || request.HasSavedPassword || request.HasSavedTotpKey;
        OptionsPanel.IsVisible = hasAnySecret;
        NoSecretsNoteText.IsVisible = !hasAnySecret;
    }

    private void OnExportClicked(object? sender, RoutedEventArgs e)
    {
        Close(new ConnectionExportChoice(
            IncludeSshKey: SshKeyOptionRow.IsVisible && IncludeSshKeyToggle.IsChecked == true,
            IncludePassword: PasswordOptionRow.IsVisible && IncludePasswordToggle.IsChecked == true,
            IncludeTotpKey: TotpOptionRow.IsVisible && IncludeTotpToggle.IsChecked == true));
    }

    private void OnCancelClicked(object? sender, RoutedEventArgs e)
    {
        Close(null);
    }
}
