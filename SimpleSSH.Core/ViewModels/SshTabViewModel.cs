using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SimpleSSH.Core.Abstractions;
using SimpleSSH.Core.Models;
using SimpleSSH.Core.Security;
using SimpleSSH.Core.Services;
using SimpleSSH.Core.Terminal;

namespace SimpleSSH.Core.ViewModels;

/// <summary>
/// Represents a single tabbed workspace item: either an interactive SSH terminal session or a dual-pane SFTP browser.
/// </summary>
public partial class SshTabViewModel : ObservableObject, IDisposable
{
    private readonly SshConnectionManager _connectionManager;
    private readonly IUiDispatcher _uiDispatcher;
    private readonly ObservableCollection<ManagedSshKey> _availableKeys;
    private readonly Action? _openKeyManagerAction;
    private readonly Func<string, string, Task<bool>>? _verifyRevealSecretsAsync;
    private readonly IClipboardService? _clipboardService;
    private readonly SshTerminalSession? _session;
    private readonly LocalTerminalSession? _localSession;
    private readonly string _localShellCommand = string.Empty;
    private readonly string _localShellArguments = string.Empty;
    private SshConnectionProfile _profileSnapshot;
    private Guid? _sourceProfileId;
    private string _baseTitle = string.Empty;
    private TaskCompletionSource<string?>? _pendingAuthPromptTcs;
    private Timer? _notificationTimer;
    private CancellationTokenSource? _quickExecCts;
    private List<TerminalSearchMatch> _terminalSearchMatches = [];

    public SshTabViewModel(
        SshConnectionManager connectionManager,
        IUiDispatcher uiDispatcher,
        ObservableCollection<ManagedSshKey> availableKeys,
        Action? openKeyManagerAction = null,
        AppSettings? defaults = null,
        Func<string, string, Task<bool>>? verifyRevealSecretsAsync = null,
        IClipboardService? clipboardService = null)
        : this(connectionManager, uiDispatcher, availableKeys, openKeyManagerAction, defaults, sftpSession: null, localSession: null, localShellCommand: string.Empty, localShellArguments: string.Empty, title: "New Connection", verifyRevealSecretsAsync: verifyRevealSecretsAsync, clipboardService: clipboardService)
    {
    }

    private SshTabViewModel(
        SshConnectionManager connectionManager,
        IUiDispatcher uiDispatcher,
        ObservableCollection<ManagedSshKey> availableKeys,
        Action? openKeyManagerAction,
        AppSettings? defaults,
        SftpSessionViewModel? sftpSession,
        LocalTerminalSession? localSession,
        string localShellCommand,
        string localShellArguments,
        string title,
        bool isPortForwardsTab = false,
        Func<string, string, Task<bool>>? verifyRevealSecretsAsync = null,
        EditProfileViewModel? editProfileSession = null,
        IClipboardService? clipboardService = null)
    {
        _connectionManager = connectionManager;
        _uiDispatcher = uiDispatcher;
        _availableKeys = availableKeys;
        _openKeyManagerAction = openKeyManagerAction;
        _verifyRevealSecretsAsync = verifyRevealSecretsAsync;
        _clipboardService = clipboardService;
        SftpSession = sftpSession;
        IsSftpTab = sftpSession is not null;
        _localSession = localSession;
        IsLocalShellTab = localSession is not null;
        IsPortForwardsTab = isPortForwardsTab;
        EditProfileSession = editProfileSession;
        IsEditProfileTab = editProfileSession is not null;
        _localShellCommand = localShellCommand;
        _localShellArguments = localShellArguments;

        Id = Guid.NewGuid();

        var settings = defaults ?? new AppSettings();
        _profileSnapshot = new SshConnectionProfile
        {
            TimeoutSeconds = settings.DefaultTimeoutSeconds,
            KeepAliveIntervalSeconds = settings.DefaultKeepAliveSeconds,
            Columns = settings.DefaultColumns,
            Rows = settings.DefaultRows,
            AllowOsc52Write = settings.Osc52WriteEnabled,
            AllowOsc52Read = settings.Osc52ReadEnabled,
            EnableDynamicTitle = settings.DynamicTabTitlesEnabled,
            EnableSynchronizedOutput = settings.SynchronizedOutputEnabled,
            EnableFocusReporting = settings.FocusReportingEnabled,
            EnableKittyKeyboard = settings.KittyKeyboardProtocolEnabled,
            EnableHyperlinks = settings.Osc8HyperlinksEnabled,
            EnableBellAndNotifications = settings.TerminalBellAndNotificationsEnabled,
            EnablePtyUtf8Mode = settings.ExplicitPtyUtf8Mode,
            EnableTcpKeepAlive = settings.TcpKeepAliveEnabled,
            EnableActiveConnectionProbe = settings.ActiveConnectionProbeEnabled
        };

        if (IsLocalShellTab && _localSession is not null)
        {
            _localSession.OutputUpdated += OnSessionOutputUpdated;
            _localSession.StateChanged += OnSessionStateChanged;
            _localSession.BannerChanged += OnSessionBannerChanged;
            _localSession.UpdateTerminalOptions(settings.ToTerminalFeatureOptions());
            SubscribeBufferEvents(_localSession.Buffer);
        }
        else if (!IsSftpTab && !IsPortForwardsTab && !IsEditProfileTab)
        {
            _session = new SshTerminalSession(connectionManager, Id);
            _session.OutputUpdated += OnSessionOutputUpdated;
            _session.StateChanged += OnSessionStateChanged;
            _session.BannerChanged += OnSessionBannerChanged;
            _session.PasswordPromptStateChanged += OnSessionPasswordPromptStateChanged;
            _session.UpdateTerminalOptions(settings.ToTerminalFeatureOptions());
            SubscribeBufferEvents(_session.Buffer);
        }

        _baseTitle = title;
        Title = title;
        State = SessionState.Disconnected;
        StatusText = "Ready";
        StatusColor = "#8A8A8A";
        QuickCommandInput = string.Empty;
        Host = string.Empty;
        Port = 22;
        Username = string.Empty;
        Password = string.Empty;
        UsePasswordAuth = true;
        UsePrivateKey = false;
        SelectedPrivateKey = null;
        UseTotp = false;
        TotpSecret = string.Empty;
        IsTotpSecretHidden = true;
        IsAuthPromptVisible = false;
        AuthPromptTitle = string.Empty;
        AuthPromptInstruction = string.Empty;
        AuthPromptLabel = string.Empty;
        AuthPromptPlaceholder = string.Empty;
        AuthPromptSubmitText = "Submit";
        IsAuthPromptSecret = false;
        AuthPromptInput = string.Empty;
        ErrorMessage = string.Empty;
        ServerBanner = "SSH-2.0";
        UpdateStatusAppearance();
    }

