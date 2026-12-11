namespace SimpleSSH.Updater.Interfaces;

/// <summary>
/// Host-specific update capability: self-update on installed desktop builds, notify-only elsewhere.
/// </summary>
internal interface IAppUpdateService
{
    /// <summary>The running app version, or null if it cannot be determined.</summary>
    string? CurrentVersion { get; }

    /// <summary>How an available update is applied.</summary>
    UpdateMode Mode { get; }

    /// <summary>Checks for a newer release. Returns null when up to date or when the check fails.</summary>
    /// <param name="cancellationToken">Cancels the check.</param>
    /// <returns>The available update, or null.</returns>
    Task<AppUpdateInfo?> CheckForUpdateAsync(CancellationToken cancellationToken);

    /// <summary>Downloads, installs and restarts the app. Only valid for <see cref="UpdateMode.SelfUpdate"/>.</summary>
    /// <param name="cancellationToken">Cancels the download.</param>
    /// <returns>A task that completes if the restart did not happen; throws on failure.</returns>
    Task ApplyAndRestartAsync(CancellationToken cancellationToken);
}
