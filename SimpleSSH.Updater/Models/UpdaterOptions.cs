namespace SimpleSSH.Updater.Models;

/// <summary>
/// Identifies the public GitHub repository that hosts SimpleSSH releases.
/// </summary>
/// <param name="Owner">The repository owner.</param>
/// <param name="Repository">The repository name.</param>
public sealed record UpdaterOptions(string Owner, string Repository)
{
    /// <summary>The release source used by the shipped app.</summary>
    public static UpdaterOptions Default { get; } = new("ScottRFrost", "SimpleSSH");

    /// <summary>The repository web URL, as expected by Velopack's GitHub source.</summary>
    public string RepositoryUrl => $"https://github.com/{Owner}/{Repository}";

    /// <summary>The unauthenticated "latest release" API endpoint.</summary>
    public string LatestReleaseApiUrl => $"https://api.github.com/repos/{Owner}/{Repository}/releases/latest";

    /// <summary>Builds the release page URL for a version (a leading "v" on the tag is added here).</summary>
    /// <param name="version">The version without a leading "v".</param>
    /// <returns>The release page URL.</returns>
    public string GetReleasePageUrl(string version) => $"{RepositoryUrl}/releases/tag/v{version}";
}
