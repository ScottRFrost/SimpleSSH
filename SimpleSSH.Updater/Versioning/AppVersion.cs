using System.Reflection;

namespace SimpleSSH.Updater.Versioning;

/// <summary>
/// Reads the running app's version from the entry assembly.
/// </summary>
internal static class AppVersion
{
    /// <summary>Gets the informational version (build metadata stripped), falling back to the assembly version.</summary>
    /// <returns>The version string, or null if there is no entry assembly.</returns>
    public static string? Current()
    {
        var assembly = Assembly.GetEntryAssembly();

        if (assembly is null)
        {
            return null;
        }

        var informational = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;

        if (!string.IsNullOrWhiteSpace(informational))
        {
            var plusIndex = informational.IndexOf('+');

            return plusIndex >= 0 ? informational[..plusIndex] : informational;
        }

        return assembly.GetName().Version?.ToString(3);
    }
}
