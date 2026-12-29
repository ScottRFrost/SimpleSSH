using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using SimpleSSH.Core.Abstractions;
using SimpleSSH.Views;

namespace SimpleSSH.Services;

/// <summary>
/// Displays confirmation dialogs on Desktop, or delegates to an in-app overlay on SingleView (Android).
/// </summary>
public sealed class AvaloniaConfirmationService : IConfirmationPrompter
{
    private readonly SemaphoreSlim _dialogLock = new(1, 1);
    private Func<string, string, string, bool, string, Task<bool>>? _singleViewFallback;

    public void RegisterSingleViewFallback(Func<string, string, string, bool, string, Task<bool>> fallback)
    {
        _singleViewFallback = fallback;
    }

    public async Task<bool> ConfirmAsync(
        string title,
        string message,
        string confirmButtonText = "Confirm",
        bool isDestructive = false,
        string cancelButtonText = "Cancel")
    {
        await _dialogLock.WaitAsync().ConfigureAwait(false);
        try
        {
            return await Dispatcher.UIThread.InvokeAsync(async () =>
            {
                if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop &&
                    desktop.MainWindow is { IsVisible: true } owner)
                {
                    var dialog = new ConfirmDialog(title, message, confirmButtonText, isDestructive, cancelButtonText);
                    return await dialog.ShowDialog<bool>(owner);
                }

                if (_singleViewFallback is not null)
                {
                    return await _singleViewFallback(title, message, confirmButtonText, isDestructive, cancelButtonText);
                }

                return false;
            });
        }
        finally
        {
            _dialogLock.Release();
        }
    }
}
