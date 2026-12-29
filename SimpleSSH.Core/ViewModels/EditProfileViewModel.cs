using System.Collections.ObjectModel;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SimpleSSH.Core.Abstractions;
using SimpleSSH.Core.Models;
using SimpleSSH.Core.Security;
using SimpleSSH.Core.Serialization;
using SimpleSSH.Core.Services;

namespace SimpleSSH.Core.ViewModels;

/// <summary>
/// ViewModel for creating or editing an <see cref="SshConnectionProfile"/> with all SSH.NET options.
/// </summary>
public partial class EditProfileViewModel : ObservableObject
{
    private readonly MainViewModel _mainViewModel;
    private readonly ProfileStorageService _profileStorageService;
    private readonly IFilePickerService _filePicker;
    private readonly IConnectionExportPrompter _connectionExportPrompter;
    private readonly Action? _closeTabCallback;
    private SshConnectionProfile? _editingOriginal;
    private Guid _profileId;
    private Guid? _pendingKeyId;
    private string _legacyPrivateKeyPath = string.Empty;
    private string _legacyPassphrase = string.Empty;
    private DateTimeOffset? _lastConnected;
    private List<SshPortForwardRule> _portForwards = [];

    public EditProfileViewModel(
        MainViewModel mainViewModel,
        ProfileStorageService profileStorageService,
        IFilePickerService filePicker,
        IConnectionExportPrompter connectionExportPrompter,
        Action? closeTabCallback = null)
    {
        _mainViewModel = mainViewModel;
        _profileStorageService = profileStorageService;
        _filePicker = filePicker;
        _connectionExportPrompter = connectionExportPrompter;
        _closeTabCallback = closeTabCallback;

        PageTitle = "New SSH Profile";
        Name = string.Empty;
        Host = string.Empty;
        Port = 22;
        Username = Environment.UserName;
        UsePasswordAuth = true;
        SavedPassword = string.Empty;
        IsSavedPasswordHidden = true;
        UsePrivateKey = false;
        SelectedPrivateKey = null;
        TotpSecret = string.Empty;
        IsTotpSecretHidden = true;
        TimeoutSeconds = 30;
        ChannelCloseTimeoutSeconds = 1;
        KeepAliveIntervalSeconds = 30;
        RetryAttempts = 10;
        MaxSessions = 10;
        EncodingName = "utf-8";
        ProxyType = "None";
        ProxyHost = string.Empty;
        ProxyPort = 1080;
        ProxyUsername = string.Empty;
        ProxyPassword = string.Empty;
        TerminalName = "xterm-256color";
        Columns = 120;
        Rows = 40;
        TerminalWidthPixels = 800;
        TerminalHeightPixels = 600;
        ShellBufferSize = 4096;
        TrustAllHostKeys = true;
        ExpectedHostKeyFingerprint = string.Empty;
        ErrorMessage = string.Empty;
        StatusMessage = string.Empty;

        ResetAlgorithms();
    }

    public ObservableCollection<ManagedSshKey> AvailableKeys => _mainViewModel.ManagedKeys;

    public ObservableCollection<SshConnectionProfile> AvailableJumpHostProfiles { get; } = [];

    public bool HasAvailableKeys => AvailableKeys.Count > 0;

    public string[] EncodingOptions { get; } = ["utf-8", "ascii", "iso-8859-1", "utf-16"];

    public string[] ProxyTypeOptions { get; } = ["None", "Http", "Socks4", "Socks5"];

    public ObservableCollection<SelectableAlgorithmItem> EncryptionItems { get; } = [];

    public ObservableCollection<SelectableAlgorithmItem> KeyExchangeItems { get; } = [];

    public ObservableCollection<SelectableAlgorithmItem> HostKeyItems { get; } = [];

    public ObservableCollection<SelectableAlgorithmItem> HmacItems { get; } = [];

    [ObservableProperty]
    public partial string PageTitle { get; set; }

