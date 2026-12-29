using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SimpleSSH.Core.Abstractions;
using SimpleSSH.Core.Models;
using SimpleSSH.Core.Security;
using SimpleSSH.Core.Services;

namespace SimpleSSH.Core.ViewModels;

/// <summary>
/// View-friendly swatch item representing a selectable color theme in Settings.
/// </summary>
public partial class ThemeSwatchItem : ObservableObject
{
    public ThemeSwatchItem(AppThemeDefinition theme, bool isSelected)
    {
        Theme = theme;
        IsSelected = isSelected;
    }

    public AppThemeDefinition Theme { get; }

    [ObservableProperty]
    public partial bool IsSelected { get; set; }
}

/// <summary>
/// ViewModel for application settings, appearance themes, encrypted profile storage configuration, and local terminal defaults.
/// </summary>
public partial class SettingsViewModel : ObservableObject
{
    private readonly AppSettingsService _appSettingsService;
    private readonly ProfileStorageService _profileStorageService;
    private readonly MainViewModel _mainViewModel;
    private readonly IFilePickerService _filePicker;
    private readonly IThemeService _themeService;

    public SettingsViewModel(
        AppSettingsService appSettingsService,
        ProfileStorageService profileStorageService,
        MainViewModel mainViewModel,
        IFilePickerService filePicker,
        IThemeService themeService)
    {
        _appSettingsService = appSettingsService;
        _profileStorageService = profileStorageService;
        _mainViewModel = mainViewModel;
        _filePicker = filePicker;
        _themeService = themeService;

        var activeTheme = AppThemeCatalog.Resolve(_appSettingsService.Current.ThemeId);
        foreach (var theme in _themeService.AvailableThemes)
        {
            ThemeOptions.Add(new ThemeSwatchItem(theme, theme.Id == activeTheme.Id));
        }
        SelectedTheme = activeTheme;

        ProfilesFilePath = string.Empty;
        DefaultProfilesFilePath = _appSettingsService.DefaultProfilesFilePath;
        DefaultLocalShellCommand = LocalShellDefaults.GetDefaultShellCommand();
        LocalShellCommand = DefaultLocalShellCommand;
        LocalShellArguments = string.Empty;
        ProfileSyncRemotePath = "simplessh-profiles.json";
        CopyExistingProfilesOnMove = true;
        StoragePassword = string.Empty;
        ConfirmStoragePassword = string.Empty;
        StatusMessage = string.Empty;
        ErrorMessage = string.Empty;
        EncryptionStatusText = "Plaintext JSON (no password set)";

        LoadFromCurrent();
    }

    public string DefaultProfilesFilePath { get; }

    public string DefaultLocalShellCommand { get; }

    public bool IsTraySupported =>
        OperatingSystem.IsWindows() ||
        OperatingSystem.IsMacOS() ||
        (OperatingSystem.IsLinux() && !OperatingSystem.IsAndroid());

    public ObservableCollection<SshConnectionProfile> AvailableSyncProfiles => _mainViewModel.SavedProfiles;

    public ObservableCollection<ThemeSwatchItem> ThemeOptions { get; } = [];

    [ObservableProperty]
    public partial AppThemeDefinition SelectedTheme { get; set; } = AppThemeCatalog.Default;

    [ObservableProperty]
    public partial string ProfilesFilePath { get; set; }

    [ObservableProperty]
    public partial bool CopyExistingProfilesOnMove { get; set; }

    [ObservableProperty]
    public partial string StoragePassword { get; set; }

