namespace SimpleSSH.Core.Abstractions;

/// <summary>
/// Provides OS-appropriate application data directory paths for persisting settings and profiles.
/// </summary>
public interface IAppPathsProvider
{
    string AppDataDirectory { get; }
}

public sealed class DefaultAppPathsProvider : IAppPathsProvider
{
    public DefaultAppPathsProvider()
    {
        var baseDir = OperatingSystem.IsWindows() || OperatingSystem.IsAndroid()
            ? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)
            : Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);

        if (string.IsNullOrWhiteSpace(baseDir))
        {
            baseDir = AppContext.BaseDirectory;
        }

        AppDataDirectory = Path.Combine(baseDir, "SimpleSSH");
    }

    public string AppDataDirectory { get; }
}