    public static SshTabViewModel CreateSftpTab(
        SshConnectionManager connectionManager,
        IUiDispatcher uiDispatcher,
        IConfirmationPrompter confirmationPrompter,
        ObservableCollection<ManagedSshKey> availableKeys,
        SshConnectionProfile sourceProfile,
        string sourceTitle,
        string? cachedPassword,
        Action<SshTabViewModel>? closeTabCallback = null,
        Func<AppSettings>? settingsProvider = null,
        IInteractiveAuthPrompter? authPrompter = null)
    {
        SshTabViewModel? wrapper = null;
        var sftpVm = new SftpSessionViewModel(
            connectionManager,
            uiDispatcher,
            confirmationPrompter,
            sourceProfile,
            cachedPassword,
            (state, err) => wrapper?.HandleSftpStateChanged(state, err),
            closeTabCallback is null ? null : () =>
            {
                if (wrapper is not null)
                {
                    closeTabCallback(wrapper);
                }
            },
            settingsProvider,
            authPrompter);

        wrapper = new SshTabViewModel(
            connectionManager,
            uiDispatcher,
            availableKeys,
            openKeyManagerAction: null,
            defaults: null,
            sftpSession: sftpVm,
            localSession: null,
            localShellCommand: string.Empty,
            localShellArguments: string.Empty,
            title: $"SFTP: {sourceTitle}");

        wrapper.ApplyProfile(sourceProfile);
        return wrapper;
    }

    public static SshTabViewModel CreateLocalShellTab(
        SshConnectionManager connectionManager,
        IUiDispatcher uiDispatcher,
        ObservableCollection<ManagedSshKey> availableKeys,
        AppSettings settings,
        IClipboardService? clipboardService = null)
    {
        var shellCommand = string.IsNullOrWhiteSpace(settings.LocalShellCommand)
            ? LocalShellDefaults.GetDefaultShellCommand()
            : settings.LocalShellCommand.Trim();
        var shellArgs = settings.LocalShellArguments?.Trim() ?? string.Empty;
        var displayName = LocalShellDefaults.GetShellDisplayName(shellCommand);
        var localSession = new LocalTerminalSession();

        var tab = new SshTabViewModel(
            connectionManager,
            uiDispatcher,
            availableKeys,
            openKeyManagerAction: null,
            defaults: settings,
            sftpSession: null,
            localSession: localSession,
            localShellCommand: shellCommand,
            localShellArguments: shellArgs,
            title: $"Local: {displayName}",
            clipboardService: clipboardService)
        {
            ShowTerminalView = true,
            ServerBanner = "Local PTY"
        };

        return tab;
    }

    public static SshTabViewModel CreatePortForwardsTab(
        SshConnectionManager connectionManager,
        IUiDispatcher uiDispatcher,
        ObservableCollection<ManagedSshKey> availableKeys)
    {
        var tab = new SshTabViewModel(
            connectionManager,
            uiDispatcher,
            availableKeys,
            openKeyManagerAction: null,
            defaults: null,
            sftpSession: null,
            localSession: null,
            localShellCommand: string.Empty,
            localShellArguments: string.Empty,
            title: "Port Forwards",
            isPortForwardsTab: true);

        tab.StatusColor = "#6CCB5F";
        return tab;
    }

    public static SshTabViewModel CreateEditProfileTab(
        SshConnectionManager connectionManager,
        IUiDispatcher uiDispatcher,
        ObservableCollection<ManagedSshKey> availableKeys,
        EditProfileViewModel editProfileSession,
        SshConnectionProfile profile)
    {
        var label = string.IsNullOrWhiteSpace(profile.Name)
            ? profile.DisplayEndpoint
            : profile.Name;

        var tab = new SshTabViewModel(
            connectionManager,
            uiDispatcher,
            availableKeys,
            openKeyManagerAction: null,
            defaults: null,
            sftpSession: null,
            localSession: null,
            localShellCommand: string.Empty,
            localShellArguments: string.Empty,
            title: $"Edit: {label}",
            isPortForwardsTab: false,
            verifyRevealSecretsAsync: null,
            editProfileSession: editProfileSession)
        {
            SourceProfileId = profile.Id
        };

        tab.StatusColor = "#A3C9FF";
        return tab;
    }

    public Guid Id { get; }

    public Guid? SourceProfileId
    {
        get => _sourceProfileId;
        set
        {
            if (SetProperty(ref _sourceProfileId, value))
            {
                OnPropertyChanged(nameof(ShowSaveConnectionButton));
                OnPropertyChanged(nameof(ShowEditProfileButton));
                OnPropertyChanged(nameof(CanOpenAdvancedEdit));
                OnPropertyChanged(nameof(WorkbenchHeaderTitle));
            }
        }
    }

    public bool IsSftpTab { get; }

    public bool IsLocalShellTab { get; }

    public bool IsPortForwardsTab { get; }

    public bool IsEditProfileTab { get; }

    public SftpSessionViewModel? SftpSession { get; }

    public EditProfileViewModel? EditProfileSession { get; }

    public ObservableCollection<ManagedSshKey> AvailableKeys => _availableKeys;

    public bool HasAvailableKeys => _availableKeys.Count > 0;

    public TerminalBuffer Buffer => _localSession?.Buffer ?? _session?.Buffer ?? new TerminalBuffer();

    public string? ActiveConnectionKey => _session?.ActiveConnectionKey;

    public string? CachedSessionPassword => _session?.GetSessionPassword() ?? (string.IsNullOrEmpty(Password) ? null : Password);

    public int ScrollOffset
    {
        get => _localSession?.ScrollOffset ?? _session?.ScrollOffset ?? 0;
        set
        {
            if (_localSession is not null)
            {
                _localSession.ScrollOffset = value;
            }
            else if (_session is not null)
            {
                _session.ScrollOffset = value;
            }
        }
    }

    /// <summary>
    /// Raised whenever terminal grid contents change; may invoke from a background SSH reader thread.
    /// </summary>
    public event EventHandler? TerminalOutputUpdated;

    public event EventHandler? ConnectionStateChanged;

    public event EventHandler? AuthPromptShown;

    public event EventHandler? FocusTerminalRequested;

    public event EventHandler? SearchStateChanged;

    public event EventHandler? SearchBoxFocusRequested;

