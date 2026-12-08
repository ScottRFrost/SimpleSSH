using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using SimpleSSH.Core.Abstractions;
using SimpleSSH.Core.Models;
using SimpleSSH.Views;

namespace SimpleSSH.Services;

/// <summary>
/// Displays serialized modal authentication dialogs on Desktop, or delegates to an in-app overlay on SingleView (Android).
/// </summary>
public sealed class AvaloniaAuthPromptService : IInteractiveAuthPrompter
{
    private readonly SemaphoreSlim _dialogLock = new(1, 1);
    private Func<AuthPromptRequest, CancellationToken, Task<string?>>? _singleViewFallback;

    public void RegisterSingleViewFallback(Func<AuthPromptRequest, CancellationToken, Task<string?>> fallback)
    {
        _singleViewFallback = fallback;
    }

    public async Task<string?> PromptAsync(AuthPromptRequest request, CancellationToken cancellationToken = default)
    {
        await _dialogLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await Dispatcher.UIThread.InvokeAsync(async () =>
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    return null;
                }

                if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop &&
                    desktop.MainWindow is { IsVisible: true } owner)
                {
                    var dialog = new AuthPromptDialog(request);
                    using var reg = cancellationToken.Register(() =>
                        Dispatcher.UIThread.Post(() =>
                        {
                            try { dialog.Close(null); } catch { }
                        }));
                    return await dialog.ShowDialog<string?>(owner);
                }

                if (_singleViewFallback is not null)
                {
                    return await _singleViewFallback(request, cancellationToken);
                }

                return null;
            });
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        finally
        {
            _dialogLock.Release();
        }
    }
}
