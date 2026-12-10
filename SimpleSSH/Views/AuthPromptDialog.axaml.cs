using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using SimpleSSH.Core.Models;

namespace SimpleSSH.Views;

/// <summary>
/// Modal desktop prompt dialog for passwords, TOTP codes, key passphrases, and SFTP names.
/// </summary>
public partial class AuthPromptDialog : Window
{
    public AuthPromptDialog()
    {
        InitializeComponent();
    }

    public AuthPromptDialog(AuthPromptRequest request) : this()
    {
        Title = request.Title;
        EndpointText.Text = request.Endpoint;

        if (!string.IsNullOrWhiteSpace(request.Instruction))
        {
            InstructionText.Text = request.Instruction.Trim();
            InstructionText.IsVisible = true;
        }

        PromptLabelText.Text = string.IsNullOrWhiteSpace(request.PromptText)
            ? "Input:"
            : request.PromptText.Trim();

        InputBox.Text = request.InitialValue ?? string.Empty;
        InputBox.PasswordChar = request.IsSecret && !request.IsTotp ? '●' : '\0';
        InputBox.PlaceholderText = request.IsTotp
            ? "Enter 6-digit code (e.g. 123456)"
            : (request.IsSecret ? "Enter password" : string.Empty);

        if (request.IsTotp && Avalonia.Application.Current?.TryGetResource("MonoFontFamily", null, out var monoObj) == true && monoObj is Avalonia.Media.FontFamily monoFont)
        {
            InputBox.FontFamily = monoFont;
        }

        SubmitButton.Content = !string.IsNullOrWhiteSpace(request.SubmitButtonText)
            ? request.SubmitButtonText.Trim()
            : (request.IsTotp ? "Verify" : "Submit");
        Opened += (_, _) =>
        {
            InputBox.Focus();
            if (!string.IsNullOrEmpty(request.InitialValue))
            {
                InputBox.SelectAll();
            }
        };
    }

    private void OnInputKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            Close(InputBox.Text ?? string.Empty);
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            Close(null);
        }
    }

    private void OnSubmitClicked(object? sender, RoutedEventArgs e) =>
        Close(InputBox.Text ?? string.Empty);

    private void OnCancelClicked(object? sender, RoutedEventArgs e) =>
        Close(null);
}
