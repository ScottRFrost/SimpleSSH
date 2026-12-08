using System.Text.Json;
using SimpleSSH.Core.Abstractions;
using SimpleSSH.Core.Models;
using SimpleSSH.Core.Serialization;

namespace SimpleSSH.Core.Services;

/// <summary>
/// Loads and saves <see cref="AppSettings"/> in the platform application data directory.
/// </summary>
public sealed class AppSettingsService
{
    private readonly string _appDataDirectory;
    private readonly string _settingsFilePath;

    public AppSettingsService(IAppPathsProvider pathsProvider)
    {
        _appDataDirectory = pathsProvider.AppDataDirectory;
        _settingsFilePath = Path.Combine(_appDataDirectory, "appsettings.json");
        Current = LoadSynchronously();
    }

    public AppSettings Current { get; private set; }

    public string DefaultProfilesFilePath => Path.Combine(_appDataDirectory, "profiles.json");

    public async Task SaveAsync(AppSettings settings)
    {
        NormalizeDefaults(settings);
        Current = settings;

        try
        {
            var dir = Path.GetDirectoryName(_settingsFilePath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            await using var stream = File.Create(_settingsFilePath);
            await JsonSerializer.SerializeAsync(stream, settings, SimpleSshJsonContext.Default.AppSettings)
                .ConfigureAwait(false);
        }
        catch
        {
            // Keep running even if settings file write fails.
        }
    }

    private AppSettings LoadSynchronously()
    {
        try
        {
            if (!File.Exists(_settingsFilePath))
            {
                return NormalizeDefaults(new AppSettings());
            }

            var json = File.ReadAllText(_settingsFilePath);
            var loaded = JsonSerializer.Deserialize(json, SimpleSshJsonContext.Default.AppSettings);
            return NormalizeDefaults(loaded ?? new AppSettings());
        }
        catch
        {
            return NormalizeDefaults(new AppSettings());
        }
    }

    private AppSettings NormalizeDefaults(AppSettings settings)
    {
        if (string.IsNullOrWhiteSpace(settings.ProfilesFilePath))
        {
            settings.ProfilesFilePath = DefaultProfilesFilePath;
        }

        if (string.IsNullOrWhiteSpace(settings.LocalShellCommand))
        {
            settings.LocalShellCommand = LocalShellDefaults.GetDefaultShellCommand();
        }

        if (string.IsNullOrWhiteSpace(settings.ProfileSyncRemotePath))
        {
            settings.ProfileSyncRemotePath = "simplessh-profiles.json";
        }

        return settings;
    }
}
