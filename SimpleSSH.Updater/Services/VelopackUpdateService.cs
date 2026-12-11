namespace SimpleSSH.Updater.Services;

/// <summary>
/// Self-updating implementation backed by Velopack, reading packages straight from the public GitHub releases.
/// </summary>
internal sealed class VelopackUpdateService : IAppUpdateService
{
    /// <summary>Repository settings used to build release page URLs.</summary>
    private readonly UpdaterOptions _options;

    /// <summary>Logger for check failures.</summary>
    private readonly ILogger<VelopackUpdateService> _logger;

    /// <summary>Velopack manager that checks, downloads and applies updates.</summary>
    private readonly UpdateManager _manager;

    /// <summary>The update found by the last check, applied by <see cref="ApplyAndRestartAsync"/>.</summary>
    private UpdateInfo? _pendingUpdate;

    /// <summary>Creates the service for the given release source.</summary>
    /// <param name="options">The repository that hosts releases.</param>
    /// <param name="logger">Logger for check failures.</param>
    public VelopackUpdateService(UpdaterOptions options, ILogger<VelopackUpdateService> logger)
    {
        _options = options;

        _logger = logger;

        _manager = new UpdateManager(new GithubSource(options.RepositoryUrl, null, false));
    }

    /// <summary>True when the app was installed by Velopack (false for IDE runs and loose-folder runs).</summary>
    public bool IsInstalled => _manager.IsInstalled;

    /// <inheritdoc />
    public string? CurrentVersion => _manager.CurrentVersion?.ToString();

    /// <inheritdoc />
    public UpdateMode Mode => UpdateMode.SelfUpdate;

    /// <inheritdoc />
    public async Task<AppUpdateInfo?> CheckForUpdateAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        try
        {
            // Velopack's check API does not accept a cancellation token.
            var update = await _manager.CheckForUpdatesAsync().ConfigureAwait(false);

            if (update is null)
            {
                return null;
            }

            _pendingUpdate = update;

            var version = update.TargetFullRelease.Version.ToString();

            return new AppUpdateInfo(version, _options.GetReleasePageUrl(version));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Update check failed");

            return null;
        }
    }

    /// <inheritdoc />
    public async Task ApplyAndRestartAsync(CancellationToken cancellationToken)
    {
        var update = _pendingUpdate ?? throw new InvalidOperationException("No update has been found; call CheckForUpdateAsync first.");

        await _manager.DownloadUpdatesAsync(update, cancelToken: cancellationToken).ConfigureAwait(false);

        _manager.ApplyUpdatesAndRestart(update);
    }
}
