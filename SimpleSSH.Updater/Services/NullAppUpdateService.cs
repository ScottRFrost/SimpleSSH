namespace SimpleSSH.Updater.Services;

/// <summary>
/// Fallback service that never reports an update; used when the real service cannot be created.
/// </summary>
internal sealed class NullAppUpdateService : IAppUpdateService
{
    /// <inheritdoc />
    public string? CurrentVersion => null;

    /// <inheritdoc />
    public UpdateMode Mode => UpdateMode.NotifyOnly;

    /// <inheritdoc />
    public Task<AppUpdateInfo?> CheckForUpdateAsync(CancellationToken cancellationToken)
    {
        return Task.FromResult<AppUpdateInfo?>(null);
    }

    /// <inheritdoc />
    public Task ApplyAndRestartAsync(CancellationToken cancellationToken)
    {
        throw new NotSupportedException("Updates are unavailable.");
    }
}
