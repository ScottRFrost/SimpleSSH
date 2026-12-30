namespace SimpleSSH.Updater.Services;

/// <summary>
/// Notify-only updater: reads the public "latest release" from GitHub and reports it when newer than the running app.
/// </summary>
internal sealed class GitHubReleaseUpdateService(
    HttpClient httpClient,
    UpdaterOptions options,
    string? currentVersion,
    ILogger<GitHubReleaseUpdateService> logger) : IAppUpdateService
{
    /// <summary>User-Agent header GitHub requires.</summary>
    private const string UserAgent = "SimpleSSH-Updater";

    /// <summary>Accept header selecting the GitHub JSON API.</summary>
    private const string AcceptHeader = "application/vnd.github+json";

    /// <inheritdoc />
    public string? CurrentVersion => currentVersion;

    /// <inheritdoc />
    public UpdateMode Mode => UpdateMode.NotifyOnly;

    /// <inheritdoc />
    public async Task<AppUpdateInfo?> CheckForUpdateAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, options.LatestReleaseApiUrl);

            request.Headers.UserAgent.ParseAdd(UserAgent);

            request.Headers.Accept.ParseAdd(AcceptHeader);

            using var response = await httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning("Update check failed with status {StatusCode}", (int)response.StatusCode);

                return null;
            }

            var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);

            await using (stream.ConfigureAwait(false))
            {
                var release = await JsonSerializer.DeserializeAsync(stream, UpdaterJsonContext.Default.GitHubReleaseDto, cancellationToken).ConfigureAwait(false);

                if (release?.TagName is null || !ReleaseVersion.IsNewer(release.TagName, currentVersion))
                {
                    return null;
                }

                var version = ReleaseVersion.Normalize(release.TagName);

                return new AppUpdateInfo(version, release.HtmlUrl ?? options.GetReleasePageUrl(version));
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Update check failed");

            return null;
        }
    }

    /// <inheritdoc />
    public Task ApplyAndRestartAsync(CancellationToken cancellationToken)
    {
        throw new NotSupportedException("This build cannot update itself; open the release page instead.");
    }
}
