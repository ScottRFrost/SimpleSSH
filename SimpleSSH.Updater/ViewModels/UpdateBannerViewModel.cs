namespace SimpleSSH.Updater.ViewModels;

/// <summary>
/// State and actions behind the update banner. Independent of any UI framework; the control re-renders on <see cref="Changed"/>.
/// </summary>
internal sealed class UpdateBannerViewModel(
    IAppUpdateService updateService,
    Func<string, CancellationToken, Task> openUrlAsync)
{
    private const string SelfUpdateActionText = "Restart & update";

    private const string NotifyOnlyActionText = "Download";

    private AppUpdateInfo? _update;

    /// <summary>Raised after any state change. May be raised from a background thread.</summary>
    public event EventHandler? Changed;

    /// <summary>True while an update is available and the banner has not been dismissed.</summary>
    public bool IsVisible { get; private set; }

    /// <summary>True while an update is being downloaded and applied.</summary>
    public bool IsBusy { get; private set; }

    /// <summary>The banner text.</summary>
    public string Message { get; private set; } = string.Empty;

    /// <summary>The primary button label.</summary>
    public string ActionText { get; private set; } = string.Empty;

    /// <summary>The last apply error, or null.</summary>
    public string? ErrorText { get; private set; }

    /// <summary>Checks for an update and shows the banner if one exists.</summary>
    /// <param name="cancellationToken">Cancels the check.</param>
    /// <returns>A task that completes when the check finishes.</returns>
    public async Task CheckAsync(CancellationToken cancellationToken)
    {
        var update = await updateService.CheckForUpdateAsync(cancellationToken).ConfigureAwait(false);

        if (update is null)
        {
            return;
        }

        _update = update;

        Message = $"SimpleSSH {update.Version} is available.";

        ActionText = updateService.Mode == UpdateMode.SelfUpdate ? SelfUpdateActionText : NotifyOnlyActionText;

        IsVisible = true;

        RaiseChanged();
    }

    /// <summary>Runs the primary action: apply and restart, or open the release page.</summary>
    /// <param name="cancellationToken">Cancels the action.</param>
    /// <returns>A task that completes when the action finishes (a successful self-update restarts the app).</returns>
    public async Task ActAsync(CancellationToken cancellationToken)
    {
        if (_update is null || IsBusy)
        {
            return;
        }

        if (updateService.Mode == UpdateMode.NotifyOnly)
        {
            await openUrlAsync(_update.ReleaseUrl, cancellationToken).ConfigureAwait(false);

            return;
        }

        IsBusy = true;

        ErrorText = null;

        RaiseChanged();

        try
        {
            await updateService.ApplyAndRestartAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ErrorText = $"Update failed: {ex.Message}";
        }
        finally
        {
            IsBusy = false;

            RaiseChanged();
        }
    }

    /// <summary>Hides the banner for this session.</summary>
    public void Dismiss()
    {
        IsVisible = false;

        RaiseChanged();
    }

    private void RaiseChanged()
    {
        Changed?.Invoke(this, EventArgs.Empty);
    }
}
