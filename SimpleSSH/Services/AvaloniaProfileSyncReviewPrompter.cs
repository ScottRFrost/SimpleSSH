using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using SimpleSSH.Core.Abstractions;
using SimpleSSH.Core.Models;
using SimpleSSH.Views;

namespace SimpleSSH.Services;

/// <summary>
/// Displays the profile sync change/deletion review dialog on Desktop, or delegates to an in-app overlay on SingleView (Android).
/// </summary>
public sealed class AvaloniaProfileSyncReviewPrompter : IProfileSyncReviewPrompter
{
    private readonly SemaphoreSlim _dialogLock = new(1, 1);
    private Func<ProfileSyncReviewRequest, CancellationToken, Task<ProfileSyncReviewResponse?>>? _singleViewFallback;

    public void RegisterSingleViewFallback(
        Func<ProfileSyncReviewRequest, CancellationToken, Task<ProfileSyncReviewResponse?>> fallback)
    {
        _singleViewFallback = fallback;
    }

    public async Task<ProfileSyncReviewResponse?> ReviewChangesAsync(
        ProfileSyncReviewRequest request,
        CancellationToken cancellationToken = default)
    {
        await _dialogLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await Dispatcher.UIThread.InvokeAsync(async () =>
            {
                if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop &&
                    desktop.MainWindow is { IsVisible: true } owner)
                {
                    var dialog = new ProfileSyncReviewDialog(request);
                    using var reg = cancellationToken.Register(() =>
                        Dispatcher.UIThread.Post(() =>
                        {
                            try { dialog.Close(null); } catch { }
                        }));
                    return await dialog.ShowDialog<ProfileSyncReviewResponse?>(owner);
                }

                if (_singleViewFallback is not null)
                {
                    return await _singleViewFallback(request, cancellationToken);
                }

                return null;
            });
        }
        finally
        {
            _dialogLock.Release();
        }
    }
}