    [ObservableProperty]
    public partial string ConfirmStoragePassword { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanRemoveEncryption))]
    [NotifyPropertyChangedFor(nameof(ShowEncryptionSyncRecommendation))]
    [NotifyPropertyChangedFor(nameof(ShowEncryptionSyncConfirmed))]
    public partial bool IsStorageEncrypted { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanRemoveEncryption))]
    public partial bool IsStorageLocked { get; set; }

    [ObservableProperty]
    public partial string EncryptionStatusText { get; set; }

    [ObservableProperty]
    public partial bool AutoStartPortForwardsOnConnect { get; set; }

    [ObservableProperty]
    public partial bool MinimizeToTray { get; set; }

    [ObservableProperty]
    public partial bool SegmentedSftpDownloadsEnabled { get; set; } = true;

    [ObservableProperty]
    public partial int SegmentedSftpMinFileSizeMb { get; set; } = 10;

    [ObservableProperty]
    public partial int SegmentedSftpSegmentCount { get; set; } = 5;

    [ObservableProperty]
    public partial bool Osc52WriteEnabled { get; set; } = true;

    [ObservableProperty]
    public partial bool Osc52ReadEnabled { get; set; }

    [ObservableProperty]
    public partial bool DynamicTabTitlesEnabled { get; set; } = true;

    [ObservableProperty]
    public partial bool SynchronizedOutputEnabled { get; set; } = true;

    [ObservableProperty]
    public partial bool FocusReportingEnabled { get; set; } = true;

    [ObservableProperty]
    public partial bool KittyKeyboardProtocolEnabled { get; set; } = true;

    [ObservableProperty]
    public partial bool Osc8HyperlinksEnabled { get; set; } = true;

    [ObservableProperty]
    public partial bool TerminalBellAndNotificationsEnabled { get; set; } = true;

    [ObservableProperty]
    public partial bool ExplicitPtyUtf8Mode { get; set; } = true;

    [ObservableProperty]
    public partial bool TcpKeepAliveEnabled { get; set; } = true;

    [ObservableProperty]
    public partial bool ActiveConnectionProbeEnabled { get; set; } = true;

    [ObservableProperty]
    public partial bool PreventSleepWhileConnected { get; set; }

    [ObservableProperty]
    public partial int DefaultTimeoutSeconds { get; set; }

    [ObservableProperty]
    public partial int DefaultKeepAliveSeconds { get; set; }

    [ObservableProperty]
    public partial int DefaultColumns { get; set; }

    [ObservableProperty]
    public partial int DefaultRows { get; set; }

    [ObservableProperty]
    public partial string LocalShellCommand { get; set; }

    [ObservableProperty]
    public partial string LocalShellArguments { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowEncryptionSyncRecommendation))]
    [NotifyPropertyChangedFor(nameof(ShowEncryptionSyncConfirmed))]
    [NotifyPropertyChangedFor(nameof(CanSyncProfilesNow))]
    public partial bool ProfileSyncEnabled { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSyncProfilesNow))]
    public partial SshConnectionProfile? SelectedSyncProfile { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSyncProfilesNow))]
    public partial string ProfileSyncRemotePath { get; set; }

    [ObservableProperty]
    public partial bool ProfileSyncAutoOnStartup { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSyncProfilesNow))]
    public partial bool IsSyncingProfiles { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasStatus))]
    public partial string StatusMessage { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError))]
    public partial string ErrorMessage { get; set; }

    public bool CanRemoveEncryption => IsStorageEncrypted && !IsStorageLocked;

    public bool ShowEncryptionSyncRecommendation => ProfileSyncEnabled && !IsStorageEncrypted;

    public bool ShowEncryptionSyncConfirmed => ProfileSyncEnabled && IsStorageEncrypted;

    public bool CanSyncProfilesNow =>
        ProfileSyncEnabled &&
        !IsSyncingProfiles &&
        SelectedSyncProfile is not null &&
        !string.IsNullOrWhiteSpace(ProfileSyncRemotePath);

    public bool HasStatus => !string.IsNullOrWhiteSpace(StatusMessage);

    public bool HasError => !string.IsNullOrWhiteSpace(ErrorMessage);

    public void LoadFromCurrent()
    {
        var current = _appSettingsService.Current;
        var resolvedTheme = AppThemeCatalog.Resolve(current.ThemeId);
        SelectedTheme = resolvedTheme;
        SyncThemeSelectionFlags(resolvedTheme.Id);
        ProfilesFilePath = current.ProfilesFilePath;
        AutoStartPortForwardsOnConnect = current.AutoStartPortForwardsOnConnect;
        MinimizeToTray = IsTraySupported && current.MinimizeToTray;
        SegmentedSftpDownloadsEnabled = current.SegmentedSftpDownloadsEnabled;
        SegmentedSftpMinFileSizeMb = current.SegmentedSftpMinFileSizeMb > 0 ? current.SegmentedSftpMinFileSizeMb : 10;
        SegmentedSftpSegmentCount = current.SegmentedSftpSegmentCount >= 2 ? current.SegmentedSftpSegmentCount : 5;
        Osc52WriteEnabled = current.Osc52WriteEnabled;
        Osc52ReadEnabled = current.Osc52ReadEnabled;
        DynamicTabTitlesEnabled = current.DynamicTabTitlesEnabled;
        SynchronizedOutputEnabled = current.SynchronizedOutputEnabled;
        FocusReportingEnabled = current.FocusReportingEnabled;
        KittyKeyboardProtocolEnabled = current.KittyKeyboardProtocolEnabled;
        Osc8HyperlinksEnabled = current.Osc8HyperlinksEnabled;
        TerminalBellAndNotificationsEnabled = current.TerminalBellAndNotificationsEnabled;
        ExplicitPtyUtf8Mode = current.ExplicitPtyUtf8Mode;
        TcpKeepAliveEnabled = current.TcpKeepAliveEnabled;
        ActiveConnectionProbeEnabled = current.ActiveConnectionProbeEnabled;
        PreventSleepWhileConnected = current.PreventSleepWhileConnected;
        DefaultTimeoutSeconds = current.DefaultTimeoutSeconds;
        DefaultKeepAliveSeconds = current.DefaultKeepAliveSeconds;
        DefaultColumns = current.DefaultColumns;
        DefaultRows = current.DefaultRows;
        LocalShellCommand = string.IsNullOrWhiteSpace(current.LocalShellCommand)
            ? DefaultLocalShellCommand
            : current.LocalShellCommand;
        LocalShellArguments = current.LocalShellArguments ?? string.Empty;
        ProfileSyncEnabled = current.ProfileSyncEnabled;
        ProfileSyncRemotePath = string.IsNullOrWhiteSpace(current.ProfileSyncRemotePath)
            ? "simplessh-profiles.json"
            : current.ProfileSyncRemotePath;
        ProfileSyncAutoOnStartup = current.ProfileSyncAutoOnStartup;
        SelectedSyncProfile = current.ProfileSyncHostProfileId is { } syncHostId
            ? AvailableSyncProfiles.FirstOrDefault(p => p.Id == syncHostId)
            : null;
        StoragePassword = string.Empty;
        ConfirmStoragePassword = string.Empty;
        StatusMessage = string.Empty;
        ErrorMessage = string.Empty;
        SyncStorageSecurityState();
    }

    public void SyncStorageSecurityState()
    {
        IsStorageEncrypted = _profileStorageService.IsFileEncrypted;
        IsStorageLocked = _profileStorageService.IsLocked;
        EncryptionStatusText = (IsStorageEncrypted, IsStorageLocked) switch
        {
            (true, true) => "Encrypted (AES-256-GCM / PBKDF2-SHA512) - Locked",
            (true, false) => "Encrypted (AES-256-GCM / PBKDF2-SHA512) - Unlocked",
            _ => "Unencrypted JSON (set a password below to encrypt)"
        };

        if (SelectedSyncProfile is null && _appSettingsService.Current.ProfileSyncHostProfileId is { } syncHostId)
        {
            SelectedSyncProfile = AvailableSyncProfiles.FirstOrDefault(p => p.Id == syncHostId);
        }
    }

    [RelayCommand]
    private async Task UnlockStorageAsync()
    {
        ErrorMessage = string.Empty;
        StatusMessage = string.Empty;
        await _mainViewModel.ReloadProfilesFromStorageAsync(allowInteractiveUnlock: true);
        SyncStorageSecurityState();
        StatusMessage = IsStorageLocked
            ? "Profile storage remained locked."
            : $"Unlocked {_mainViewModel.SavedProfiles.Count} profile(s) and {_mainViewModel.ManagedKeys.Count} key(s).";
    }

    [RelayCommand]
    private async Task RemoveEncryptionAsync()
    {
        ErrorMessage = string.Empty;
        StatusMessage = string.Empty;

        if (IsStorageLocked)
        {
            ErrorMessage = "Unlock the profile storage file first before removing encryption.";
            return;
        }

        _profileStorageService.SetSessionPassword(null);
        await _mainViewModel.SaveVaultAsync();
        StoragePassword = string.Empty;
        ConfirmStoragePassword = string.Empty;
        SyncStorageSecurityState();
        StatusMessage = "Encryption removed; profiles and keys are now saved as plaintext JSON.";
    }

    [RelayCommand]
    private async Task BrowseFolderAsync()
    {
        ErrorMessage = string.Empty;
        try
        {
            var folderPath = await _filePicker.PickFolderAsync("Select Folder for Profiles Storage");
            if (!string.IsNullOrWhiteSpace(folderPath))
            {
                ProfilesFilePath = Path.Combine(folderPath, "profiles.json");
                StatusMessage = $"Selected folder: {folderPath}";
            }
        }
        catch (Exception ex)
        {
            ErrorMessage = $"Unable to pick folder: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task PickExistingFileAsync()
    {
        ErrorMessage = string.Empty;
        try
        {
            var filters = new FilePickerFilter[]
            {
                new("JSON Files", ["*.json"]),
                new("All Files", ["*"])
            };
            var filePath = await _filePicker.PickFileAsync("Select Profiles JSON File", filters);
            if (!string.IsNullOrWhiteSpace(filePath))
            {
                ProfilesFilePath = filePath;
                StatusMessage = $"Selected file: {filePath}";
            }
        }
        catch (Exception ex)
        {
            ErrorMessage = $"Unable to pick file: {ex.Message}";
        }
    }

    [RelayCommand]
    private void ResetDefaultPath()
    {
        ProfilesFilePath = DefaultProfilesFilePath;
        ErrorMessage = string.Empty;
        StatusMessage = "Reset profiles path to default location.";
    }

    [RelayCommand]
    private async Task SaveSettingsAsync()
    {
        ErrorMessage = string.Empty;
        StatusMessage = string.Empty;

        var targetPath = string.IsNullOrWhiteSpace(ProfilesFilePath)
            ? DefaultProfilesFilePath
            : ProfilesFilePath.Trim();

        if (!string.IsNullOrEmpty(StoragePassword) || !string.IsNullOrEmpty(ConfirmStoragePassword))
        {
            if (_profileStorageService.IsLocked)
            {
                ErrorMessage = "Unlock the existing encrypted profile file before changing its encryption password.";
                return;
            }

            if (StoragePassword != ConfirmStoragePassword)
            {
                ErrorMessage = "Storage password and confirmation password do not match.";
                return;
            }

            _profileStorageService.SetSessionPassword(StoragePassword);
        }

        try
        {
            var previousPath = _appSettingsService.Current.ProfilesFilePath;
            var pathChanged = !previousPath.Equals(targetPath, StringComparison.OrdinalIgnoreCase);

            if (pathChanged && CopyExistingProfilesOnMove && !_profileStorageService.IsLocked)
            {
                await _profileStorageService.MoveStorageFileAsync(targetPath, _mainViewModel.SavedProfiles, _mainViewModel.ManagedKeys);
            }
            else if (!string.IsNullOrEmpty(StoragePassword))
            {
                await _mainViewModel.SaveVaultAsync();
            }

            var previousSettings = _appSettingsService.Current;
            var previousKeepAlive = previousSettings.DefaultKeepAliveSeconds;
            var remotePath = string.IsNullOrWhiteSpace(ProfileSyncRemotePath)
                ? "simplessh-profiles.json"
                : ProfileSyncRemotePath.Trim();
            var syncTargetUnchanged = previousSettings.ProfileSyncHostProfileId == SelectedSyncProfile?.Id &&
                                      string.Equals(previousSettings.ProfileSyncRemotePath, remotePath, StringComparison.Ordinal);

            var updated = new AppSettings
            {
                ThemeId = SelectedTheme.Id,
                ProfilesFilePath = targetPath,
                AutoStartPortForwardsOnConnect = AutoStartPortForwardsOnConnect,
                DefaultTimeoutSeconds = Math.Clamp(DefaultTimeoutSeconds, 1, 600),
                DefaultKeepAliveSeconds = Math.Clamp(DefaultKeepAliveSeconds, 0, 3600),
                DefaultColumns = Math.Clamp(DefaultColumns, 20, 500),
                DefaultRows = Math.Clamp(DefaultRows, 5, 200),
                LocalShellCommand = string.IsNullOrWhiteSpace(LocalShellCommand)
                    ? DefaultLocalShellCommand
                    : LocalShellCommand.Trim(),
                LocalShellArguments = LocalShellArguments?.Trim() ?? string.Empty,
                ProfileSyncEnabled = ProfileSyncEnabled,
                ProfileSyncHostProfileId = SelectedSyncProfile?.Id,
                ProfileSyncRemotePath = remotePath,
                ProfileSyncAutoOnStartup = ProfileSyncAutoOnStartup,
                ProfileSyncLastHash = syncTargetUnchanged ? previousSettings.ProfileSyncLastHash : string.Empty,
                MinimizeToTray = IsTraySupported && MinimizeToTray,
                SegmentedSftpDownloadsEnabled = SegmentedSftpDownloadsEnabled,
                SegmentedSftpMinFileSizeMb = Math.Clamp(SegmentedSftpMinFileSizeMb, 1, 102400),
                SegmentedSftpSegmentCount = Math.Clamp(SegmentedSftpSegmentCount, 2, 16),
                Osc52WriteEnabled = Osc52WriteEnabled,
                Osc52ReadEnabled = Osc52ReadEnabled,
                DynamicTabTitlesEnabled = DynamicTabTitlesEnabled,
                SynchronizedOutputEnabled = SynchronizedOutputEnabled,
                FocusReportingEnabled = FocusReportingEnabled,
                KittyKeyboardProtocolEnabled = KittyKeyboardProtocolEnabled,
                Osc8HyperlinksEnabled = Osc8HyperlinksEnabled,
                TerminalBellAndNotificationsEnabled = TerminalBellAndNotificationsEnabled,
                ExplicitPtyUtf8Mode = ExplicitPtyUtf8Mode,
                TcpKeepAliveEnabled = TcpKeepAliveEnabled,
                ActiveConnectionProbeEnabled = ActiveConnectionProbeEnabled,
                PreventSleepWhileConnected = PreventSleepWhileConnected,
                WindowWidth = previousSettings.WindowWidth,
                WindowHeight = previousSettings.WindowHeight,
                WindowX = previousSettings.WindowX,
                WindowY = previousSettings.WindowY,
                WindowIsMaximized = previousSettings.WindowIsMaximized
            };

            await _appSettingsService.SaveAsync(updated);
            await _mainViewModel.ReloadProfilesFromStorageAsync(allowInteractiveUnlock: true);
            await _mainViewModel.ApplyKeepAliveDefaultChangeAsync(previousKeepAlive, updated.DefaultKeepAliveSeconds);
            _mainViewModel.NotifySettingsChanged();

            DefaultKeepAliveSeconds = updated.DefaultKeepAliveSeconds;
            SegmentedSftpDownloadsEnabled = updated.SegmentedSftpDownloadsEnabled;
            SegmentedSftpMinFileSizeMb = updated.SegmentedSftpMinFileSizeMb;
            SegmentedSftpSegmentCount = updated.SegmentedSftpSegmentCount;
            MinimizeToTray = updated.MinimizeToTray;

            ProfilesFilePath = updated.ProfilesFilePath;
            LocalShellCommand = updated.LocalShellCommand;
            LocalShellArguments = updated.LocalShellArguments;
            ProfileSyncRemotePath = updated.ProfileSyncRemotePath;
            SelectedSyncProfile = updated.ProfileSyncHostProfileId is { } hostId
                ? AvailableSyncProfiles.FirstOrDefault(p => p.Id == hostId)
                : null;
            StoragePassword = string.Empty;
            ConfirmStoragePassword = string.Empty;
            SyncStorageSecurityState();
            StatusMessage = $"Settings saved. Profiles path: {updated.ProfilesFilePath}";
        }
        catch (Exception ex)
        {
            ErrorMessage = $"Failed to save settings: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task ReloadProfilesNowAsync()
    {
        ErrorMessage = string.Empty;
        try
        {
            await _mainViewModel.ReloadProfilesFromStorageAsync(allowInteractiveUnlock: true);
            SyncStorageSecurityState();
            StatusMessage = $"Reloaded {_mainViewModel.SavedProfiles.Count} profile(s) from {_profileStorageService.CurrentStoragePath}";
        }
        catch (Exception ex)
        {
            ErrorMessage = $"Failed to reload profiles: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task BrowseLocalShellAsync()
    {
        ErrorMessage = string.Empty;
        try
        {
            var filters = OperatingSystem.IsWindows()
                ? new FilePickerFilter[]
                {
                    new("Executables (*.exe;*.cmd;*.bat)", ["*.exe", "*.cmd", "*.bat"]),
                    new("All Files", ["*"])
                }
                : new FilePickerFilter[]
                {
                    new("All Files", ["*"])
                };

            var filePath = await _filePicker.PickFileAsync("Select Local Shell Executable", filters);
            if (!string.IsNullOrWhiteSpace(filePath))
            {
                LocalShellCommand = filePath;
                StatusMessage = $"Selected local shell: {filePath}";
            }
        }
        catch (Exception ex)
        {
            ErrorMessage = $"Unable to pick shell executable: {ex.Message}";
        }
    }

    [RelayCommand]
    private void ResetDefaultLocalShell()
    {
        LocalShellCommand = DefaultLocalShellCommand;
        LocalShellArguments = string.Empty;
        ErrorMessage = string.Empty;
        StatusMessage = $"Reset local shell to OS default ({DefaultLocalShellCommand}).";
    }

    [RelayCommand]
    private async Task SyncProfilesNowAsync()
    {
        if (IsSyncingProfiles)
        {
            return;
        }

        ErrorMessage = string.Empty;
        StatusMessage = string.Empty;

        if (!ProfileSyncEnabled)
        {
            ErrorMessage = "Enable 'Sync Profiles via SFTP' first.";
            return;
        }

        if (SelectedSyncProfile is null)
        {
            ErrorMessage = "Select a configured SSH host to sync with.";
            return;
        }

        if (string.IsNullOrWhiteSpace(ProfileSyncRemotePath))
        {
            ErrorMessage = "Enter a remote file name/path for profile sync.";
            return;
        }

        IsSyncingProfiles = true;
        try
        {
            var current = _appSettingsService.Current;
            var remotePath = ProfileSyncRemotePath.Trim();
            var syncTargetChanged = current.ProfileSyncHostProfileId != SelectedSyncProfile.Id ||
                                    !string.Equals(current.ProfileSyncRemotePath, remotePath, StringComparison.Ordinal);

            current.ProfileSyncEnabled = ProfileSyncEnabled;
            current.ProfileSyncHostProfileId = SelectedSyncProfile.Id;
            current.ProfileSyncRemotePath = remotePath;
            current.ProfileSyncAutoOnStartup = ProfileSyncAutoOnStartup;
            if (syncTargetChanged)
            {
                current.ProfileSyncLastHash = string.Empty;
            }
            await _appSettingsService.SaveAsync(current);

            var syncHostSnapshot = SelectedSyncProfile.Clone();
            var result = await _mainViewModel.SyncProfilesAsync(syncHostSnapshot, remotePath);

            SyncStorageSecurityState();
            SelectedSyncProfile = AvailableSyncProfiles.FirstOrDefault(p => p.Id == syncHostSnapshot.Id)
                ?? AvailableSyncProfiles.FirstOrDefault(p =>
                    p.Host.Equals(syncHostSnapshot.Host, StringComparison.OrdinalIgnoreCase) &&
                    p.Port == syncHostSnapshot.Port &&
                    p.Username.Equals(syncHostSnapshot.Username, StringComparison.OrdinalIgnoreCase));

            if (result.Success)
            {
                StatusMessage = result.Message;
            }
            else
            {
                ErrorMessage = result.Message;
            }
        }
        catch (Exception ex)
        {
            ErrorMessage = $"Profile sync failed: {ex.Message}";
        }
        finally
        {
            IsSyncingProfiles = false;
        }
    }

    private void SyncThemeSelectionFlags(string activeThemeId)
    {
        foreach (var item in ThemeOptions)
        {
            item.IsSelected = item.Theme.Id.Equals(activeThemeId, StringComparison.OrdinalIgnoreCase);
        }
    }

    [RelayCommand]
    private async Task SelectThemeAsync(ThemeSwatchItem? item)
    {
        if (item is null)
        {
            return;
        }

        var theme = item.Theme;
        SelectedTheme = theme;
        SyncThemeSelectionFlags(theme.Id);
        _themeService.ApplyTheme(theme.Id);

        var current = _appSettingsService.Current;
        current.ThemeId = theme.Id;
        await _appSettingsService.SaveAsync(current);
        StatusMessage = $"Theme changed to '{theme.Name}'.";
    }

    [RelayCommand]
    private void GoBack()
    {
        _mainViewModel.GoBack();
    }
}