    public event EventHandler? QuickExecFocusRequested;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(WorkbenchHeaderTitle))]
    public partial string Title { get; set; }

    [ObservableProperty]
    public partial bool IsSelected { get; set; }

    partial void OnIsSelectedChanged(bool value)
    {
        if (value && HasUnreadBell)
        {
            HasUnreadBell = false;
        }
    }

    [ObservableProperty]
    public partial bool HasUnreadBell { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasTerminalProgress))]
    [NotifyPropertyChangedFor(nameof(IsTerminalProgressIndeterminate))]
    [NotifyPropertyChangedFor(nameof(IsTerminalProgressError))]
    [NotifyPropertyChangedFor(nameof(TerminalProgressColor))]
    public partial TerminalProgressKind TerminalProgressKind { get; set; } = TerminalProgressKind.Hidden;

    [ObservableProperty]
    public partial int TerminalProgressPercent { get; set; }

    public bool HasTerminalProgress => TerminalProgressKind != TerminalProgressKind.Hidden;

    public bool IsTerminalProgressIndeterminate => TerminalProgressKind == TerminalProgressKind.Indeterminate;

    public bool IsTerminalProgressError => TerminalProgressKind == TerminalProgressKind.Error;

    public string TerminalProgressColor => TerminalProgressKind switch
    {
        TerminalProgressKind.Error => "#FF6B6B",
        TerminalProgressKind.Paused => "#FCE100",
        _ => "#4CC2FF"
    };

    [ObservableProperty]
    public partial bool IsNotificationBannerVisible { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNotificationTitle))]
    public partial string NotificationTitle { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string NotificationBody { get; set; } = string.Empty;

    public bool HasNotificationTitle => !string.IsNullOrWhiteSpace(NotificationTitle);

    // Inline terminal search (Ctrl+Shift+F)
    [ObservableProperty]
    public partial bool IsTerminalSearchVisible { get; set; }

    [ObservableProperty]
    public partial string TerminalSearchQuery { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool TerminalSearchCaseSensitive { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TerminalSearchMatchSummary))]
    public partial int CurrentSearchMatchIndex { get; set; } = -1;

    public IReadOnlyList<TerminalSearchMatch> TerminalSearchMatches => _terminalSearchMatches;

    public bool HasSearchMatches => _terminalSearchMatches.Count > 0;

    public string TerminalSearchMatchSummary
    {
        get
        {
            if (string.IsNullOrEmpty(TerminalSearchQuery))
            {
                return string.Empty;
            }
            return _terminalSearchMatches.Count == 0
                ? "0/0"
                : $"{CurrentSearchMatchIndex + 1}/{_terminalSearchMatches.Count}";
        }
    }

    partial void OnTerminalSearchQueryChanged(string value)
    {
        RunTerminalSearch(jumpToMatch: true);
    }

    partial void OnTerminalSearchCaseSensitiveChanged(bool value)
    {
        RunTerminalSearch(jumpToMatch: true);
    }

    // Inline quick remote command runner (SshClient.CreateCommand)
    [ObservableProperty]
    public partial bool IsQuickExecVisible { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanRunQuickExec))]
    public partial string QuickExecCommandText { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanRunQuickExec))]
    public partial bool IsQuickExecRunning { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasQuickExecOutput))]
    public partial string QuickExecOutput { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string QuickExecExitSummary { get; set; } = string.Empty;

    public bool HasQuickExecOutput => !string.IsNullOrEmpty(QuickExecOutput);

    public bool ShowQuickExecButton => !IsSftpTab && !IsLocalShellTab && !IsPortForwardsTab && !IsEditProfileTab && IsConnected;

    public bool CanRunQuickExec => ShowQuickExecButton && !IsQuickExecRunning && !string.IsNullOrWhiteSpace(QuickExecCommandText);

    [ObservableProperty]
    public partial bool IsDragging { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsConnecting))]
    [NotifyPropertyChangedFor(nameof(IsConnected))]
    [NotifyPropertyChangedFor(nameof(CanConnect))]
    [NotifyPropertyChangedFor(nameof(ShowFillPasswordButton))]
    [NotifyPropertyChangedFor(nameof(ShowSftpToolbarButton))]
    [NotifyPropertyChangedFor(nameof(ShowQuickExecButton))]
    [NotifyPropertyChangedFor(nameof(CanRunQuickExec))]
    [NotifyPropertyChangedFor(nameof(ShowSaveConnectionButton))]
    [NotifyPropertyChangedFor(nameof(TerminalStatusSummary))]
    public partial SessionState State { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TerminalStatusSummary))]
    public partial string StatusText { get; set; }

    [ObservableProperty]
    public partial string StatusColor { get; set; }

    [ObservableProperty]
    public partial string QuickCommandInput { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EndpointLabel))]
    [NotifyPropertyChangedFor(nameof(SshCommandPreview))]
    public partial string Host { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EndpointLabel))]
    [NotifyPropertyChangedFor(nameof(SshCommandPreview))]
    public partial int Port { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EndpointLabel))]
    [NotifyPropertyChangedFor(nameof(SshCommandPreview))]
    public partial string Username { get; set; }

    [ObservableProperty]
    public partial string Password { get; set; }

    [ObservableProperty]
    public partial bool UsePasswordAuth { get; set; }

    [ObservableProperty]
    public partial bool UsePrivateKey { get; set; }

    [ObservableProperty]
    public partial ManagedSshKey? SelectedPrivateKey { get; set; }

    [ObservableProperty]
    public partial bool UseTotp { get; set; }

    [ObservableProperty]
    public partial string TotpSecret { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TotpSecretToggleText))]
    public partial bool IsTotpSecretHidden { get; set; }

    [ObservableProperty]
    public partial bool IsAuthPromptVisible { get; set; }

    [ObservableProperty]
    public partial string AuthPromptTitle { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasAuthPromptInstruction))]
    public partial string AuthPromptInstruction { get; set; }

    [ObservableProperty]
    public partial string AuthPromptLabel { get; set; }

    [ObservableProperty]
    public partial string AuthPromptPlaceholder { get; set; }

    [ObservableProperty]
    public partial string AuthPromptSubmitText { get; set; }

    [ObservableProperty]
    public partial bool IsAuthPromptSecret { get; set; }

    [ObservableProperty]
    public partial string AuthPromptInput { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError))]
    public partial string ErrorMessage { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsConnectionFormVisible))]
    [NotifyPropertyChangedFor(nameof(IsTerminalViewVisible))]
    public partial bool ShowTerminalView { get; set; }

    [ObservableProperty]
    public partial string ServerBanner { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TerminalDimensionsText))]
    [NotifyPropertyChangedFor(nameof(TerminalEncodingAndDimensions))]
    [NotifyPropertyChangedFor(nameof(TerminalStatusSummary))]
    public partial int TerminalCols { get; set; } = 120;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TerminalDimensionsText))]
    [NotifyPropertyChangedFor(nameof(TerminalEncodingAndDimensions))]
    [NotifyPropertyChangedFor(nameof(TerminalStatusSummary))]
    public partial int TerminalRows { get; set; } = 40;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasActiveForwardsForSession))]
    public partial string ActiveForwardsSummary { get; set; } = string.Empty;

    public bool HasActiveForwardsForSession => !string.IsNullOrWhiteSpace(ActiveForwardsSummary);

    public string TerminalDimensionsText => $"{TerminalCols}×{TerminalRows}";

    public string EncodingDisplay => string.IsNullOrWhiteSpace(_profileSnapshot.EncodingName)
        ? "UTF-8"
        : _profileSnapshot.EncodingName.Trim().ToUpperInvariant();

    public string TerminalEncodingAndDimensions => $"{EncodingDisplay} • {TerminalDimensionsText}";

    public string TerminalStatusSummary => $"{EncodingDisplay} • {TerminalDimensionsText} • {StatusText}";

    public string WorkbenchHeaderTitle => SourceProfileId is not null && !string.IsNullOrWhiteSpace(Title)
        ? Title
        : "New Connection";

    public string SshCommandPreview
    {
        get
        {
            var host = Host?.Trim();
            if (string.IsNullOrWhiteSpace(host))
            {
                return "Enter host & username or paste an ssh command below";
            }

            var user = Username?.Trim();
            var target = string.IsNullOrWhiteSpace(user) ? host : $"{user}@{host}";
            var effectivePort = Port is > 0 and <= 65535 ? Port : 22;
            return $"ssh {target} -p {effectivePort}";
        }
    }

    public bool CanOpenAdvancedEdit => SourceProfileId is not null;

    public string GetPlainText() => _localSession?.GetPlainText() ?? _session?.GetPlainText() ?? string.Empty;

    public bool IsConnectionFormVisible => !IsSftpTab && !IsLocalShellTab && !IsPortForwardsTab && !IsEditProfileTab && !ShowTerminalView;

    public bool IsTerminalViewVisible => !IsSftpTab && !IsPortForwardsTab && !IsEditProfileTab && (IsLocalShellTab || ShowTerminalView);

    public bool IsSftpViewVisible => IsSftpTab;

    public bool IsPortForwardsViewVisible => IsPortForwardsTab;

    public bool IsEditProfileViewVisible => IsEditProfileTab;

    public bool ShowFillPasswordButton =>
        !IsSftpTab && !IsLocalShellTab && !IsPortForwardsTab && !IsEditProfileTab && (_session?.IsPasswordPromptDetected ?? false) && (_session?.HasSessionPassword ?? false);

    public bool ShowSftpToolbarButton => !IsSftpTab && !IsLocalShellTab && !IsPortForwardsTab && !IsEditProfileTab && IsConnected;

    public bool ShowEditProfileButton => !IsSftpTab && !IsLocalShellTab && !IsPortForwardsTab && !IsEditProfileTab && SourceProfileId is not null;

    public bool ShowSaveConnectionButton => !IsSftpTab && !IsLocalShellTab && !IsPortForwardsTab && !IsEditProfileTab && IsConnected && SourceProfileId is null;

    public bool HasAuthPromptInstruction => !string.IsNullOrWhiteSpace(AuthPromptInstruction);

    public string TotpSecretToggleText => IsTotpSecretHidden ? "Show" : "Hide";

    public bool HasError => !string.IsNullOrWhiteSpace(ErrorMessage);

    public bool IsConnecting => State == SessionState.Connecting;

    public bool IsConnected => State == SessionState.Connected;

    public bool CanConnect => State != SessionState.Connecting;

    public string EndpointLabel => IsLocalShellTab
        ? (string.IsNullOrWhiteSpace(_localShellArguments) ? _localShellCommand : $"{_localShellCommand} {_localShellArguments}")
        : string.IsNullOrWhiteSpace(Host)
            ? "Not connected"
            : string.IsNullOrWhiteSpace(Username)
                ? $"{Host}:{Port}"
                : $"{Username}@{Host}:{Port}";

    public void RefreshAvailableKeysSelection()
    {
        OnPropertyChanged(nameof(HasAvailableKeys));
        var targetId = SelectedPrivateKey?.Id ?? _profileSnapshot.PrivateKeyId;
        if (targetId is { } id)
        {
            SelectedPrivateKey = _availableKeys.FirstOrDefault(k => k.Id == id);
        }
        else
        {
            SelectedPrivateKey = null;
        }
    }

    public void ApplyProfile(SshConnectionProfile profile)
    {
        SourceProfileId = profile.Id;
        _profileSnapshot = profile.Clone();

        Host = profile.Host;
        Port = profile.Port is > 0 and <= 65535 ? profile.Port : 22;
        Username = profile.Username;
        UsePasswordAuth = profile.UsePasswordAuth;
        Password = profile.SavedPassword;
        UsePrivateKey = profile.UsePrivateKey;
        SelectedPrivateKey = profile.PrivateKeyId is { } keyId
            ? _availableKeys.FirstOrDefault(k => k.Id == keyId)
            : null;
        UseTotp = profile.UseTotp;
        TotpSecret = profile.TotpSecret;
        IsTotpSecretHidden = true;
        QuickCommandInput = string.IsNullOrWhiteSpace(Username)
            ? Host
            : Port == 22
                ? $"{Username}@{Host}"
                : $"ssh {Username}@{Host} -p {Port}";
        ErrorMessage = string.Empty;

        if (!IsConnected && !IsSftpTab)
        {
            var nextTitle = !string.IsNullOrWhiteSpace(profile.Name)
                ? profile.Name
                : !string.IsNullOrWhiteSpace(Username) && !string.IsNullOrWhiteSpace(Host)
                    ? $"{Username}@{Host}"
                    : "New Connection";
            _baseTitle = nextTitle;
            Title = nextTitle;
        }

        _session?.UpdateTerminalOptions(profile.ToTerminalFeatureOptions());

        OnPropertyChanged(nameof(EncodingDisplay));
        OnPropertyChanged(nameof(TerminalEncodingAndDimensions));
        OnPropertyChanged(nameof(TerminalStatusSummary));
        OnPropertyChanged(nameof(WorkbenchHeaderTitle));
        OnPropertyChanged(nameof(CanOpenAdvancedEdit));
    }

    public SshConnectionProfile ToProfile(string? profileName = null)
    {
        var cloned = _profileSnapshot.Clone();
        cloned.Id = SourceProfileId ?? cloned.Id;
        cloned.Name = string.IsNullOrWhiteSpace(profileName)
            ? (!string.IsNullOrWhiteSpace(cloned.Name)
                ? cloned.Name
                : !string.IsNullOrWhiteSpace(Username) && !string.IsNullOrWhiteSpace(Host)
                    ? $"{Username}@{Host}"
                    : Host)
            : profileName.Trim();
        cloned.Host = Host.Trim();
        cloned.Port = Port is > 0 and <= 65535 ? Port : 22;
        cloned.Username = Username.Trim();
        cloned.UsePasswordAuth = UsePasswordAuth;
        cloned.SavedPassword = Password;
        cloned.UsePrivateKey = UsePrivateKey;
        cloned.PrivateKeyId = SelectedPrivateKey?.Id;
        cloned.UseTotp = UseTotp;
        cloned.TotpSecret = TotpSecret.Trim();
        return cloned;
    }

    public void ApplyKeepAliveDefault(int previousDefaultSeconds, int newDefaultSeconds)
    {
        if (_profileSnapshot.KeepAliveIntervalSeconds == previousDefaultSeconds)
        {
            _profileSnapshot.KeepAliveIntervalSeconds = SshConnectionManager.NormalizeKeepAliveSeconds(newDefaultSeconds);
        }
    }

    public void UpdateKeepAliveForProfile(Guid profileId, int keepAliveSeconds)
    {
        if (SourceProfileId == profileId)
        {
            _profileSnapshot.KeepAliveIntervalSeconds = SshConnectionManager.NormalizeKeepAliveSeconds(keepAliveSeconds);
        }
    }

    public void UpdateTerminalOptionsForProfile(SshConnectionProfile profile)
    {
        if (SourceProfileId != profile.Id)
        {
            return;
        }

        _profileSnapshot.JumpHostProfileId = profile.JumpHostProfileId;
        _profileSnapshot.AllowOsc52Write = profile.AllowOsc52Write;
        _profileSnapshot.AllowOsc52Read = profile.AllowOsc52Read;
        _profileSnapshot.EnableDynamicTitle = profile.EnableDynamicTitle;
        _profileSnapshot.EnableSynchronizedOutput = profile.EnableSynchronizedOutput;
        _profileSnapshot.EnableFocusReporting = profile.EnableFocusReporting;
        _profileSnapshot.EnableKittyKeyboard = profile.EnableKittyKeyboard;
        _profileSnapshot.EnableHyperlinks = profile.EnableHyperlinks;
        _profileSnapshot.EnableBellAndNotifications = profile.EnableBellAndNotifications;
        _profileSnapshot.EnablePtyUtf8Mode = profile.EnablePtyUtf8Mode;
        _profileSnapshot.EnableTcpKeepAlive = profile.EnableTcpKeepAlive;
        _profileSnapshot.EnableActiveConnectionProbe = profile.EnableActiveConnectionProbe;
        _session?.UpdateTerminalOptions(profile.ToTerminalFeatureOptions());
    }

    public void ResizeTerminal(uint cols, uint rows, uint widthPx, uint heightPx)
    {
        if (IsLocalShellTab)
        {
            _localSession?.Resize(cols, rows, widthPx, heightPx);
        }
        else
        {
            _session?.Resize(cols, rows, widthPx, heightPx);
        }

        if (TerminalCols != (int)cols || TerminalRows != (int)rows)
        {
            void UpdateDims()
            {
                TerminalCols = (int)cols;
                TerminalRows = (int)rows;
            }

            if (_uiDispatcher.CheckAccess())
            {
                UpdateDims();
            }
            else
            {
                _uiDispatcher.Post(UpdateDims);
            }
        }
    }

    public void UpdateActiveForwardsSummary(int activeCount, string? firstForwardDescription = null)
    {
        var next = activeCount switch
        {
            <= 0 => string.Empty,
            1 => "1 active port forward",
            _ => $"{activeCount} active port forwards"
        };

        void Apply() => ActiveForwardsSummary = next;
        if (_uiDispatcher.CheckAccess())
        {
            Apply();
        }
        else
        {
            _uiDispatcher.Post(Apply);
        }
    }

    public void SendRawInput(string text)
    {
        if (IsLocalShellTab)
        {
            _localSession?.SendRawInput(text);
        }
        else
        {
            _session?.SendRawInput(text);
        }
    }

    public void SendPaste(string text)
    {
        if (IsLocalShellTab)
        {
            _localSession?.SendPaste(text);
        }
        else
        {
            _session?.SendPaste(text);
        }
    }

    public void ScrollBy(int deltaLines)
    {
        if (IsLocalShellTab)
        {
            _localSession?.ScrollBy(deltaLines);
        }
        else
        {
            _session?.ScrollBy(deltaLines);
        }
    }

    [RelayCommand]
    private void ParseQuickCommand()
    {
        if (SshConnectionProfile.TryParseQuickConnect(QuickCommandInput, out var parsedHost, out var parsedPort, out var parsedUser))
        {
            var effectiveUser = string.IsNullOrWhiteSpace(parsedUser) ? Username : parsedUser;
            if (SourceProfileId is not null &&
                (!string.Equals(parsedHost, _profileSnapshot.Host, StringComparison.OrdinalIgnoreCase) ||
                 parsedPort != _profileSnapshot.Port ||
                 !string.Equals(effectiveUser, _profileSnapshot.Username, StringComparison.Ordinal)))
            {
                SourceProfileId = null;
            }

            Host = parsedHost;
            Port = parsedPort;
            if (!string.IsNullOrWhiteSpace(parsedUser))
            {
                Username = parsedUser;
            }
            ErrorMessage = string.Empty;
        }
    }

    public void MarkAsSavedProfile(SshConnectionProfile savedProfile)
    {
        SourceProfileId = savedProfile.Id;
        _profileSnapshot = savedProfile.Clone();
        if (!string.IsNullOrWhiteSpace(savedProfile.Name))
        {
            Title = savedProfile.Name;
        }
        OnPropertyChanged(nameof(ShowSaveConnectionButton));
        OnPropertyChanged(nameof(ShowEditProfileButton));
    }

    public void RecordDiscoveredHostKey(string host, int port, string username, string fingerprint)
    {
        if (IsSftpTab || string.IsNullOrWhiteSpace(fingerprint))
        {
            return;
        }

        if (string.Equals(Host.Trim(), host.Trim(), StringComparison.OrdinalIgnoreCase) &&
            Port == (port is > 0 and <= 65535 ? port : 22) &&
            string.Equals(Username.Trim(), username.Trim(), StringComparison.Ordinal) &&
            string.IsNullOrWhiteSpace(_profileSnapshot.ExpectedHostKeyFingerprint))
        {
            _profileSnapshot.ExpectedHostKeyFingerprint = fingerprint;
        }
    }

    [RelayCommand]
    private void TogglePasswordAuth()
    {
        UsePasswordAuth = !UsePasswordAuth;
        ErrorMessage = string.Empty;
    }

    [RelayCommand]
    private void TogglePrivateKeyAuth()
    {
        UsePrivateKey = !UsePrivateKey;
        if (UsePrivateKey && SelectedPrivateKey is null && _availableKeys.Count > 0)
        {
            SelectedPrivateKey = _availableKeys[0];
        }
        ErrorMessage = string.Empty;
    }

    [RelayCommand]
    private void ToggleTotpAuth()
    {
        UseTotp = !UseTotp;
        ErrorMessage = string.Empty;
    }

    [RelayCommand]
    private async Task ToggleTotpSecretVisibilityAsync()
    {
        if (!IsTotpSecretHidden)
        {
            IsTotpSecretHidden = true;
            return;
        }

        if (_verifyRevealSecretsAsync is not null)
        {
            var verified = await _verifyRevealSecretsAsync(
                "Verify Encryption Passphrase",
                "Enter your profile storage encryption passphrase to reveal the TOTP key.");
            if (!verified)
            {
                return;
            }
        }

        IsTotpSecretHidden = false;
    }

    [RelayCommand]
    private void ManageKeys()
    {
        _openKeyManagerAction?.Invoke();
    }

    [RelayCommand]
    private void FillSessionPassword()
    {
        if (_session is null)
        {
            return;
        }

        if (_session.FillSessionPassword())
        {
            OnPropertyChanged(nameof(ShowFillPasswordButton));
            FocusTerminalRequested?.Invoke(this, EventArgs.Empty);
        }
    }

    [RelayCommand]
    private async Task ConnectAsync()
    {
        if (IsSftpTab || State == SessionState.Connecting)
        {
            return;
        }

        if (IsLocalShellTab && _localSession is not null)
        {
            ErrorMessage = string.Empty;
            ShowTerminalView = true;
            await _localSession.StartAsync(
                _localShellCommand,
                _localShellArguments,
                (uint)_profileSnapshot.Columns,
                (uint)_profileSnapshot.Rows);
            return;
        }

        if (_session is null)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(Host) && !string.IsNullOrWhiteSpace(QuickCommandInput))
        {
            ParseQuickCommand();
        }

        var trimmedHost = Host.Trim();
        var trimmedUser = Username.Trim();

        if (string.IsNullOrWhiteSpace(trimmedHost))
        {
            ErrorMessage = "Please enter a target host or IP address.";
            return;
        }

        if (string.IsNullOrWhiteSpace(trimmedUser))
        {
            ErrorMessage = "Please enter a username.";
            return;
        }

        if (!UsePasswordAuth && !UsePrivateKey && !UseTotp && !_profileSnapshot.UseKeyboardInteractive)
        {
            ErrorMessage = "Please enable at least one authentication method (Password, Private Key, or 2FA TOTP).";
            return;
        }

        if (UsePrivateKey && SelectedPrivateKey is null &&
            (string.IsNullOrWhiteSpace(_profileSnapshot.PrivateKeyPath) || !File.Exists(_profileSnapshot.PrivateKeyPath)))
        {
            ErrorMessage = "Please select a managed SSH key (create or import keys in Settings).";
            return;
        }

        if (UseTotp && !string.IsNullOrWhiteSpace(TotpSecret) &&
            !TotpGenerator.TryParse(TotpSecret, out _, out var totpError))
        {
            ErrorMessage = totpError;
            return;
        }

        await CancelPendingPromptAndDisconnectAsync();

        ErrorMessage = string.Empty;
        ShowTerminalView = true;
        var nextTitle = !string.IsNullOrWhiteSpace(_profileSnapshot.Name) && SourceProfileId is not null
            ? _profileSnapshot.Name
            : $"{trimmedUser}@{trimmedHost}";
        _baseTitle = nextTitle;
        Title = nextTitle;

        var effectiveProfile = ToProfile();
        await _session.ConnectAsync(effectiveProfile, PromptInlineAsync);
    }

    [RelayCommand]
    private async Task DisconnectAsync()
    {
        if (IsLocalShellTab && _localSession is not null)
        {
            var localNote = await _localSession.StopAsync();
            _localSession.AppendLine($"\n{localNote}");
            return;
        }

        if (_session is null)
        {
            return;
        }

        var note = await CancelPendingPromptAndDisconnectAsync();
        _session.AppendLine($"\n{note}");
    }

    [RelayCommand]
    private async Task ReconnectAsync()
    {
        await ConnectAsync();
    }

    [RelayCommand]
    private void ShowConnectionForm()
    {
        ShowTerminalView = false;
    }

    [RelayCommand]
    private void ShowTerminal()
    {
        ShowTerminalView = true;
    }

    [RelayCommand]
    private void ClearTerminal()
    {
        if (IsLocalShellTab)
        {
            _localSession?.Clear();
        }
        else
        {
            _session?.Clear();
        }
    }

    [RelayCommand]
    private void SubmitAuthPrompt()
    {
        var value = AuthPromptInput ?? string.Empty;
        var tcs = Interlocked.Exchange(ref _pendingAuthPromptTcs, null);
        ClearInlineAuthPrompt();
        tcs?.TrySetResult(value);
    }

    [RelayCommand]
    private void CancelAuthPrompt()
    {
        var tcs = Interlocked.Exchange(ref _pendingAuthPromptTcs, null);
        ClearInlineAuthPrompt();
        tcs?.TrySetResult(null);
    }

    [RelayCommand]
    private void DismissNotification()
    {
        _notificationTimer?.Dispose();
        _notificationTimer = null;
        IsNotificationBannerVisible = false;
        NotificationTitle = string.Empty;
        NotificationBody = string.Empty;
    }

    [RelayCommand]
    private void OpenTerminalSearch()
    {
        if (IsSftpTab || IsPortForwardsTab || IsEditProfileTab)
        {
            return;
        }

        IsTerminalSearchVisible = true;
        if (!string.IsNullOrEmpty(TerminalSearchQuery))
        {
            RunTerminalSearch(jumpToMatch: false);
        }
        SearchBoxFocusRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private void CloseTerminalSearch()
    {
        IsTerminalSearchVisible = false;
        _terminalSearchMatches = [];
        CurrentSearchMatchIndex = -1;
        OnPropertyChanged(nameof(TerminalSearchMatches));
        OnPropertyChanged(nameof(HasSearchMatches));
        OnPropertyChanged(nameof(TerminalSearchMatchSummary));
        SearchStateChanged?.Invoke(this, EventArgs.Empty);
        FocusTerminalRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private void FindNextSearchMatch()
    {
        if (_terminalSearchMatches.Count == 0)
        {
            RunTerminalSearch(jumpToMatch: true);
            return;
        }

        CurrentSearchMatchIndex = (CurrentSearchMatchIndex + 1) % _terminalSearchMatches.Count;
        ScrollToSearchMatch(_terminalSearchMatches[CurrentSearchMatchIndex]);
        OnPropertyChanged(nameof(TerminalSearchMatchSummary));
        SearchStateChanged?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private void FindPreviousSearchMatch()
    {
        if (_terminalSearchMatches.Count == 0)
        {
            RunTerminalSearch(jumpToMatch: true);
            return;
        }

        CurrentSearchMatchIndex = (CurrentSearchMatchIndex - 1 + _terminalSearchMatches.Count) % _terminalSearchMatches.Count;
        ScrollToSearchMatch(_terminalSearchMatches[CurrentSearchMatchIndex]);
        OnPropertyChanged(nameof(TerminalSearchMatchSummary));
        SearchStateChanged?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private void ToggleTerminalSearchCase()
    {
        TerminalSearchCaseSensitive = !TerminalSearchCaseSensitive;
    }

    private void RunTerminalSearch(bool jumpToMatch)
    {
        if (string.IsNullOrEmpty(TerminalSearchQuery))
        {
            _terminalSearchMatches = [];
            CurrentSearchMatchIndex = -1;
        }
        else
        {
            _terminalSearchMatches = Buffer.FindMatches(TerminalSearchQuery, TerminalSearchCaseSensitive);
            if (_terminalSearchMatches.Count == 0)
            {
                CurrentSearchMatchIndex = -1;
            }
            else if (jumpToMatch || CurrentSearchMatchIndex < 0 || CurrentSearchMatchIndex >= _terminalSearchMatches.Count)
            {
                CurrentSearchMatchIndex = _terminalSearchMatches.Count - 1;
                ScrollToSearchMatch(_terminalSearchMatches[CurrentSearchMatchIndex]);
            }
        }

        OnPropertyChanged(nameof(TerminalSearchMatches));
        OnPropertyChanged(nameof(HasSearchMatches));
        OnPropertyChanged(nameof(TerminalSearchMatchSummary));
        SearchStateChanged?.Invoke(this, EventArgs.Empty);
    }

    private void ScrollToSearchMatch(TerminalSearchMatch match)
    {
        var scrollback = Buffer.ScrollbackCount;
        var rows = Math.Max(1, Buffer.Rows);
        if (Buffer.IsAlternateScreen)
        {
            ScrollOffset = 0;
            return;
        }

        var currentFirstVirtual = scrollback - ScrollOffset;
        if (match.VirtualRow >= currentFirstVirtual && match.VirtualRow < currentFirstVirtual + rows)
        {
            return;
        }

        var targetFirstVirtual = Math.Clamp(match.VirtualRow - (rows / 2), 0, scrollback);
        ScrollOffset = Math.Clamp(scrollback - targetFirstVirtual, 0, scrollback);
        TerminalOutputUpdated?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private void ToggleQuickExec()
    {
        if (!ShowQuickExecButton)
        {
            return;
        }

        IsQuickExecVisible = !IsQuickExecVisible;
        if (IsQuickExecVisible)
        {
            QuickExecFocusRequested?.Invoke(this, EventArgs.Empty);
        }
        else
        {
            FocusTerminalRequested?.Invoke(this, EventArgs.Empty);
        }
    }

    [RelayCommand]
    private void CloseQuickExec()
    {
        _quickExecCts?.Cancel();
        IsQuickExecVisible = false;
        FocusTerminalRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private async Task RunQuickExecAsync()
    {
        var cmdText = QuickExecCommandText?.Trim();
        var connKey = ActiveConnectionKey;
        if (string.IsNullOrEmpty(cmdText) || string.IsNullOrWhiteSpace(connKey) || IsQuickExecRunning)
        {
            return;
        }

        _quickExecCts?.Cancel();
        _quickExecCts?.Dispose();
        _quickExecCts = new CancellationTokenSource(TimeSpan.FromSeconds(60));

        IsQuickExecRunning = true;
        QuickExecExitSummary = "Running...";
        QuickExecOutput = string.Empty;

        try
        {
            var result = await _connectionManager.ExecuteRemoteCommandAsync(connKey, cmdText, _quickExecCts.Token);
            var combined = result.StdOut;
            if (!string.IsNullOrEmpty(result.StdErr))
            {
                combined = string.IsNullOrEmpty(combined)
                    ? $"[stderr]\n{result.StdErr}"
                    : $"{combined}\n[stderr]\n{result.StdErr}";
            }

            QuickExecOutput = string.IsNullOrEmpty(combined) ? "(no output)" : combined.TrimEnd('\r', '\n');
            QuickExecExitSummary = $"Exit {result.ExitStatus} • {result.Duration.TotalMilliseconds:0} ms";
        }
        catch (OperationCanceledException)
        {
            QuickExecExitSummary = "Canceled";
            QuickExecOutput = "Command timed out or was canceled.";
        }
        catch (Exception ex)
        {
            QuickExecExitSummary = "Error";
            QuickExecOutput = ex.Message;
        }
        finally
        {
            IsQuickExecRunning = false;
        }
    }

    [RelayCommand]
    private async Task CopyQuickExecOutputAsync()
    {
        if (_clipboardService is not null && !string.IsNullOrEmpty(QuickExecOutput))
        {
            await _clipboardService.SetTextAsync(QuickExecOutput);
        }
    }

    public void ApplyGlobalTerminalOptions(AppSettings settings)
    {
        if (SourceProfileId is not null && !IsLocalShellTab)
        {
            return;
        }

        _profileSnapshot.AllowOsc52Write = settings.Osc52WriteEnabled;
        _profileSnapshot.AllowOsc52Read = settings.Osc52ReadEnabled;
        _profileSnapshot.EnableDynamicTitle = settings.DynamicTabTitlesEnabled;
        _profileSnapshot.EnableSynchronizedOutput = settings.SynchronizedOutputEnabled;
        _profileSnapshot.EnableFocusReporting = settings.FocusReportingEnabled;
        _profileSnapshot.EnableKittyKeyboard = settings.KittyKeyboardProtocolEnabled;
        _profileSnapshot.EnableHyperlinks = settings.Osc8HyperlinksEnabled;
        _profileSnapshot.EnableBellAndNotifications = settings.TerminalBellAndNotificationsEnabled;
        _profileSnapshot.EnablePtyUtf8Mode = settings.ExplicitPtyUtf8Mode;
        _profileSnapshot.EnableTcpKeepAlive = settings.TcpKeepAliveEnabled;
        _profileSnapshot.EnableActiveConnectionProbe = settings.ActiveConnectionProbeEnabled;

        var opts = settings.ToTerminalFeatureOptions();
        _localSession?.UpdateTerminalOptions(opts);
        _session?.UpdateTerminalOptions(opts);
    }

    public SshTabViewModel CloneConfiguration()
    {
        var copy = new SshTabViewModel(_connectionManager, _uiDispatcher, _availableKeys, _openKeyManagerAction, verifyRevealSecretsAsync: _verifyRevealSecretsAsync, clipboardService: _clipboardService);
        copy._profileSnapshot = _profileSnapshot.Clone();
        copy.SourceProfileId = SourceProfileId;
        copy.Title = string.IsNullOrWhiteSpace(Host)
            ? "New Connection"
            : string.IsNullOrWhiteSpace(Username) ? Host : $"{Username}@{Host}";
        copy.QuickCommandInput = QuickCommandInput;
        copy.Host = Host;
        copy.Port = Port;
        copy.Username = Username;
        copy.UsePasswordAuth = UsePasswordAuth;
        copy.Password = Password;
        copy.UsePrivateKey = UsePrivateKey;
        copy.SelectedPrivateKey = SelectedPrivateKey;
        copy.UseTotp = UseTotp;
        copy.TotpSecret = TotpSecret;
        return copy;
    }

    private async Task<string> CancelPendingPromptAndDisconnectAsync()
    {
        if (_session is null)
        {
            return "[Disconnected]";
        }

        _session.CancelPendingConnect();
        var pending = Interlocked.Exchange(ref _pendingAuthPromptTcs, null);
        pending?.TrySetResult(null);
        ClearInlineAuthPromptOnUiThread();
        return await _session.DisconnectAsync();
    }

    private async Task<string?> PromptInlineAsync(AuthPromptRequest request, CancellationToken cancellationToken)
    {
        var stale = Interlocked.Exchange(ref _pendingAuthPromptTcs, null);
        stale?.TrySetResult(null);

        if (cancellationToken.IsCancellationRequested)
        {
            return null;
        }

        var tcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingAuthPromptTcs = tcs;

        await _uiDispatcher.InvokeAsync(() =>
        {
            if (cancellationToken.IsCancellationRequested)
            {
                tcs.TrySetResult(null);
                return;
            }

            AuthPromptTitle = request.Title;
            AuthPromptInstruction = request.Instruction?.Trim() ?? string.Empty;
            AuthPromptLabel = string.IsNullOrWhiteSpace(request.PromptText)
                ? "Input:"
                : request.PromptText.Trim();
            IsAuthPromptSecret = request.IsSecret && !request.IsTotp;
            AuthPromptPlaceholder = request.IsTotp
                ? "Enter 6-digit code (e.g. 123456)"
                : (request.IsSecret ? "Enter password" : "Enter response");
            AuthPromptSubmitText = request.IsTotp ? "Verify" : "Submit";
            AuthPromptInput = string.Empty;
            IsAuthPromptVisible = true;
            AuthPromptShown?.Invoke(this, EventArgs.Empty);
        }).ConfigureAwait(false);

        using var registration = cancellationToken.Register(() =>
        {
            tcs.TrySetResult(null);
            ClearInlineAuthPromptOnUiThread();
        });

        try
        {
            return await tcs.Task.ConfigureAwait(false);
        }
        finally
        {
            Interlocked.CompareExchange(ref _pendingAuthPromptTcs, null, tcs);
            ClearInlineAuthPromptOnUiThread();
        }
    }

    private void ClearInlineAuthPromptOnUiThread()
    {
        if (_uiDispatcher.CheckAccess())
        {
            ClearInlineAuthPrompt();
        }
        else
        {
            _uiDispatcher.Post(ClearInlineAuthPrompt);
        }
    }

    private void ClearInlineAuthPrompt()
    {
        IsAuthPromptVisible = false;
        AuthPromptTitle = string.Empty;
        AuthPromptInstruction = string.Empty;
        AuthPromptLabel = string.Empty;
        AuthPromptPlaceholder = string.Empty;
        AuthPromptSubmitText = "Submit";
        IsAuthPromptSecret = false;
        AuthPromptInput = string.Empty;
    }

    private void OnSessionOutputUpdated(object? sender, EventArgs e)
    {
        TerminalOutputUpdated?.Invoke(this, EventArgs.Empty);
    }

    private void OnSessionBannerChanged(object? sender, string banner)
    {
        _uiDispatcher.Post(() => ServerBanner = banner);
    }

    private void OnSessionPasswordPromptStateChanged(object? sender, EventArgs e)
    {
        void Notify() => OnPropertyChanged(nameof(ShowFillPasswordButton));
        if (_uiDispatcher.CheckAccess())
        {
            Notify();
        }
        else
        {
            _uiDispatcher.Post(Notify);
        }
    }

    private void OnSessionStateChanged(object? sender, (SessionState State, string ErrorMessage) args)
    {
        void Apply()
        {
            if (!string.IsNullOrWhiteSpace(args.ErrorMessage))
            {
                ErrorMessage = args.ErrorMessage;
            }
            State = args.State;
            UpdateStatusAppearance();
            OnPropertyChanged(nameof(ShowFillPasswordButton));
            OnPropertyChanged(nameof(ShowQuickExecButton));
            OnPropertyChanged(nameof(CanRunQuickExec));
            ConnectionStateChanged?.Invoke(this, EventArgs.Empty);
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

    private void HandleSftpStateChanged(SessionState state, string errorMessage)
    {
        void Apply()
        {
            if (!string.IsNullOrWhiteSpace(errorMessage))
            {
                ErrorMessage = errorMessage;
            }
            State = state;
            UpdateStatusAppearance();
            ConnectionStateChanged?.Invoke(this, EventArgs.Empty);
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

    private void UpdateStatusAppearance()
    {
        (StatusText, StatusColor) = State switch
        {
            SessionState.Connecting => ("Connecting...", "#FCE100"),
            SessionState.Connected => ("Connected", "#6CCB5F"),
            SessionState.Error => ("Error", "#FF99A4"),
            _ => ("Disconnected", "#8A8A8A")
        };
    }

    private void SubscribeBufferEvents(TerminalBuffer buffer)
    {
        buffer.ClipboardWriteRequested += OnBufferClipboardWriteRequested;
        buffer.ClipboardReadRequested += OnBufferClipboardReadRequested;
        buffer.TitleChanged += OnBufferTitleChanged;
        buffer.BellTriggered += OnBufferBellTriggered;
        buffer.ProgressChanged += OnBufferProgressChanged;
        buffer.NotificationReceived += OnBufferNotificationReceived;
    }

    private void UnsubscribeBufferEvents(TerminalBuffer buffer)
    {
        buffer.ClipboardWriteRequested -= OnBufferClipboardWriteRequested;
        buffer.ClipboardReadRequested -= OnBufferClipboardReadRequested;
        buffer.TitleChanged -= OnBufferTitleChanged;
        buffer.BellTriggered -= OnBufferBellTriggered;
        buffer.ProgressChanged -= OnBufferProgressChanged;
        buffer.NotificationReceived -= OnBufferNotificationReceived;
    }

    private void OnBufferClipboardWriteRequested(string selection, string text)
    {
        if (_clipboardService is null)
        {
            return;
        }

        _uiDispatcher.Post(() =>
        {
            _ = _clipboardService.SetTextAsync(text);
        });
    }

    private void OnBufferClipboardReadRequested(string selection)
    {
        if (_clipboardService is null)
        {
            return;
        }

        _uiDispatcher.Post(() =>
        {
            _ = ReplyClipboardReadAsync(selection);
        });
    }

    private async Task ReplyClipboardReadAsync(string selection)
    {
        try
        {
            var text = await _clipboardService!.GetTextAsync() ?? string.Empty;
            if (IsLocalShellTab)
            {
                _localSession?.SendOsc52ClipboardResponse(selection, text);
            }
            else
            {
                _session?.SendOsc52ClipboardResponse(selection, text);
            }
        }
        catch
        {
            // Ignore clipboard access errors.
        }
    }

    private void OnBufferTitleChanged(string title)
    {
        _uiDispatcher.Post(() =>
        {
            Title = string.IsNullOrWhiteSpace(title) ? _baseTitle : title.Trim();
        });
    }

    private void OnBufferBellTriggered()
    {
        _uiDispatcher.Post(() =>
        {
            if (!IsSelected)
            {
                HasUnreadBell = true;
            }
        });
    }

    private void OnBufferProgressChanged(TerminalProgressInfo info)
    {
        _uiDispatcher.Post(() =>
        {
            TerminalProgressKind = info.Kind;
            TerminalProgressPercent = Math.Clamp(info.Percent, 0, 100);
        });
    }

    private void OnBufferNotificationReceived(string title, string body)
    {
        _uiDispatcher.Post(() =>
        {
            NotificationTitle = title?.Trim() ?? string.Empty;
            NotificationBody = body?.Trim() ?? string.Empty;
            IsNotificationBannerVisible = !string.IsNullOrWhiteSpace(NotificationTitle) || !string.IsNullOrWhiteSpace(NotificationBody);

            _notificationTimer?.Dispose();
            if (IsNotificationBannerVisible)
            {
                _notificationTimer = new Timer(_ =>
                {
                    _uiDispatcher.Post(() =>
                    {
                        IsNotificationBannerVisible = false;
                        NotificationTitle = string.Empty;
                        NotificationBody = string.Empty;
                    });
                }, null, TimeSpan.FromSeconds(6), Timeout.InfiniteTimeSpan);
            }
        });
    }

    public void Dispose()
    {
        var pending = Interlocked.Exchange(ref _pendingAuthPromptTcs, null);
        pending?.TrySetResult(null);

        _notificationTimer?.Dispose();
        _notificationTimer = null;
        _quickExecCts?.Cancel();
        _quickExecCts?.Dispose();
        _quickExecCts = null;

        if (_localSession is not null)
        {
            UnsubscribeBufferEvents(_localSession.Buffer);
            _localSession.OutputUpdated -= OnSessionOutputUpdated;
            _localSession.StateChanged -= OnSessionStateChanged;
            _localSession.BannerChanged -= OnSessionBannerChanged;
            _localSession.Dispose();
        }

        if (_session is not null)
        {
            UnsubscribeBufferEvents(_session.Buffer);
            _session.OutputUpdated -= OnSessionOutputUpdated;
            _session.StateChanged -= OnSessionStateChanged;
            _session.BannerChanged -= OnSessionBannerChanged;
            _session.PasswordPromptStateChanged -= OnSessionPasswordPromptStateChanged;
            _session.Dispose();
        }

        SftpSession?.Dispose();
        GC.SuppressFinalize(this);
    }
}
