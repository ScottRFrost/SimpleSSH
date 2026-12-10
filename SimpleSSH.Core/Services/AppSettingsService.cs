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

    public string AppDataDirectory => _appDataDirectory;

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

            var json = JsonSerializer.Serialize(settings, SimpleSshJsonContext.Default.AppSettings);
            var tempPath = _settingsFilePath + ".tmp";
            await File.WriteAllTextAsync(tempPath, json).ConfigureAwait(false);
            File.Move(tempPath, _settingsFilePath, overwrite: true);
        }
        catch
        {
            // Keep running even if settings file write fails.
        }
    }

    /// <summary>
    /// Synchronously normalizes and atomically persists <paramref name="settings"/> to disk.
    /// Used during desktop window shutdown where async writes might not finish before exit.
    /// </summary>
    public void Save(AppSettings settings)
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

            var json = JsonSerializer.Serialize(settings, SimpleSshJsonContext.Default.AppSettings);
            var tempPath = _settingsFilePath + ".tmp";
            File.WriteAllText(tempPath, json);
            File.Move(tempPath, _settingsFilePath, overwrite: true);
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

        settings.DefaultKeepAliveSeconds = settings.DefaultKeepAliveSeconds < 0
            ? AppSettings.DefaultKeepAliveIntervalSeconds
            : Math.Clamp(settings.DefaultKeepAliveSeconds, 0, 3600);

        return settings;
    }
}
