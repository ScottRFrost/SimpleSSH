namespace SimpleSSH.Updater.Versioning;

/// <summary>
/// Parses and compares release tags and app versions (<c>v1.2.3</c>, <c>1.2.3+hash</c>, <c>1.3.0-beta.1</c>).
/// </summary>
internal static class ReleaseVersion
{
    /// <summary>Appended to a bare major number so it parses as a version.</summary>
    private const string MissingMinorSuffix = ".0";

    /// <summary>Characters that start a pre-release or build suffix.</summary>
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

    /// <summary>Parses a tag or version, ignoring prefix and suffix; a bare number such as "2" is read as "2.0".</summary>
    /// <param name="text">The tag or version text.</param>
    /// <param name="version">The parsed version, or an empty one on failure.</param>
    /// <returns>True when parsing succeeded.</returns>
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

        if (!normalized.Contains('.'))
        {
            normalized += MissingMinorSuffix;
        }

        return Version.TryParse(normalized, out version!);
    }
}