    [ObservableProperty]
    public partial bool IsExistingProfile { get; set; }

    [ObservableProperty]
    public partial string Name { get; set; }

    [ObservableProperty]
    public partial string Host { get; set; }

    [ObservableProperty]
    public partial int Port { get; set; }

    [ObservableProperty]
    public partial string Username { get; set; }

    // Authentication
    [ObservableProperty]
    public partial bool UsePasswordAuth { get; set; }

    [ObservableProperty]
    public partial string SavedPassword { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SavedPasswordToggleText))]
    public partial bool IsSavedPasswordHidden { get; set; }

    public string SavedPasswordToggleText => IsSavedPasswordHidden ? "Show" : "Hide";

    [ObservableProperty]
    public partial bool UsePrivateKey { get; set; }

    [ObservableProperty]
    public partial ManagedSshKey? SelectedPrivateKey { get; set; }

    [ObservableProperty]
    public partial bool UseKeyboardInteractive { get; set; }

    [ObservableProperty]
    public partial bool UseTotp { get; set; }

    [ObservableProperty]
    public partial string TotpSecret { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TotpSecretToggleText))]
    public partial bool IsTotpSecretHidden { get; set; }

    public string TotpSecretToggleText => IsTotpSecretHidden ? "Show" : "Hide";

    // ConnectionInfo & BaseClient
    [ObservableProperty]
    public partial int TimeoutSeconds { get; set; }

    [ObservableProperty]
    public partial int ChannelCloseTimeoutSeconds { get; set; }

    [ObservableProperty]
    public partial int KeepAliveIntervalSeconds { get; set; }

    [ObservableProperty]
    public partial int RetryAttempts { get; set; }

    [ObservableProperty]
    public partial int MaxSessions { get; set; }

    [ObservableProperty]
    public partial string EncodingName { get; set; }

    // Proxy
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsProxyEnabled))]
    public partial string ProxyType { get; set; }

    [ObservableProperty]
    public partial string ProxyHost { get; set; }

    [ObservableProperty]
    public partial int ProxyPort { get; set; }

    [ObservableProperty]
    public partial string ProxyUsername { get; set; }

    [ObservableProperty]
    public partial string ProxyPassword { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasJumpHostProfile))]
    public partial SshConnectionProfile? SelectedJumpHostProfile { get; set; }

    public bool HasJumpHostProfile => SelectedJumpHostProfile is not null;

    // Terminal features
    [ObservableProperty]
    public partial bool AllowOsc52Write { get; set; } = true;

    [ObservableProperty]
    public partial bool AllowOsc52Read { get; set; }

    [ObservableProperty]
    public partial bool EnableDynamicTitle { get; set; } = true;

    [ObservableProperty]
    public partial bool EnableSynchronizedOutput { get; set; } = true;

    [ObservableProperty]
    public partial bool EnableFocusReporting { get; set; } = true;

    [ObservableProperty]
    public partial bool EnableKittyKeyboard { get; set; } = true;

    [ObservableProperty]
    public partial bool EnableHyperlinks { get; set; } = true;

    [ObservableProperty]
    public partial bool EnableBellAndNotifications { get; set; } = true;

    [ObservableProperty]
    public partial bool EnablePtyUtf8Mode { get; set; } = true;

    [ObservableProperty]
    public partial bool EnableTcpKeepAlive { get; set; } = true;

    [ObservableProperty]
    public partial bool EnableActiveConnectionProbe { get; set; } = true;

    // ShellStream
    [ObservableProperty]
    public partial string TerminalName { get; set; }

    [ObservableProperty]
    public partial int Columns { get; set; }

    [ObservableProperty]
    public partial int Rows { get; set; }

    [ObservableProperty]
    public partial int TerminalWidthPixels { get; set; }

    [ObservableProperty]
    public partial int TerminalHeightPixels { get; set; }

    [ObservableProperty]
    public partial int ShellBufferSize { get; set; }

    // Security & Compression
    [ObservableProperty]
    public partial bool EnableCompression { get; set; }

    [ObservableProperty]
    public partial bool TrustAllHostKeys { get; set; }

    [ObservableProperty]
    public partial string ExpectedHostKeyFingerprint { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError))]
    public partial string ErrorMessage { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasStatus))]
    public partial string StatusMessage { get; set; }

    public bool IsProxyEnabled => !string.Equals(ProxyType, "None", StringComparison.OrdinalIgnoreCase);

    public bool HasError => !string.IsNullOrWhiteSpace(ErrorMessage);

    public bool HasStatus => !string.IsNullOrWhiteSpace(StatusMessage);

    public void RefreshAvailableKeys()
    {
        OnPropertyChanged(nameof(HasAvailableKeys));
        var targetId = SelectedPrivateKey?.Id ?? _pendingKeyId;
        if (targetId is { } id)
        {
            SelectedPrivateKey = AvailableKeys.FirstOrDefault(k => k.Id == id);
        }
    }

    public void LoadNewProfile(AppSettings defaults)
    {
        var fresh = new SshConnectionProfile
        {
            Username = Environment.UserName,
            TimeoutSeconds = defaults.DefaultTimeoutSeconds,
            KeepAliveIntervalSeconds = defaults.DefaultKeepAliveSeconds,
            Columns = defaults.DefaultColumns,
            Rows = defaults.DefaultRows,
            AllowOsc52Write = defaults.Osc52WriteEnabled,
            AllowOsc52Read = defaults.Osc52ReadEnabled,
            EnableDynamicTitle = defaults.DynamicTabTitlesEnabled,
            EnableSynchronizedOutput = defaults.SynchronizedOutputEnabled,
            EnableFocusReporting = defaults.FocusReportingEnabled,
            EnableKittyKeyboard = defaults.KittyKeyboardProtocolEnabled,
            EnableHyperlinks = defaults.Osc8HyperlinksEnabled,
            EnableBellAndNotifications = defaults.TerminalBellAndNotificationsEnabled,
            EnablePtyUtf8Mode = defaults.ExplicitPtyUtf8Mode,
            EnableTcpKeepAlive = defaults.TcpKeepAliveEnabled,
            EnableActiveConnectionProbe = defaults.ActiveConnectionProbeEnabled
        };

        _editingOriginal = null;
        IsExistingProfile = false;
        PageTitle = "New SSH Profile";
        PopulateFields(fresh);
    }

    public void LoadProfile(SshConnectionProfile profile)
    {
        _editingOriginal = profile;
        IsExistingProfile = true;
        PageTitle = string.IsNullOrWhiteSpace(profile.Name)
            ? $"Edit Profile ({profile.DisplayEndpoint})"
            : $"Edit Profile - {profile.Name}";
        PopulateFields(profile);
    }

    private void PopulateFields(SshConnectionProfile profile)
    {
        _profileId = profile.Id;
        _lastConnected = profile.LastConnected;
        _portForwards = profile.PortForwards.Select(pf => pf.Clone()).ToList();
        _pendingKeyId = profile.PrivateKeyId;
        _legacyPrivateKeyPath = profile.PrivateKeyPath;
        _legacyPassphrase = profile.SavedPassphrase;

        Name = profile.Name;
        Host = profile.Host;
        Port = profile.Port is > 0 and <= 65535 ? profile.Port : 22;
        Username = profile.Username;

        UsePasswordAuth = profile.UsePasswordAuth;
        SavedPassword = profile.SavedPassword;
        IsSavedPasswordHidden = true;
        UsePrivateKey = profile.UsePrivateKey;
        SelectedPrivateKey = profile.PrivateKeyId is { } id
            ? AvailableKeys.FirstOrDefault(k => k.Id == id)
            : null;
        UseKeyboardInteractive = profile.UseKeyboardInteractive;
        UseTotp = profile.UseTotp;
        TotpSecret = profile.TotpSecret;
        IsTotpSecretHidden = true;

        TimeoutSeconds = profile.TimeoutSeconds > 0 ? profile.TimeoutSeconds : 30;
        ChannelCloseTimeoutSeconds = profile.ChannelCloseTimeoutSeconds > 0 ? profile.ChannelCloseTimeoutSeconds : 1;
        KeepAliveIntervalSeconds = profile.KeepAliveIntervalSeconds >= 0 ? profile.KeepAliveIntervalSeconds : 30;
        RetryAttempts = profile.RetryAttempts > 0 ? profile.RetryAttempts : 10;
        MaxSessions = profile.MaxSessions > 0 ? profile.MaxSessions : 10;
        EncodingName = EncodingOptions.Contains(profile.EncodingName) ? profile.EncodingName : "utf-8";

        ProxyType = ProxyTypeOptions.Contains(profile.ProxyType) ? profile.ProxyType : "None";
        ProxyHost = profile.ProxyHost;
        ProxyPort = profile.ProxyPort is > 0 and <= 65535 ? profile.ProxyPort : 1080;
        ProxyUsername = profile.ProxyUsername;
        ProxyPassword = profile.ProxyPassword;

        AvailableJumpHostProfiles.Clear();
        foreach (var candidate in _mainViewModel.SavedProfiles)
        {
            if (candidate.Id != _profileId)
            {
                AvailableJumpHostProfiles.Add(candidate);
            }
        }
        SelectedJumpHostProfile = profile.JumpHostProfileId is { } jumpId
            ? AvailableJumpHostProfiles.FirstOrDefault(p => p.Id == jumpId)
            : null;

        AllowOsc52Write = profile.AllowOsc52Write;
        AllowOsc52Read = profile.AllowOsc52Read;
        EnableDynamicTitle = profile.EnableDynamicTitle;
        EnableSynchronizedOutput = profile.EnableSynchronizedOutput;
        EnableFocusReporting = profile.EnableFocusReporting;
        EnableKittyKeyboard = profile.EnableKittyKeyboard;
        EnableHyperlinks = profile.EnableHyperlinks;
        EnableBellAndNotifications = profile.EnableBellAndNotifications;
        EnablePtyUtf8Mode = profile.EnablePtyUtf8Mode;
        EnableTcpKeepAlive = profile.EnableTcpKeepAlive;
        EnableActiveConnectionProbe = profile.EnableActiveConnectionProbe;

        TerminalName = string.IsNullOrWhiteSpace(profile.TerminalName) ? "xterm-256color" : profile.TerminalName;
        Columns = profile.Columns > 0 ? profile.Columns : 120;
        Rows = profile.Rows > 0 ? profile.Rows : 40;
        TerminalWidthPixels = profile.TerminalWidthPixels > 0 ? profile.TerminalWidthPixels : 800;
        TerminalHeightPixels = profile.TerminalHeightPixels > 0 ? profile.TerminalHeightPixels : 600;
        ShellBufferSize = profile.ShellBufferSize >= 512 ? profile.ShellBufferSize : 4096;

        PopulateAlgorithmItems(EncryptionItems, SshAlgorithmCatalog.DefaultEncryptions, profile.EnabledEncryptions, profile.PreferredEncryption);
        PopulateAlgorithmItems(KeyExchangeItems, SshAlgorithmCatalog.DefaultKeyExchangeAlgorithms, profile.EnabledKeyExchangeAlgorithms, profile.PreferredKeyExchange);
        PopulateAlgorithmItems(HostKeyItems, SshAlgorithmCatalog.DefaultHostKeyAlgorithms, profile.EnabledHostKeyAlgorithms, profile.PreferredHostKeyAlgorithm);
        PopulateAlgorithmItems(HmacItems, SshAlgorithmCatalog.DefaultHmacAlgorithms, profile.EnabledHmacAlgorithms, profile.PreferredHmacAlgorithm);

        EnableCompression = profile.EnableCompression;
        TrustAllHostKeys = profile.TrustAllHostKeys;
        ExpectedHostKeyFingerprint = profile.ExpectedHostKeyFingerprint;

        OnPropertyChanged(nameof(HasAvailableKeys));
        ErrorMessage = string.Empty;
        StatusMessage = string.Empty;
    }

    private static void PopulateAlgorithmItems(
        ObservableCollection<SelectableAlgorithmItem> target,
        string[] catalogDefaults,
        IReadOnlyList<string> savedEnabled,
        string legacyPreferred)
    {
        target.Clear();

        if (savedEnabled is { Count: > 0 })
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var name in savedEnabled)
            {
                if (catalogDefaults.Contains(name, StringComparer.Ordinal) && seen.Add(name))
                {
                    target.Add(new SelectableAlgorithmItem(
                        name,
                        isSelected: true,
                        isInsecure: SshAlgorithmCatalog.IsInsecure(name),
                        isPostQuantum: SshAlgorithmCatalog.IsPostQuantum(name)));
                }
            }

            foreach (var name in catalogDefaults)
            {
                if (seen.Add(name))
                {
                    target.Add(new SelectableAlgorithmItem(
                        name,
                        isSelected: false,
                        isInsecure: SshAlgorithmCatalog.IsInsecure(name),
                        isPostQuantum: SshAlgorithmCatalog.IsPostQuantum(name)));
                }
            }
            return;
        }

        var ordered = catalogDefaults.ToList();
        var hasLegacyPreferred = !string.IsNullOrWhiteSpace(legacyPreferred) &&
            !legacyPreferred.StartsWith("Any", StringComparison.OrdinalIgnoreCase) &&
            ordered.Remove(legacyPreferred);
        if (hasLegacyPreferred)
        {
            ordered.Insert(0, legacyPreferred);
        }

        foreach (var name in ordered)
        {
            var isSelected = (hasLegacyPreferred && name.Equals(legacyPreferred, StringComparison.Ordinal)) ||
                SshAlgorithmCatalog.IsDefaultEnabled(name);
            target.Add(new SelectableAlgorithmItem(
                name,
                isSelected,
                isInsecure: SshAlgorithmCatalog.IsInsecure(name),
                isPostQuantum: SshAlgorithmCatalog.IsPostQuantum(name)));
        }
    }

    [RelayCommand]
    private async Task ToggleSavedPasswordVisibilityAsync()
    {
        if (!IsSavedPasswordHidden)
        {
            IsSavedPasswordHidden = true;
            return;
        }

        var verified = await _profileStorageService.VerifyEncryptionPassphraseAsync(
            "Verify Encryption Passphrase",
            "Enter your profile storage encryption passphrase to reveal the saved password.");
        if (verified)
        {
            IsSavedPasswordHidden = false;
        }
    }

    [RelayCommand]
    private async Task ToggleTotpSecretVisibilityAsync()
    {
        if (!IsTotpSecretHidden)
        {
            IsTotpSecretHidden = true;
            return;
        }

        var verified = await _profileStorageService.VerifyEncryptionPassphraseAsync(
            "Verify Encryption Passphrase",
            "Enter your profile storage encryption passphrase to reveal the TOTP key.");
        if (verified)
        {
            IsTotpSecretHidden = false;
        }
    }

    [RelayCommand]
    private void ResetAlgorithms()
    {
        PopulateAlgorithmItems(EncryptionItems, SshAlgorithmCatalog.DefaultEncryptions, [], string.Empty);
        PopulateAlgorithmItems(KeyExchangeItems, SshAlgorithmCatalog.DefaultKeyExchangeAlgorithms, [], string.Empty);
        PopulateAlgorithmItems(HostKeyItems, SshAlgorithmCatalog.DefaultHostKeyAlgorithms, [], string.Empty);
        PopulateAlgorithmItems(HmacItems, SshAlgorithmCatalog.DefaultHmacAlgorithms, [], string.Empty);
        StatusMessage = "Reset algorithms to secure defaults (most secure first; insecure algorithms unchecked).";
        ErrorMessage = string.Empty;
    }

    [RelayCommand]
    private void ClearJumpHost()
    {
        SelectedJumpHostProfile = null;
    }

    [RelayCommand]
    private void ManageKeys()
    {
        _mainViewModel.NavigateToKeyManager();
    }

    [RelayCommand]
    private async Task SaveAsync()
    {
        var built = BuildValidatedProfile();
        if (built is null)
        {
            return;
        }

        await _mainViewModel.SaveOrUpdateProfileAsync(built);
        _editingOriginal = _mainViewModel.SavedProfiles.FirstOrDefault(p => p.Id == built.Id) ?? built;
        IsExistingProfile = true;
        StatusMessage = $"Saved profile '{built.Name}'.";
    }

    [RelayCommand]
    private async Task SaveAndConnectAsync()
    {
        var built = BuildValidatedProfile();
        if (built is null)
        {
            return;
        }

        await _mainViewModel.SaveOrUpdateProfileAsync(built);
        _closeTabCallback?.Invoke();
        _mainViewModel.NavigateToMain();
        await _mainViewModel.ConnectProfileCommand.ExecuteAsync(built);
    }

    [RelayCommand]
    private async Task ExportAsync()
    {
        var built = BuildValidatedProfile();
        if (built is null)
        {
            return;
        }

        var managedKey = built.UsePrivateKey && built.PrivateKeyId is { } keyId
            ? _mainViewModel.ManagedKeys.FirstOrDefault(k => k.Id == keyId)
            : null;
        var hasSavedSshKey = managedKey is not null;
        var hasSavedPassword = built.UsePasswordAuth && !string.IsNullOrEmpty(built.SavedPassword);
        var hasSavedTotpKey = built.UseTotp && !string.IsNullOrWhiteSpace(built.TotpSecret);

        var promptRequest = new ConnectionExportPromptRequest(
            string.IsNullOrWhiteSpace(built.Name) ? built.DisplayEndpoint : built.Name,
            hasSavedSshKey,
            managedKey?.DisplayLabel,
            hasSavedPassword,
            hasSavedTotpKey);

        var choice = await _connectionExportPrompter.PromptExportOptionsAsync(promptRequest);
        if (choice is null)
        {
            return;
        }

        var exportProfile = built.Clone();
        exportProfile.LastConnected = null;
        exportProfile.PrivateKeyPath = string.Empty;
        exportProfile.SavedPassphrase = string.Empty;

        if (!choice.IncludePassword)
        {
            exportProfile.SavedPassword = string.Empty;
        }

        if (!choice.IncludeTotpKey)
        {
            exportProfile.TotpSecret = string.Empty;
        }

        ManagedSshKey? includedKey = null;
        if (choice.IncludeSshKey && managedKey is not null)
        {
            includedKey = new ManagedSshKey
            {
                Id = managedKey.Id,
                Name = managedKey.Name,
                Algorithm = managedKey.Algorithm,
                KeyBits = managedKey.KeyBits,
                Fingerprint = managedKey.Fingerprint,
                PublicKeyOpenSsh = managedKey.PublicKeyOpenSsh,
                PrivateKeyPem = managedKey.PrivateKeyPem,
                CreatedAt = managedKey.CreatedAt
            };
        }
        else
        {
            exportProfile.PrivateKeyId = null;
        }

        var exportDoc = new ConnectionExportDocument
        {
            Format = "SimpleSSH.ConnectionExport",
            SchemaVersion = 1,
            ExportedAt = DateTimeOffset.UtcNow,
            Profile = exportProfile,
            IncludedSshKey = includedKey
        };

        try
        {
            var json = JsonSerializer.Serialize(exportDoc, SimpleSshJsonContext.Default.ConnectionExportDocument);
            var suggestedBaseName = SanitizeFileName(
                string.IsNullOrWhiteSpace(exportProfile.Name) ? exportProfile.Host : exportProfile.Name,
                "connection");
            var filters = new FilePickerFilter[]
            {
                new("JSON Files", ["*.json"]),
                new("All Files", ["*"])
            };

            var savedPath = await _filePicker.SaveTextFileAsync(
                "Export SSH Connection",
                $"{suggestedBaseName}.json",
                "json",
                json,
                filters);

            if (!string.IsNullOrWhiteSpace(savedPath))
            {
                StatusMessage = $"Exported connection to {savedPath}";
            }
        }
        catch (Exception ex)
        {
            ErrorMessage = $"Failed to export connection: {ex.Message}";
        }
    }

    private static string SanitizeFileName(string? name, string fallback)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string((name ?? string.Empty).Trim().Select(c => invalid.Contains(c) ? '_' : c).ToArray());
        return string.IsNullOrWhiteSpace(cleaned) ? fallback : cleaned;
    }

    [RelayCommand]
    private async Task DeleteAsync()
    {
        if (_editingOriginal is not null)
        {
            await _mainViewModel.DeleteProfileAndForwardsAsync(_editingOriginal);
        }

        if (_closeTabCallback is not null)
        {
            _closeTabCallback();
        }
        else
        {
            _mainViewModel.GoBack();
        }
    }

    [RelayCommand]
    private void GoBack()
    {
        if (_closeTabCallback is not null)
        {
            _closeTabCallback();
        }
        else
        {
            _mainViewModel.GoBack();
        }
    }

    public void ApplyDiscoveredHostKey(Guid profileId, string fingerprint)
    {
        if (IsExistingProfile && _profileId == profileId && string.IsNullOrWhiteSpace(ExpectedHostKeyFingerprint))
        {
            ExpectedHostKeyFingerprint = fingerprint;
        }
    }

    private SshConnectionProfile? BuildValidatedProfile()
    {
        ErrorMessage = string.Empty;
        StatusMessage = string.Empty;

        var input = new ProfileValidator.ProfileInput(
            _profileId,
            Name,
            Host,
            Port,
            Username,
            UsePasswordAuth,
            SavedPassword,
            UsePrivateKey,
            SelectedPrivateKey?.Id,
            _legacyPrivateKeyPath,
            _legacyPassphrase,
            UseKeyboardInteractive,
            UseTotp,
            TotpSecret,
            TimeoutSeconds,
            ChannelCloseTimeoutSeconds,
            KeepAliveIntervalSeconds,
            RetryAttempts,
            MaxSessions,
            EncodingName,
            ProxyType,
            ProxyHost,
            ProxyPort,
            ProxyUsername,
            ProxyPassword,
            TerminalName,
            Columns,
            Rows,
            TerminalWidthPixels,
            TerminalHeightPixels,
            ShellBufferSize,
            EncryptionItems.Where(i => i.IsSelected).Select(i => i.Name).ToList(),
            KeyExchangeItems.Where(i => i.IsSelected).Select(i => i.Name).ToList(),
            HostKeyItems.Where(i => i.IsSelected).Select(i => i.Name).ToList(),
            HmacItems.Where(i => i.IsSelected).Select(i => i.Name).ToList(),
            EnableCompression,
            TrustAllHostKeys,
            ExpectedHostKeyFingerprint,
            _portForwards,
            _lastConnected,
            SelectedJumpHostProfile?.Id,
            AllowOsc52Write,
            AllowOsc52Read,
            EnableDynamicTitle,
            EnableSynchronizedOutput,
            EnableFocusReporting,
            EnableKittyKeyboard,
            EnableHyperlinks,
            EnableBellAndNotifications,
            EnablePtyUtf8Mode,
            EnableTcpKeepAlive,
            EnableActiveConnectionProbe);

        var (profile, error) = ProfileValidator.ValidateAndBuildProfile(input);
        if (profile is null)
        {
            ErrorMessage = error;
        }
        return profile;
    }
}
