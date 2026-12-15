namespace SimpleSSH.Updater.Versioning;

/// <summary>
/// Reads the running app's version from this assembly (which shares the solution-wide version), falling back to the entry assembly.
/// </summary>
internal static class AppVersion
{
    /// <summary>Separator that starts build metadata in an informational version.</summary>
    private const char BuildMetadataSeparator = '+';

    /// <summary>Number of version fields reported from the numeric assembly version.</summary>
    private const int VersionFieldCount = 3;

    /// <summary>Gets the informational version (build metadata stripped), falling back to the assembly version.</summary>
    /// <returns>The version string, or null if it cannot be determined.</returns>
    public static string? Current()
    {
        return ReadVersion(typeof(AppVersion).Assembly) ?? ReadVersion(Assembly.GetEntryAssembly());
    }

    /// <summary>Reads the version from one assembly.</summary>
    /// <param name="assembly">The assembly, or null.</param>
    /// <returns>The version string, or null when the assembly is null or carries none.</returns>
    private static string? ReadVersion(Assembly? assembly)
    {
        if (assembly is null)
        {
            return null;
        }

        var informational = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;

        if (!string.IsNullOrWhiteSpace(informational))
        {
            var plusIndex = informational.IndexOf(BuildMetadataSeparator);

            return plusIndex >= 0 ? informational[..plusIndex] : informational;
        }

        return assembly.GetName().Version?.ToString(VersionFieldCount);
    }
}
