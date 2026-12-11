using SimpleSSH.Updater.Services;
using SimpleSSH.Updater.Versioning;
using Velopack.Locators;

namespace SimpleSSH.Updater.Factories;

/// <summary>
/// Chooses between the Velopack self-updater and the notify-only release checker.
/// </summary>
internal static class AppUpdaterFactory
{
    private static readonly Lazy<HttpClient> SharedHttpClient = new(() => new HttpClient { Timeout = TimeSpan.FromSeconds(15) });

    /// <summary>Creates the update service appropriate for the current platform and install state.</summary>
    /// <param name="options">The repository that hosts releases.</param>
    /// <param name="loggerFactory">Source of loggers for the created service.</param>
    /// <returns>A Velopack service when installed on a desktop OS; otherwise the notify-only service.</returns>
    public static IAppUpdateService Create(UpdaterOptions options, ILoggerFactory loggerFactory)
    {
        if (SupportsVelopack())
        {
            var velopack = new VelopackUpdateService(options, loggerFactory.CreateLogger<VelopackUpdateService>());

            if (velopack.IsInstalled)
            {
                return velopack;
            }
        }

        return new GitHubReleaseUpdateService(
            SharedHttpClient.Value,
            options,
            AppVersion.Current(),
            loggerFactory.CreateLogger<GitHubReleaseUpdateService>());
    }

    /// <summary>Whether Velopack is usable: a supported desktop OS (false on Android) with its startup hook already run.</summary>
    private static bool SupportsVelopack()
    {
        var isDesktop = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() || OperatingSystem.IsLinux();

        // UpdateManager throws unless UpdaterBootstrap.Initialize() (VelopackApp.Run) has set the locator.
        return isDesktop && VelopackLocator.IsCurrentSet;
    }
}
