using System.Collections.ObjectModel;
using System.Text;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SimpleSSH.Core.Abstractions;
using SimpleSSH.Core.Models;
using SimpleSSH.Core.Serialization;
using SimpleSSH.Core.Services;

namespace SimpleSSH.Core.ViewModels;

/// <summary>
/// Coordinates SSH tabs, SFTP tabs, saved profiles, managed keys, port forwards, navigation, and window title status.
/// </summary>
public partial class MainViewModel : ObservableObject, INavigationService, IDisposable
{
    private readonly ProfileStorageService _profileStorageService;
    private readonly AppSettingsService _appSettingsService;
    private readonly SshConnectionManager _connectionManager;
    private readonly ProfileSyncService _profileSyncService;
    private readonly IUiDispatcher _uiDispatcher;
    private readonly IConfirmationPrompter _confirmationPrompter;
    private readonly IFilePickerService _filePickerService;
    private readonly IInteractiveAuthPrompter _authPrompter;
    private readonly IConnectionExportPrompter _connectionExportPrompter;
    private readonly IClipboardService? _clipboardService;
    private readonly Stack<AppRoute> _navigationHistory = new();
    private bool _startupTasksTriggered;
    private bool _initialized;
    private bool _disposed;

    public MainViewModel(
        ProfileStorageService profileStorageService,
        AppSettingsService appSettingsService,
        SshConnectionManager connectionManager,
        ProfileSyncService profileSyncService,
        IUiDispatcher uiDispatcher,
        IConfirmationPrompter confirmationPrompter,
        IFilePickerService filePickerService,
        IInteractiveAuthPrompter authPrompter,
        IConnectionExportPrompter connectionExportPrompter,
        IClipboardService? clipboardService = null)
    {
        _profileStorageService = profileStorageService;
        _appSettingsService = appSettingsService;
        _connectionManager = connectionManager;
        _profileSyncService = profileSyncService;
        _uiDispatcher = uiDispatcher;
        _confirmationPrompter = confirmationPrompter;
        _filePickerService = filePickerService;
        _authPrompter = authPrompter;
        _connectionExportPrompter = connectionExportPrompter;
        _clipboardService = clipboardService;

        _connectionManager.SetManagedKeyResolver(id => ManagedKeys.FirstOrDefault(k => k.Id == id));
        _connectionManager.SetProfileResolver(id => SavedProfiles.FirstOrDefault(p => p.Id == id));
        _connectionManager.SetPreventSleepEnabled(_appSettingsService.Current.PreventSleepWhileConnected);
        _connectionManager.PoolStateChanged += OnPoolStateChanged;
        _connectionManager.HostKeyFingerprintDiscovered += OnHostKeyFingerprintDiscovered;

        ProfileStatusMessage = string.Empty;
        WindowTitle = "SimpleSSH - 0 terminal connections - 0 port forwards";
        CurrentRoute = AppRoute.Main;

        var initialTab = CreateTrackedTab();
        Tabs.Add(initialTab);
        SelectedTab = initialTab;
    }

    public ObservableCollection<SshTabViewModel> Tabs { get; } = [];

    public ObservableCollection<SshConnectionProfile> SavedProfiles { get; } = [];

    public ObservableCollection<SshConnectionProfile> FilteredSavedProfiles { get; } = [];

    public ObservableCollection<ManagedSshKey> ManagedKeys { get; } = [];

    public ObservableCollection<SshPortForwardRule> AllPortForwards { get; } = [];

    public int ActiveServerConnectionCount => _connectionManager.ActiveServerConnectionCount;

    public EditProfileViewModel EditProfile { get; private set; } = null!;

    public SettingsViewModel Settings { get; private set; } = null!;

    public PortForwardsViewModel PortForwards { get; private set; } = null!;

