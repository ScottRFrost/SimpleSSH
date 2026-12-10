using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using SimpleSSH.Core.Abstractions;
using SimpleSSH.Views;

namespace SimpleSSH.Services;

/// <summary>
/// Prompts the user for optional secrets to include when exporting a connection profile to JSON.
/// </summary>
public sealed class AvaloniaConnectionExportPrompter : IConnectionExportPrompter
{
    private Func<ConnectionExportPromptRequest, CancellationToken, Task<ConnectionExportChoice?>>? _singleViewFallback;

    public void RegisterSingleViewFallback(
        Func<ConnectionExportPromptRequest, CancellationToken, Task<ConnectionExportChoice?>> fallback)
    {
        _singleViewFallback = fallback;
    }

    public async Task<ConnectionExportChoice?> PromptExportOptionsAsync(
        ConnectionExportPromptRequest request,
        CancellationToken cancellationToken = default)
    {
        return await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop &&
                desktop.MainWindow is { IsVisible: true } owner)
            {
                var dialog = new ConnectionExportDialog(request);
                using var reg = cancellationToken.Register(() =>
                    Dispatcher.UIThread.Post(() =>
                    {
                        try { dialog.Close(null); } catch { }
                    }));
                return await dialog.ShowDialog<ConnectionExportChoice?>(owner);
            }

            if (_singleViewFallback is not null)
            {
                return await _singleViewFallback(request, cancellationToken);
            }

            return null;
        });
    }
}
