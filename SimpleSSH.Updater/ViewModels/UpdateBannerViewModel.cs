namespace SimpleSSH.Updater.ViewModels;

/// <summary>
/// State and actions behind the update banner. Independent of any UI framework; the control re-renders on <see cref="Changed"/>.
/// </summary>
internal sealed class UpdateBannerViewModel(
    IAppUpdateService updateService,
    Func<string, CancellationToken, Task> openUrlAsync)
{
    /// <summary>Action label shown when the app can update itself.</summary>
    private const string SelfUpdateActionText = "Restart & update";

    /// <summary>Action label shown when the user must download manually.</summary>
    private const string NotifyOnlyActionText = "Download";

    /// <summary>The update found by the last check, if any.</summary>
    private AppUpdateInfo? _update;

    /// <summary>Set once the user dismisses the banner so a late check cannot re-show it.</summary>
    private volatile bool _dismissed;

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

        if (update is null || _dismissed)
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
            try
            {
                await openUrlAsync(_update.ReleaseUrl, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                ErrorText = $"Could not open the release page: {ex.Message}";

                RaiseChanged();
            }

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
        _dismissed = true;

        IsVisible = false;

        RaiseChanged();
    }

    /// <summary>Raises <see cref="Changed"/>.</summary>
    private void RaiseChanged()
    {
        Changed?.Invoke(this, EventArgs.Empty);
    }
}