    public KeyManagerViewModel KeyManager { get; private set; } = null!;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowProfileSearchBox))]
    [NotifyPropertyChangedFor(nameof(HasProfileSearchQuery))]
    [NotifyPropertyChangedFor(nameof(HasNoMatchingProfiles))]
    public partial string ProfileSearchQuery { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowProfileSearchBox))]
    public partial bool IsProfileListScrollable { get; set; }

    public bool ShowProfileSearchBox => IsProfileListScrollable || !string.IsNullOrWhiteSpace(ProfileSearchQuery);

    public bool HasProfileSearchQuery => !string.IsNullOrWhiteSpace(ProfileSearchQuery);

    public bool HasNoMatchingProfiles => SavedProfiles.Count > 0 && FilteredSavedProfiles.Count == 0;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowWorkbenchNavSidebar))]
    public partial SshTabViewModel? SelectedTab { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasProfileStatusMessage))]
    public partial string ProfileStatusMessage { get; set; }

    [ObservableProperty]
    public partial string WindowTitle { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasActivePortForwards))]
    public partial int ActivePortForwardCount { get; set; }

    public bool HasActivePortForwards => ActivePortForwardCount > 0;

    [ObservableProperty]
    public partial bool IsSessionSidebarExpanded { get; set; } = true;

    [ObservableProperty]
    public partial bool IsSftpSidebarExpanded { get; set; }

    [ObservableProperty]
    public partial bool IsNavSidebarOpen { get; set; } = true;

    [ObservableProperty]
    public partial bool IsStorageLocked { get; set; }

    [ObservableProperty]
    public partial bool IsStorageEncrypted { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsMainRoute))]
    [NotifyPropertyChangedFor(nameof(IsEditProfileOpen))]
    [NotifyPropertyChangedFor(nameof(IsSettingsOpen))]
    [NotifyPropertyChangedFor(nameof(IsPortForwardsOpen))]
    [NotifyPropertyChangedFor(nameof(IsKeyManagerOpen))]
    [NotifyPropertyChangedFor(nameof(ShowWorkbenchNavSidebar))]
    public partial AppRoute CurrentRoute { get; set; }

    public bool HasProfileStatusMessage => !string.IsNullOrWhiteSpace(ProfileStatusMessage);

    public bool IsMainRoute => CurrentRoute == AppRoute.Main;

    public bool IsEditProfileOpen => CurrentRoute == AppRoute.EditProfile;

    public bool IsSettingsOpen => CurrentRoute == AppRoute.Settings;

    public bool IsPortForwardsOpen => CurrentRoute == AppRoute.PortForwards;

    public bool IsKeyManagerOpen => CurrentRoute == AppRoute.KeyManager;

    public bool ShowWorkbenchNavSidebar => !IsMainRoute || (SelectedTab?.IsConnectionFormVisible ?? true);

    public string LocalShellSummary =>
        LocalShellDefaults.GetShellDisplayName(_appSettingsService.Current.LocalShellCommand);

    public string LocalShellCommandDisplay
    {
        get
        {
            var cmd = string.IsNullOrWhiteSpace(_appSettingsService.Current.LocalShellCommand)
                ? LocalShellDefaults.GetDefaultShellCommand()
                : _appSettingsService.Current.LocalShellCommand.Trim();
            return Path.GetFileName(cmd);
        }
    }

    public event EventHandler? SettingsChanged;

    /// <summary>
    /// Raised when a navigation or sidebar launch action expects the active tab and its workspace to receive focus.
    /// </summary>
    public event EventHandler? ActiveTabFocusRequested;

    private void RequestActiveTabFocus() => ActiveTabFocusRequested?.Invoke(this, EventArgs.Empty);

    public void NotifySettingsChanged()
    {
        var currentSettings = _appSettingsService.Current;
        _connectionManager.SetPreventSleepEnabled(currentSettings.PreventSleepWhileConnected);
        foreach (var tab in Tabs)
        {
            tab.ApplyGlobalTerminalOptions(currentSettings);
        }

        OnPropertyChanged(nameof(LocalShellSummary));
        OnPropertyChanged(nameof(LocalShellCommandDisplay));
        SettingsChanged?.Invoke(this, EventArgs.Empty);
    }

    public void AttachChildViewModels(
        EditProfileViewModel editProfile,
        SettingsViewModel settings,
        PortForwardsViewModel portForwards,
        KeyManagerViewModel keyManager)
    {
        EditProfile = editProfile;
        Settings = settings;
        PortForwards = portForwards;
        KeyManager = keyManager;
    }

    public async Task InitializeAsync()
    {
        if (_initialized)
        {
            return;
        }

        _initialized = true;
        await ReloadProfilesFromStorageAsync(allowInteractiveUnlock: true);
        _connectionManager.SetPreventSleepEnabled(_appSettingsService.Current.PreventSleepWhileConnected);
    }

    public void NavigateToMain()
    {
        _navigationHistory.Clear();
        CurrentRoute = AppRoute.Main;
    }

    public void NavigateToEditProfile(SshConnectionProfile? profile = null)
    {
        if (profile is null)
        {
            EditProfile.LoadNewProfile(_appSettingsService.Current);
        }
        else
        {
            EditProfile.LoadProfile(profile);
        }

        PushAndSetRoute(AppRoute.EditProfile);
    }

    public void NavigateToSettings()
    {
        Settings.LoadFromCurrent();
        PushAndSetRoute(AppRoute.Settings);
    }

    public void NavigateToPortForwards(SshConnectionProfile? preferredProfile = null)
    {
        PortForwards.Refresh(preferredProfile);
        PushAndSetRoute(AppRoute.PortForwards);
    }

    public void NavigateToKeyManager()
    {
        KeyManager.Refresh();
        PushAndSetRoute(AppRoute.KeyManager);
    }

    public bool GoBack()
    {
        if (CurrentRoute == AppRoute.Main)
        {
            if (SelectedTab is { IsPortForwardsTab: true } or { IsEditProfileTab: true })
            {
                CloseTab(SelectedTab);
                return true;
            }

            return false;
        }

        CurrentRoute = _navigationHistory.Count > 0
            ? _navigationHistory.Pop()
            : AppRoute.Main;
        return true;
    }

    private void PushAndSetRoute(AppRoute route)
    {
        if (CurrentRoute != route)
        {
            _navigationHistory.Push(CurrentRoute);
            CurrentRoute = route;
        }
    }

    partial void OnSelectedTabChanged(SshTabViewModel? oldValue, SshTabViewModel? newValue)
    {
        if (oldValue is not null)
        {
            oldValue.PropertyChanged -= OnSelectedTabInnerPropertyChanged;
        }

        foreach (var tab in Tabs)
        {
            tab.IsSelected = ReferenceEquals(tab, newValue);
        }

        if (newValue is not null)
        {
            newValue.PropertyChanged += OnSelectedTabInnerPropertyChanged;
        }

        UpdateWorkbenchProfileSelection(newValue?.SourceProfileId);
        OnPropertyChanged(nameof(ShowWorkbenchNavSidebar));
    }

    private void OnSelectedTabInnerPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(SshTabViewModel.ShowTerminalView)
            or nameof(SshTabViewModel.IsConnectionFormVisible)
            or nameof(SshTabViewModel.IsTerminalViewVisible)
            or nameof(SshTabViewModel.IsSftpViewVisible)
            or nameof(SshTabViewModel.IsPortForwardsViewVisible)
            or nameof(SshTabViewModel.IsEditProfileViewVisible))
        {
            OnPropertyChanged(nameof(ShowWorkbenchNavSidebar));
        }
        else if (e.PropertyName == nameof(SshTabViewModel.SourceProfileId) && sender is SshTabViewModel tab)
        {
            UpdateWorkbenchProfileSelection(tab.SourceProfileId);
        }
    }

    partial void OnProfileSearchQueryChanged(string value)
    {
        RebuildFilteredProfiles();
    }

    [RelayCommand]
    private void ClearProfileSearch()
    {
        ProfileSearchQuery = string.Empty;
    }

    private void SortSavedProfilesByRecency()
    {
        var sorted = SavedProfiles
            .OrderByDescending(p => p.LastConnected ?? DateTimeOffset.MinValue)
            .ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(p => p.DisplayEndpoint, StringComparer.OrdinalIgnoreCase)
            .ToList();

        // Skip clearing and re-populating ObservableCollection when the order has not changed
        // so sidebar containers are not torn down unnecessarily.
        var unchanged = sorted.Count == SavedProfiles.Count;
        if (unchanged)
        {
            for (var i = 0; i < sorted.Count; i++)
            {
                if (!ReferenceEquals(sorted[i], SavedProfiles[i]))
                {
                    unchanged = false;
                    break;
                }
            }
        }

        if (!unchanged)
        {
            SavedProfiles.Clear();
            foreach (var profile in sorted)
            {
                SavedProfiles.Add(profile);
            }
        }

        RebuildFilteredProfiles();
    }

    private void RebuildFilteredProfiles()
    {
        var query = ProfileSearchQuery?.Trim() ?? string.Empty;
        FilteredSavedProfiles.Clear();

        foreach (var profile in SavedProfiles)
        {
            if (string.IsNullOrEmpty(query) ||
                profile.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                profile.DisplayEndpoint.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                profile.Host.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                profile.Username.Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                FilteredSavedProfiles.Add(profile);
            }
        }

        OnPropertyChanged(nameof(HasNoMatchingProfiles));
    }

    private void UpdateWorkbenchProfileSelection(Guid? selectedProfileId)
    {
        foreach (var profile in SavedProfiles)
        {
            profile.IsSelectedInWorkbench = selectedProfileId is not null && profile.Id == selectedProfileId.Value;
        }
    }

    public void UpdateWindowTitle()
    {
        void Apply()
        {
            var numConnected = 0;
            foreach (var tab in Tabs)
            {
                if (tab.IsConnected && !tab.IsSftpTab && !tab.IsLocalShellTab && !tab.IsPortForwardsTab && !tab.IsEditProfileTab)
                {
                    numConnected++;
                }
            }

            var numPortForwards = 0;
            foreach (var pf in AllPortForwards)
            {
                if (pf.IsActive)
                {
                    numPortForwards++;
                }
            }

            ActivePortForwardCount = numPortForwards;
            WindowTitle = $"SimpleSSH - {numConnected} terminal connections - {numPortForwards} port forwards";
        }

        if (_uiDispatcher.CheckAccess())
        {
            Apply();
        }
        else
        {
            _uiDispatcher.Post(Apply);
        }
    }

    [RelayCommand]
    private void ToggleSessionSidebar()
    {
        IsSessionSidebarExpanded = !IsSessionSidebarExpanded;
    }

    [RelayCommand]
    private void ToggleSftpSidebar()
    {
        IsSftpSidebarExpanded = !IsSftpSidebarExpanded;
    }

    [RelayCommand]
    private void NavigateToConnections()
    {
        NavigateToMain();
        if (SelectedTab is null || !SelectedTab.IsConnectionFormVisible)
        {
            var launcherTab = Tabs.FirstOrDefault(t => t.IsConnectionFormVisible);
            if (launcherTab is not null)
            {
                SelectedTab = launcherTab;
            }
            else
            {
                NewTab();
                return;
            }
        }

        RequestActiveTabFocus();
    }

    [RelayCommand]
    private void OpenActiveProfileEdit()
    {
        if (SelectedTab?.SourceProfileId is { } profileId)
        {
            var profile = SavedProfiles.FirstOrDefault(p => p.Id == profileId);
            if (profile is not null)
            {
                NavigateToEditProfile(profile);
            }
        }
    }

    [RelayCommand]
    private async Task UnlockStorageAsync()
    {
        await ReloadProfilesFromStorageAsync(allowInteractiveUnlock: true);
    }

    [RelayCommand]
    private void NewTab()
    {
        NavigateToMain();
        var tab = CreateTrackedTab();
        Tabs.Add(tab);
        SelectedTab = tab;
        UpdateWindowTitle();
        RequestActiveTabFocus();
    }

    [RelayCommand]
    private void SelectTab(SshTabViewModel? tab)
    {
        if (tab is not null && Tabs.Contains(tab))
        {
            SelectedTab = tab;
            RequestActiveTabFocus();
        }
    }

    /// <summary>
    /// Reorders a workspace tab in <see cref="Tabs"/> during drag-and-drop while keeping selection intact.
    /// </summary>
    public void MoveTab(int oldIndex, int newIndex)
    {
        if (oldIndex < 0 || oldIndex >= Tabs.Count ||
            newIndex < 0 || newIndex >= Tabs.Count ||
            oldIndex == newIndex)
        {
            return;
        }

        Tabs.Move(oldIndex, newIndex);
    }

    [RelayCommand]
    private void CloseTab(SshTabViewModel? tab)
    {
        if (tab is null)
        {
            return;
        }

        var index = Tabs.IndexOf(tab);
        if (index < 0)
        {
            return;
        }

        var wasSelected = ReferenceEquals(SelectedTab, tab);
        Tabs.RemoveAt(index);
        tab.ConnectionStateChanged -= OnTabConnectionStateChanged;
        tab.Dispose();

        if (Tabs.Count == 0)
        {
            var freshTab = CreateTrackedTab();
            Tabs.Add(freshTab);
            SelectedTab = freshTab;
        }
        else if (wasSelected)
        {
            var nextIndex = Math.Clamp(index, 0, Tabs.Count - 1);
            SelectedTab = Tabs[nextIndex];
        }

        SyncPortForwardConnectionStates();
        UpdateWindowTitle();
    }

    [RelayCommand]
    private async Task DuplicateTabAsync()
    {
        var sourceTab = SelectedTab;
        var shouldAutoConnect = sourceTab is { IsConnected: true };

        SshTabViewModel copy;
        if (sourceTab is { IsLocalShellTab: true })
        {
            copy = SshTabViewModel.CreateLocalShellTab(
                _connectionManager,
                _uiDispatcher,
                ManagedKeys,
                _appSettingsService.Current,
                _clipboardService);
        }
        else if (sourceTab is { IsPortForwardsTab: true } or { IsEditProfileTab: true })
        {
            shouldAutoConnect = false;
            copy = CreateTrackedTab();
        }
        else if (sourceTab is { IsSftpTab: false })
        {
            copy = sourceTab.CloneConfiguration();
        }
        else if (sourceTab is { IsSftpTab: true })
        {
            copy = CreateTrackedTab();
            copy.ApplyProfile(sourceTab.ToProfile());
        }
        else
        {
            copy = CreateTrackedTab();
        }

        NavigateToMain();

        if (!Tabs.Contains(copy))
        {
            copy.ConnectionStateChanged += OnTabConnectionStateChanged;
            Tabs.Add(copy);
        }

        SelectedTab = copy;
        UpdateWindowTitle();
        RequestActiveTabFocus();

        if (shouldAutoConnect)
        {
            await copy.ConnectCommand.ExecuteAsync(null);
        }
    }

    [RelayCommand]
    private async Task OpenLocalTerminalAsync()
    {
        var localTab = SshTabViewModel.CreateLocalShellTab(
            _connectionManager,
            _uiDispatcher,
            ManagedKeys,
            _appSettingsService.Current,
            _clipboardService);

        NavigateToMain();
        localTab.ConnectionStateChanged += OnTabConnectionStateChanged;
        Tabs.Add(localTab);
        SelectedTab = localTab;
        UpdateWindowTitle();
        RequestActiveTabFocus();

        await localTab.ConnectCommand.ExecuteAsync(null);
    }

    [RelayCommand]
    private async Task OpenSftpForActiveTabAsync()
    {
        if (SelectedTab is not { IsConnected: true, IsSftpTab: false, IsPortForwardsTab: false } activeTab)
        {
            return;
        }

        var profile = activeTab.ToProfile();
        var sftpTab = SshTabViewModel.CreateSftpTab(
            _connectionManager,
            _uiDispatcher,
            _confirmationPrompter,
            ManagedKeys,
            profile,
            activeTab.Title,
            activeTab.CachedSessionPassword,
            tab => CloseTab(tab),
            () => _appSettingsService.Current,
            _authPrompter);

        NavigateToMain();
        sftpTab.ConnectionStateChanged += OnTabConnectionStateChanged;
        Tabs.Add(sftpTab);
        SelectedTab = sftpTab;
        UpdateWindowTitle();
        RequestActiveTabFocus();

        if (sftpTab.SftpSession is not null)
        {
            await sftpTab.SftpSession.ConnectAsync();
        }
    }

    [RelayCommand]
    private void OpenProfileInActiveTab(SshConnectionProfile? profile)
    {
        if (profile is null)
        {
            return;
        }

        NavigateToMain();
        var targetTab = PrepareTabForProfile(profile);
        targetTab.ShowTerminalView = false;
        UpdateWorkbenchProfileSelection(profile.Id);
        RequestActiveTabFocus();
    }

    [RelayCommand]
    private async Task ConnectProfileAsync(SshConnectionProfile? profile)
    {
        if (profile is null)
        {
            return;
        }

        NavigateToMain();
        var targetTab = PrepareTabForProfile(profile);
        UpdateWorkbenchProfileSelection(profile.Id);
        RequestActiveTabFocus();
        await targetTab.ConnectCommand.ExecuteAsync(null);
    }

    [RelayCommand]
    private void CreateNewProfile()
    {
        NavigateToEditProfile(null);
    }

    [RelayCommand]
    private async Task ImportConnectionProfileAsync()
    {
        if (IsStorageLocked)
        {
            if (SelectedTab is not null)
            {
                SelectedTab.ErrorMessage = "Unlock encrypted profile storage in Settings before importing connections.";
            }
            ProfileStatusMessage = "Unlock encrypted profile storage before importing.";
            return;
        }

        try
        {
            var filters = new FilePickerFilter[]
            {
                new("JSON Files", ["*.json"]),
                new("All Files", ["*"])
            };
            var picked = await _filePickerService.PickAndReadFileAsync("Import SSH Connection", filters);
            if (picked is null)
            {
                return;
            }

            var json = Encoding.UTF8.GetString(picked.Value.Content);
            ConnectionExportDocument? doc = null;
            SshConnectionProfile? importedProfile = null;
            ManagedSshKey? includedKey = null;

            try
            {
                doc = JsonSerializer.Deserialize(json, SimpleSshJsonContext.Default.ConnectionExportDocument);
            }
            catch
            {
                doc = null;
            }

            if (doc is not null && !string.IsNullOrWhiteSpace(doc.Profile?.Host))
            {
                importedProfile = doc.Profile.Clone();
                includedKey = doc.IncludedSshKey;
            }
            else
            {
                try
                {
                    var bare = JsonSerializer.Deserialize(json, SimpleSshJsonContext.Default.SshConnectionProfile);
                    if (bare is not null && !string.IsNullOrWhiteSpace(bare.Host))
                    {
                        importedProfile = bare.Clone();
                    }
                }
                catch
                {
                    importedProfile = null;
                }
            }

            if (importedProfile is null)
            {
                if (SelectedTab is not null)
                {
                    SelectedTab.ErrorMessage = "The selected file does not contain a valid SimpleSSH connection export.";
                }
                return;
            }

            var importedKeyAdded = false;
            if (includedKey is not null && !string.IsNullOrWhiteSpace(includedKey.PrivateKeyPem))
            {
                var existingKey = ManagedKeys.FirstOrDefault(k =>
                    (includedKey.Id != Guid.Empty && k.Id == includedKey.Id) ||
                    (!string.IsNullOrWhiteSpace(includedKey.Fingerprint) &&
                     string.Equals(k.Fingerprint, includedKey.Fingerprint, StringComparison.Ordinal) &&
                     string.Equals(k.PrivateKeyPem.Trim(), includedKey.PrivateKeyPem.Trim(), StringComparison.Ordinal)));

                if (existingKey is not null)
                {
                    importedProfile.PrivateKeyId = existingKey.Id;
                }
                else
                {
                    var keyCopy = new ManagedSshKey
                    {
                        Id = includedKey.Id != Guid.Empty && ManagedKeys.All(k => k.Id != includedKey.Id)
                            ? includedKey.Id
                            : Guid.NewGuid(),
                        Name = string.IsNullOrWhiteSpace(includedKey.Name)
                            ? $"{importedProfile.Host} Key"
                            : includedKey.Name.Trim(),
                        Algorithm = includedKey.Algorithm,
                        KeyBits = includedKey.KeyBits,
                        Fingerprint = includedKey.Fingerprint,
                        PublicKeyOpenSsh = includedKey.PublicKeyOpenSsh,
                        PrivateKeyPem = includedKey.PrivateKeyPem,
                        CreatedAt = includedKey.CreatedAt == default ? DateTimeOffset.UtcNow : includedKey.CreatedAt
                    };
                    ManagedKeys.Insert(0, keyCopy);
                    importedProfile.PrivateKeyId = keyCopy.Id;
                    importedKeyAdded = true;
                }
            }
            else if (importedProfile.PrivateKeyId is { } pid && ManagedKeys.All(k => k.Id != pid))
            {
                importedProfile.PrivateKeyId = null;
            }

            if (importedProfile.Id == Guid.Empty)
            {
                importedProfile.Id = Guid.NewGuid();
            }

            importedProfile.PrivateKeyPath = string.Empty;
            importedProfile.SavedPassphrase = string.Empty;
            if (string.IsNullOrWhiteSpace(importedProfile.Name))
            {
                importedProfile.Name = importedProfile.DisplayEndpoint;
            }

            importedProfile.PortForwards ??= [];
            foreach (var pf in importedProfile.PortForwards)
            {
                if (pf.Id == Guid.Empty)
                {
                    pf.Id = Guid.NewGuid();
                }
                pf.ProfileId = importedProfile.Id;
                pf.ProfileName = importedProfile.Name;
            }

            await SaveOrUpdateProfileAsync(importedProfile);
            RefreshTabKeySelections();
            EditProfile?.RefreshAvailableKeys();

            var savedProfile = SavedProfiles.FirstOrDefault(p => p.Id == importedProfile.Id) ?? importedProfile;
            OpenProfileInActiveTab(savedProfile);
            if (SelectedTab is not null)
            {
                SelectedTab.ErrorMessage = string.Empty;
            }

            ProfileStatusMessage = importedKeyAdded
                ? $"Imported connection '{savedProfile.Name}' with SSH key"
                : $"Imported connection '{savedProfile.Name}'";
        }
        catch (Exception ex)
        {
            if (SelectedTab is not null)
            {
                SelectedTab.ErrorMessage = $"Failed to import connection: {ex.Message}";
            }
        }
    }

    [RelayCommand]
    private void EditSelectedProfile(SshConnectionProfile? profile)
    {
        if (profile is null)
        {
            return;
        }

        NavigateToEditProfile(profile);
    }

    [RelayCommand]
    private void OpenSettings()
    {
        NavigateToSettings();
    }

    [RelayCommand]
    private void OpenPortForwards()
    {
        NavigateToPortForwards(null);
    }

    [RelayCommand]
    private void OpenPortForwardsInNewTab()
    {
        var preferredProfile = SelectedTab?.SourceProfileId is { } profileId
            ? SavedProfiles.FirstOrDefault(p => p.Id == profileId)
            : null;
        PortForwards.Refresh(preferredProfile);
        NavigateToMain();

        var existingTab = Tabs.FirstOrDefault(t => t.IsPortForwardsTab);
        if (existingTab is not null)
        {
            SelectedTab = existingTab;
            return;
        }

        var pfTab = SshTabViewModel.CreatePortForwardsTab(_connectionManager, _uiDispatcher, ManagedKeys);
        Tabs.Add(pfTab);
        SelectedTab = pfTab;
        UpdateWindowTitle();
    }

    [RelayCommand]
    private void OpenEditProfileInNewTab()
    {
        if (SelectedTab?.SourceProfileId is not { } profileId)
        {
            return;
        }

        var profile = SavedProfiles.FirstOrDefault(p => p.Id == profileId);
        if (profile is null)
        {
            return;
        }

        NavigateToMain();

        var existingTab = Tabs.FirstOrDefault(t => t.IsEditProfileTab && t.SourceProfileId == profile.Id);
        if (existingTab is not null)
        {
            existingTab.EditProfileSession?.LoadProfile(profile);
            SelectedTab = existingTab;
            return;
        }

        SshTabViewModel? editTab = null;
        var tabEditVm = new EditProfileViewModel(
            this,
            _profileStorageService,
            _filePickerService,
            _connectionExportPrompter,
            () =>
            {
                if (editTab is not null)
                {
                    CloseTab(editTab);
                }
            });
        tabEditVm.LoadProfile(profile);

        editTab = SshTabViewModel.CreateEditProfileTab(
            _connectionManager,
            _uiDispatcher,
            ManagedKeys,
            tabEditVm,
            profile);
        Tabs.Add(editTab);
        SelectedTab = editTab;
        UpdateWindowTitle();
    }

    [RelayCommand]
    private void OpenKeyManager()
    {
        NavigateToKeyManager();
    }

    [RelayCommand]
    private async Task SaveActiveTabProfileAsync()
    {
        if (SelectedTab is null || SelectedTab.IsSftpTab || SelectedTab.IsPortForwardsTab || SelectedTab.IsEditProfileTab)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(SelectedTab.Host) && !string.IsNullOrWhiteSpace(SelectedTab.QuickCommandInput))
        {
            SelectedTab.ParseQuickCommandCommand.Execute(null);
        }

        if (string.IsNullOrWhiteSpace(SelectedTab.Host))
        {
            SelectedTab.ErrorMessage = "Enter a host before saving a profile.";
            return;
        }

        if (IsStorageLocked)
        {
            SelectedTab.ErrorMessage = "Unlock encrypted profile storage in Settings before saving.";
            return;
        }

        var newProfile = SelectedTab.ToProfile();
        await SaveOrUpdateProfileAsync(newProfile);
        SelectedTab.MarkAsSavedProfile(newProfile);
    }

    [RelayCommand]
    private async Task DeleteProfileAsync(SshConnectionProfile? profile)
    {
        if (profile is null)
        {
            return;
        }

        await DeleteProfileAndForwardsAsync(profile);
    }

    public async Task SaveVaultAsync()
    {
        await _profileStorageService.SaveStorageAsync(SavedProfiles, ManagedKeys);
        IsStorageEncrypted = _profileStorageService.IsFileEncrypted;
        IsStorageLocked = _profileStorageService.IsLocked;
        KeyManager?.SyncSecurityState();
    }

    public async Task AddManagedKeyAsync(ManagedSshKey key)
    {
        ManagedKeys.Insert(0, key);
        RefreshTabKeySelections();
        EditProfile?.RefreshAvailableKeys();
        await SaveVaultAsync();
    }

    public async Task DeleteManagedKeyAsync(ManagedSshKey key)
    {
        if (ManagedKeys.Remove(key))
        {
            foreach (var profile in SavedProfiles)
            {
                if (profile.PrivateKeyId == key.Id)
                {
                    profile.PrivateKeyId = null;
                }
            }

            foreach (var tab in Tabs)
            {
                if (tab.SelectedPrivateKey?.Id == key.Id)
                {
                    tab.SelectedPrivateKey = null;
                }
            }

            RefreshTabKeySelections();
            EditProfile?.RefreshAvailableKeys();
            foreach (var tab in Tabs)
            {
                tab.EditProfileSession?.RefreshAvailableKeys();
            }
            await SaveVaultAsync();
        }
    }

    public async Task SaveOrUpdateProfileAsync(SshConnectionProfile profile)
    {
        if (IsStorageLocked)
        {
            ProfileStatusMessage = "Unlock encrypted profile storage in Settings before saving.";
            return;
        }

        var existing = SavedProfiles.FirstOrDefault(p => p.Id == profile.Id)
            ?? SavedProfiles.FirstOrDefault(p =>
                p.Host.Equals(profile.Host, StringComparison.OrdinalIgnoreCase) &&
                p.Port == profile.Port &&
                p.Username.Equals(profile.Username, StringComparison.OrdinalIgnoreCase));

        if (existing is not null)
        {
            var index = SavedProfiles.IndexOf(existing);
            profile.Id = existing.Id;
            if (profile.PortForwards.Count == 0 && existing.PortForwards.Count > 0)
            {
                profile.PortForwards = existing.PortForwards.Select(pf => pf.Clone()).ToList();
            }
            SavedProfiles[index] = profile;
        }
        else
        {
            SavedProfiles.Insert(0, profile);
        }

        RebuildPortForwardsIndex();
        SortSavedProfilesByRecency();
        UpdateWorkbenchProfileSelection(SelectedTab?.SourceProfileId);
        foreach (var tab in Tabs)
        {
            if (tab.IsEditProfileTab && tab.SourceProfileId == profile.Id)
            {
                var label = string.IsNullOrWhiteSpace(profile.Name) ? profile.DisplayEndpoint : profile.Name;
                tab.Title = $"Edit: {label}";
            }
        }
        await SaveVaultAsync();

        var connectionKey = SshConnectionManager.BuildKey(profile.Host, profile.Port, profile.Username);
        foreach (var tab in Tabs)
        {
            tab.UpdateKeepAliveForProfile(profile.Id, profile.KeepAliveIntervalSeconds);
            tab.UpdateTerminalOptionsForProfile(profile);
            if (tab.SftpSession is { } sftp &&
                sftp.ConnectionKey.Equals(connectionKey, StringComparison.OrdinalIgnoreCase))
            {
                sftp.UpdateKeepAliveInterval(profile.KeepAliveIntervalSeconds);
            }
        }
        _connectionManager.UpdateConnectionKeepAlive(profile);

        ProfileStatusMessage = $"Saved profile '{profile.Name}'";
    }

    public async Task DeleteProfileAndForwardsAsync(SshConnectionProfile profile)
    {
        foreach (var rule in AllPortForwards.Where(r => r.ProfileId == profile.Id).ToList())
        {
            await _connectionManager.StopPortForwardAsync(rule);
        }

        if (SavedProfiles.Remove(profile))
        {
            RebuildPortForwardsIndex();
            RebuildFilteredProfiles();
            await SaveVaultAsync();
            ProfileStatusMessage = $"Removed profile '{profile.Name}'";
            UpdateWindowTitle();
        }
    }

    public async Task AddPortForwardRuleAsync(SshConnectionProfile profile, SshPortForwardRule rule)
    {
        rule.ProfileId = profile.Id;
        rule.ProfileName = string.IsNullOrWhiteSpace(profile.Name) ? profile.DisplayEndpoint : profile.Name;

        profile.PortForwards.Add(rule);
        AllPortForwards.Add(rule);

        var isServerConnected = _connectionManager.IsServerConnected(profile);
        rule.IsProfileConnected = isServerConnected;

        await SaveVaultAsync();
        UpdateWindowTitle();
    }

    public async Task DisconnectPortForwardAsync(SshPortForwardRule rule)
    {
        await _connectionManager.StopPortForwardAsync(rule);
        SyncPortForwardConnectionStates();
    }

    public async Task DeletePortForwardRuleAsync(SshPortForwardRule rule)
    {
        await _connectionManager.StopPortForwardAsync(rule);

        var owner = SavedProfiles.FirstOrDefault(p => p.Id == rule.ProfileId);
        if (owner is not null)
        {
            owner.PortForwards.RemoveAll(r => r.Id == rule.Id);
        }

        AllPortForwards.Remove(rule);
        await SaveVaultAsync();
        SyncPortForwardConnectionStates();
    }

    public async Task TogglePortForwardAutoStartAsync(SshPortForwardRule rule)
    {
        var updated = !rule.AutoStart;
        rule.AutoStart = updated;

        var owner = SavedProfiles.FirstOrDefault(p => p.Id == rule.ProfileId);
        var storedRule = owner?.PortForwards.FirstOrDefault(r => r.Id == rule.Id);
        if (storedRule is not null && !ReferenceEquals(storedRule, rule))
        {
            storedRule.AutoStart = updated;
        }

        await SaveVaultAsync();
    }

    public async Task ApplyKeepAliveDefaultChangeAsync(int previousDefaultSeconds, int newDefaultSeconds)
    {
        var normalizedNew = SshConnectionManager.NormalizeKeepAliveSeconds(newDefaultSeconds);
        var updatedVault = false;

        if (normalizedNew != previousDefaultSeconds && !IsStorageLocked)
        {
            foreach (var profile in SavedProfiles)
            {
                if (profile.KeepAliveIntervalSeconds == previousDefaultSeconds)
                {
                    profile.KeepAliveIntervalSeconds = normalizedNew;
                    updatedVault = true;
                }
            }

            if (updatedVault)
            {
                await SaveVaultAsync();
            }
        }

        foreach (var tab in Tabs)
        {
            tab.ApplyKeepAliveDefault(previousDefaultSeconds, normalizedNew);
            if (tab.SftpSession is { } sftp)
            {
                sftp.UpdateKeepAliveInterval(ResolveKeepAliveForConnectionKey(sftp.ConnectionKey, normalizedNew));
            }
        }

        _connectionManager.ApplyKeepAliveIntervals(key => ResolveKeepAliveForConnectionKey(key, normalizedNew));
    }

    private int ResolveKeepAliveForConnectionKey(string connectionKey, int fallbackDefault)
    {
        foreach (var profile in SavedProfiles)
        {
            if (SshConnectionManager.BuildKey(profile.Host, profile.Port, profile.Username)
                .Equals(connectionKey, StringComparison.OrdinalIgnoreCase))
            {
                return profile.KeepAliveIntervalSeconds;
            }
        }

        return fallbackDefault;
    }

    public async Task<(bool Success, string Error)> TogglePortForwardAsync(SshPortForwardRule rule)
    {
        if ((rule.IsActive || rule.IsReconnecting) && _connectionManager.IsPortForwardTracked(rule.Id))
        {
            await _connectionManager.StopPortForwardAsync(rule);
            UpdateWindowTitle();
            return (true, string.Empty);
        }

        if (rule.IsActive || rule.IsReconnecting)
        {
            await _connectionManager.StopPortForwardAsync(rule);
        }

        var owner = SavedProfiles.FirstOrDefault(p => p.Id == rule.ProfileId);
        if (owner is null)
        {
            return (false, $"Profile '{rule.ProfileName}' was not found.");
        }

        var result = await _connectionManager.StartPortForwardAsync(owner, rule);
        SyncPortForwardConnectionStates();
        return result;
    }

    public async Task ReloadProfilesFromStorageAsync(bool allowInteractiveUnlock = true)
    {
        var loadResult = await _profileStorageService.LoadStorageAsync(allowInteractiveUnlock);

        await _uiDispatcher.InvokeAsync(() =>
        {
            IsStorageEncrypted = loadResult.IsEncrypted;
            IsStorageLocked = loadResult.IsLocked;

            SavedProfiles.Clear();
            foreach (var profile in loadResult.Profiles)
            {
                SavedProfiles.Add(profile);
            }
            SortSavedProfilesByRecency();
            UpdateWorkbenchProfileSelection(SelectedTab?.SourceProfileId);

            ManagedKeys.Clear();
            foreach (var key in loadResult.ManagedKeys)
            {
                ManagedKeys.Add(key);
            }

            RefreshTabKeySelections();
            EditProfile?.RefreshAvailableKeys();
            Settings?.SyncStorageSecurityState();
            KeyManager?.SyncSecurityState();

            if (loadResult.IsLocked)
            {
                ProfileStatusMessage = "Profiles & SSH keys are encrypted and locked.";
            }
            else if (!string.IsNullOrWhiteSpace(loadResult.ErrorMessage))
            {
                ProfileStatusMessage = loadResult.ErrorMessage;
            }
            else
            {
                ProfileStatusMessage = string.Empty;
            }

            RebuildPortForwardsIndex();
            SyncPortForwardConnectionStates();
            UpdateWindowTitle();

            if (!loadResult.IsLocked && !_startupTasksTriggered)
            {
                _startupTasksTriggered = true;
                _ = RunStartupTasksAsync();
            }
        });
    }

    public async Task<ProfileSyncResult> SyncProfilesAsync(
        SshConnectionProfile? overrideHost = null,
        string? overrideRemotePath = null)
    {
        var settings = _appSettingsService.Current;
        var hostProfile = overrideHost
            ?? SavedProfiles.FirstOrDefault(p => p.Id == settings.ProfileSyncHostProfileId);
        if (hostProfile is null)
        {
            return new ProfileSyncResult(false, false, "Error",
                "Select a saved SSH host profile in Settings before syncing.");
        }

        var remotePath = string.IsNullOrWhiteSpace(overrideRemotePath)
            ? settings.ProfileSyncRemotePath
            : overrideRemotePath.Trim();

        try
        {
            var result = await _profileSyncService.SyncAsync(hostProfile, remotePath);
            if (result.Success && result.LocalFileUpdated)
            {
                await ReloadProfilesFromStorageAsync(allowInteractiveUnlock: true);
            }

            return result;
        }
        catch (Exception ex)
        {
            return new ProfileSyncResult(false, false, "Error", $"Profile sync failed: {ex.Message}");
        }
    }

    private async Task RunStartupTasksAsync()
    {
        var settings = _appSettingsService.Current;
        if (settings.ProfileSyncEnabled &&
            settings.ProfileSyncAutoOnStartup &&
            settings.ProfileSyncHostProfileId is not null)
        {
            var syncResult = await SyncProfilesAsync();
            await _uiDispatcher.InvokeAsync(() =>
            {
                ProfileStatusMessage = syncResult.Message;
            });
        }

        if (_appSettingsService.Current.AutoStartPortForwardsOnConnect)
        {
            await StartAutoConnectPortForwardsOnStartupAsync();
        }
    }

    private void RefreshTabKeySelections()
    {
        foreach (var tab in Tabs)
        {
            tab.RefreshAvailableKeysSelection();
        }
    }

    private SshTabViewModel PrepareTabForProfile(SshConnectionProfile profile)
    {
        var targetTab = SelectedTab;
        if (targetTab is null ||
            targetTab.IsSftpTab ||
            targetTab.IsLocalShellTab ||
            targetTab.IsPortForwardsTab ||
            targetTab.IsEditProfileTab ||
            targetTab.IsConnected ||
            targetTab.IsConnecting)
        {
            targetTab = CreateTrackedTab();
            Tabs.Add(targetTab);
            SelectedTab = targetTab;
        }

        targetTab.ApplyProfile(profile);
        return targetTab;
    }

    private SshTabViewModel CreateTrackedTab()
    {
        var tab = new SshTabViewModel(
            _connectionManager,
            _uiDispatcher,
            ManagedKeys,
            NavigateToKeyManager,
            _appSettingsService.Current,
            (title, instruction) => _profileStorageService.VerifyEncryptionPassphraseAsync(title, instruction),
            _clipboardService);
        tab.ConnectionStateChanged += OnTabConnectionStateChanged;
        return tab;
    }

    private void OnPoolStateChanged(object? sender, EventArgs e)
    {
        SyncPortForwardConnectionStates();
    }

    private void OnHostKeyFingerprintDiscovered(object? sender, HostKeyDiscoveredEventArgs e)
    {
        void Apply()
        {
            foreach (var tab in Tabs)
            {
                tab.RecordDiscoveredHostKey(e.Host, e.Port, e.Username, e.Fingerprint);
            }

            var updatedAnySavedProfile = false;
            var normalizedPort = e.Port is > 0 and <= 65535 ? e.Port : 22;

            foreach (var profile in SavedProfiles)
            {
                var matches = (e.ProfileId != Guid.Empty && profile.Id == e.ProfileId) ||
                    (profile.Host.Equals(e.Host.Trim(), StringComparison.OrdinalIgnoreCase) &&
                     profile.Port == normalizedPort &&
                     profile.Username.Equals(e.Username.Trim(), StringComparison.Ordinal));

                if (!matches || !string.IsNullOrWhiteSpace(profile.ExpectedHostKeyFingerprint))
                {
                    continue;
                }

                // Populate expected fingerprint on first connect while preserving TrustAllHostKeys.
                profile.ExpectedHostKeyFingerprint = e.Fingerprint;
                EditProfile?.ApplyDiscoveredHostKey(profile.Id, e.Fingerprint);
                updatedAnySavedProfile = true;
            }

            if (updatedAnySavedProfile && !IsStorageLocked)
            {
                _ = SaveVaultAsync();
            }
        }

        if (_uiDispatcher.CheckAccess())
        {
            Apply();
        }
        else
        {
            _uiDispatcher.Post(Apply);
        }
    }

    private void OnTabConnectionStateChanged(object? sender, EventArgs e)
    {
        if (sender is SshTabViewModel tab && !tab.IsSftpTab && !tab.IsPortForwardsTab && tab.IsConnected && tab.SourceProfileId is { } profileId)
        {
            var profile = SavedProfiles.FirstOrDefault(p => p.Id == profileId);
            if (profile is not null)
            {
                profile.LastConnected = DateTimeOffset.Now;
                SortSavedProfilesByRecency();
                UpdateWorkbenchProfileSelection(SelectedTab?.SourceProfileId);
                if (!IsStorageLocked)
                {
                    _ = SaveVaultAsync();
                }
            }
        }

        SyncPortForwardConnectionStates();
    }

    private async Task StartAutoConnectPortForwardsOnStartupAsync()
    {
        var profilesSnapshot = SavedProfiles.ToList();
        foreach (var profile in profilesSnapshot)
        {
            var rules = AllPortForwards
                .Where(r => r.ProfileId == profile.Id && r.AutoStart && !r.IsActive)
                .ToList();

            foreach (var rule in rules)
            {
                await _connectionManager.StartPortForwardAsync(profile, rule);
            }
        }

        SyncPortForwardConnectionStates();
    }

    private void RebuildPortForwardsIndex()
    {
        var activeLookup = AllPortForwards.Where(r => r.IsActive).ToDictionary(r => r.Id);
        AllPortForwards.Clear();

        foreach (var profile in SavedProfiles)
        {
            var displayName = string.IsNullOrWhiteSpace(profile.Name) ? profile.DisplayEndpoint : profile.Name;
            foreach (var rule in profile.PortForwards)
            {
                rule.ProfileId = profile.Id;
                rule.ProfileName = displayName;
                if (activeLookup.TryGetValue(rule.Id, out var activeRule))
                {
                    rule.IsActive = activeRule.IsActive;
                    rule.StatusText = activeRule.StatusText;
                }
                AllPortForwards.Add(rule);
            }
        }

        SyncPortForwardConnectionStates();
    }

    private void SyncPortForwardConnectionStates()
    {
        void Sync()
        {
            Dictionary<Guid, SshConnectionProfile>? profileById = AllPortForwards.Count > 0
                ? new Dictionary<Guid, SshConnectionProfile>(SavedProfiles.Count)
                : null;

            foreach (var profile in SavedProfiles)
            {
                profile.IsConnected = _connectionManager.IsServerConnected(profile);
                if (profileById is not null)
                {
                    profileById[profile.Id] = profile;
                }
            }

            List<SshPortForwardRule>? activeRules = null;
            foreach (var rule in AllPortForwards)
            {
                var connected = profileById is not null &&
                    profileById.TryGetValue(rule.ProfileId, out var owner) &&
                    owner.IsConnected;
                rule.IsProfileConnected = connected;

                var isRuleActive = connected && _connectionManager.IsPortForwardActive(rule.Id);
                var isRuleReconnecting = !isRuleActive && _connectionManager.IsPortForwardReconnecting(rule.Id);
                rule.IsActive = isRuleActive;
                rule.IsReconnecting = isRuleReconnecting;
                if (isRuleActive)
                {
                    if (!string.Equals(rule.StatusText, "Active", StringComparison.Ordinal))
                    {
                        rule.StatusText = "Active";
                    }
                    activeRules ??= [];
                    activeRules.Add(rule);
                }
                else if (isRuleReconnecting)
                {
                    rule.StatusText = "Reconnecting...";
                }
                else if (!rule.StatusText.StartsWith("Error:", StringComparison.Ordinal) &&
                         !string.Equals(rule.StatusText, "Connecting...", StringComparison.Ordinal) &&
                         !string.Equals(rule.StatusText, "Reconnecting...", StringComparison.Ordinal))
                {
                    rule.StatusText = "Stopped";
                }
            }

            ActivePortForwardCount = activeRules?.Count ?? 0;

            foreach (var tab in Tabs)
            {
                if (tab.IsSftpTab || tab.IsLocalShellTab || tab.IsPortForwardsTab || tab.IsEditProfileTab || activeRules is null)
                {
                    tab.UpdateActiveForwardsSummary(0, null);
                    continue;
                }

                var matchCount = 0;
                string? firstDesc = null;
                var tabHost = tab.Host.Trim();
                var tabPort = tab.Port is > 0 and <= 65535 ? tab.Port : 22;
                var tabUser = tab.Username.Trim();

                foreach (var rule in activeRules)
                {
                    var isMatch = (tab.SourceProfileId is { } pid && rule.ProfileId == pid) ||
                        (profileById is not null &&
                         profileById.TryGetValue(rule.ProfileId, out var owner) &&
                         owner.Host.Equals(tabHost, StringComparison.OrdinalIgnoreCase) &&
                         owner.Port == tabPort &&
                         owner.Username.Equals(tabUser, StringComparison.Ordinal));

                    if (isMatch)
                    {
                        matchCount++;
                        firstDesc ??= rule.MappingSummary;
                    }
                }

                tab.UpdateActiveForwardsSummary(matchCount, firstDesc);
            }

            UpdateWindowTitle();
        }

        if (_uiDispatcher.CheckAccess())
        {
            Sync();
        }
        else
        {
            _uiDispatcher.Post(Sync);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _connectionManager.PoolStateChanged -= OnPoolStateChanged;
        _connectionManager.HostKeyFingerprintDiscovered -= OnHostKeyFingerprintDiscovered;
        foreach (var tab in Tabs)
        {
            tab.ConnectionStateChanged -= OnTabConnectionStateChanged;
            tab.Dispose();
        }
        _connectionManager.DisposeAll();
        GC.SuppressFinalize(this);
    }
}
