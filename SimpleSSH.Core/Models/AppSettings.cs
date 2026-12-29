namespace SimpleSSH.Core.Models;

/// <summary>
/// Application-wide user settings persisted as JSON.
/// </summary>
public class AppSettings
{
    public const int DefaultKeepAliveIntervalSeconds = 30;

    public string ThemeId { get; set; } = AppThemeCatalog.DefaultThemeId;

    public string ProfilesFilePath { get; set; } = string.Empty;

    public bool AutoStartPortForwardsOnConnect { get; set; } = true;

    public int DefaultTimeoutSeconds { get; set; } = 30;

    public int DefaultKeepAliveSeconds { get; set; } = DefaultKeepAliveIntervalSeconds;

    public int DefaultColumns { get; set; } = 120;

    public int DefaultRows { get; set; } = 40;

    public string LocalShellCommand { get; set; } = string.Empty;

    public string LocalShellArguments { get; set; } = string.Empty;

    public bool ProfileSyncEnabled { get; set; }

    public Guid? ProfileSyncHostProfileId { get; set; }

    public string ProfileSyncRemotePath { get; set; } = "simplessh-profiles.json";

    public bool ProfileSyncAutoOnStartup { get; set; }

    public string ProfileSyncLastHash { get; set; } = string.Empty;

    public bool MinimizeToTray { get; set; }

    public bool SegmentedSftpDownloadsEnabled { get; set; } = true;

    public int SegmentedSftpMinFileSizeMb { get; set; } = 10;

    public int SegmentedSftpSegmentCount { get; set; } = 5;

    public double? WindowWidth { get; set; }

    public double? WindowHeight { get; set; }

    public int? WindowX { get; set; }

    public int? WindowY { get; set; }

    public bool WindowIsMaximized { get; set; }

    public bool Osc52WriteEnabled { get; set; } = true;

    public bool Osc52ReadEnabled { get; set; }

    public bool DynamicTabTitlesEnabled { get; set; } = true;

    public bool SynchronizedOutputEnabled { get; set; } = true;

    public bool FocusReportingEnabled { get; set; } = true;

    public bool KittyKeyboardProtocolEnabled { get; set; } = true;

    public bool Osc8HyperlinksEnabled { get; set; } = true;

    public bool TerminalBellAndNotificationsEnabled { get; set; } = true;

    public bool ExplicitPtyUtf8Mode { get; set; } = true;

    public bool TcpKeepAliveEnabled { get; set; } = true;

    public bool ActiveConnectionProbeEnabled { get; set; } = true;

    public bool PreventSleepWhileConnected { get; set; }

    public Terminal.TerminalFeatureOptions ToTerminalFeatureOptions() => new(
        AllowOsc52Write: Osc52WriteEnabled,
        AllowOsc52Read: Osc52ReadEnabled,
        EnableDynamicTitle: DynamicTabTitlesEnabled,
        EnableSynchronizedOutput: SynchronizedOutputEnabled,
        EnableFocusReporting: FocusReportingEnabled,
        EnableKittyKeyboard: KittyKeyboardProtocolEnabled,
        EnableHyperlinks: Osc8HyperlinksEnabled,
        EnableBellAndNotifications: TerminalBellAndNotificationsEnabled);
}
