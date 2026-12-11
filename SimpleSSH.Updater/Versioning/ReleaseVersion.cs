namespace SimpleSSH.Updater.Versioning;

/// <summary>
/// Parses and compares release tags and app versions (<c>v1.2.3</c>, <c>1.2.3+hash</c>, <c>1.3.0-beta.1</c>).
/// </summary>
internal static class ReleaseVersion
{
    private static readonly char[] SuffixSeparators = ['-', '+'];

    /// <summary>Removes a leading "v"/"V" from a release tag.</summary>
    /// <param name="tag">The release tag.</param>
    /// <returns>The tag without the prefix.</returns>
    public static string Normalize(string tag)
    {
        return tag.Trim().TrimStart('v', 'V');
    }

    /// <summary>Returns true when <paramref name="candidate"/> is a strictly higher version than <paramref name="current"/>.</summary>
    /// <param name="candidate">The candidate version or tag (for example a release tag).</param>
    /// <param name="current">The running version.</param>
    /// <returns>True only if both parse and the candidate is newer; pre-release/build suffixes are ignored.</returns>
    public static bool IsNewer(string? candidate, string? current)
    {
        if (!TryParse(candidate, out var candidateVersion))
        {
            return false;
        }

        if (!TryParse(current, out var currentVersion))
        {
            return false;
        }

        return candidateVersion > currentVersion;
    }

    private static bool TryParse(string? text, out Version version)
    {
        version = new Version();

        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var normalized = Normalize(text);

        var suffixIndex = normalized.IndexOfAny(SuffixSeparators);

        if (suffixIndex >= 0)
        {
            normalized = normalized[..suffixIndex];
        }

        return Version.TryParse(normalized, out version!);
    }
}
