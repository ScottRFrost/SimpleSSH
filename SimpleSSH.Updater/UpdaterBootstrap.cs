using Velopack;

namespace SimpleSSH.Updater;

/// <summary>
/// Startup hook that lets Velopack handle install/uninstall/update command lines.
/// </summary>
public static class UpdaterBootstrap
{
    /// <summary>
    /// Runs Velopack's startup hooks. Call this first in <c>Main</c>, before any UI is created. No-op on platforms without Velopack.
    /// </summary>
    public static void Initialize()
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsMacOS() && !OperatingSystem.IsLinux())
        {
            return;
        }

        VelopackApp.Build().Run();
    }
}
