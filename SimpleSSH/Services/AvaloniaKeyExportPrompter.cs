using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using SimpleSSH.Core.Abstractions;
using SimpleSSH.Views;

namespace SimpleSSH.Services;

/// <summary>
/// Prompts the user to export a public key or an optionally password-protected private SSH key.
/// </summary>
public sealed class AvaloniaKeyExportPrompter : IKeyExportPrompter
{
    private Func<string, CancellationToken, Task<KeyExportChoice?>>? _singleViewFallback;

    public void RegisterSingleViewFallback(Func<string, CancellationToken, Task<KeyExportChoice?>> fallback)
    {
        _singleViewFallback = fallback;
    }

    public async Task<KeyExportChoice?> PromptExportOptionsAsync(string keyName, CancellationToken cancellationToken = default)
    {
        return await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop &&
                desktop.MainWindow is { IsVisible: true } owner)
            {
                var dialog = new KeyExportDialog(keyName);
                using var reg = cancellationToken.Register(() =>
                    Dispatcher.UIThread.Post(() =>
                    {
                        try { dialog.Close(null); } catch { }
                    }));
                return await dialog.ShowDialog<KeyExportChoice?>(owner);
            }

            if (_singleViewFallback is not null)
            {
                return await _singleViewFallback(keyName, cancellationToken);
            }

            return null;
        });
    }
}
