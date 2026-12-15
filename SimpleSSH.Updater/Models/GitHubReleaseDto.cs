namespace SimpleSSH.Updater.Models;

/// <summary>
/// The subset of GitHub's <c>releases/latest</c> response the updater reads.
/// </summary>
internal sealed class GitHubReleaseDto
{
    /// <summary>The release tag (for example <c>v1.2.0</c>).</summary>
    [JsonPropertyName("tag_name")]
    public string? TagName { get; set; }

    /// <summary>The release page URL.</summary>
    [JsonPropertyName("html_url")]
    public string? HtmlUrl { get; set; }
}
