using SimpleSSH.Core.Abstractions;
using SimpleSSH.Core.Security;
using SimpleSSH.Core.Services;
using SimpleSSH.Core.ViewModels;
using SimpleSSH.Services;

namespace SimpleSSH;

/// <summary>
/// Reflection-free, NativeAOT-safe composition root wiring all Core services, platform adapters, and ViewModels.
/// </summary>
public sealed class AppCompositionRoot : IDisposable
{
    public AppCompositionRoot()
    {
        UiDispatcher = new AvaloniaUiDispatcher();
        PathsProvider = new DefaultAppPathsProvider();
        ClipboardService = new AvaloniaClipboardService();
        FilePickerService = new AvaloniaFilePickerService(PathsProvider);
        AuthPromptService = new AvaloniaAuthPromptService();
        ConfirmationService = new AvaloniaConfirmationService();
        KeyExportPrompter = new AvaloniaKeyExportPrompter();
        ConnectionExportPrompter = new AvaloniaConnectionExportPrompter();
        ProfileSyncReviewPrompter = new AvaloniaProfileSyncReviewPrompter();

        ThemeService = new AvaloniaThemeService();
        KeyService = new SshKeyService();
        AppSettingsService = new AppSettingsService(PathsProvider);
        ProfileStorageService = new ProfileStorageService(AppSettingsService, AuthPromptService);
        ConnectionManager = new SshConnectionManager(
            AuthPromptService,
            UiDispatcher,
            KeyService,
            () => AppSettingsService.Current.DefaultKeepAliveSeconds);
        ProfileSyncService = new ProfileSyncService(
            AppSettingsService,
            ProfileStorageService,
            ConnectionManager,
            ProfileSyncReviewPrompter);

        MainViewModel = new MainViewModel(
            ProfileStorageService,
            AppSettingsService,
            ConnectionManager,
            ProfileSyncService,
            UiDispatcher,
            ConfirmationService,
            FilePickerService,
            AuthPromptService,
            ConnectionExportPrompter,
            ClipboardService);

        var editProfileVm = new EditProfileViewModel(
            MainViewModel,
            ProfileStorageService,
            FilePickerService,
            ConnectionExportPrompter);
        var settingsVm = new SettingsViewModel(
            AppSettingsService,
            ProfileStorageService,
            MainViewModel,
            FilePickerService,
            ThemeService);
        var portForwardsVm = new PortForwardsViewModel(MainViewModel, UiDispatcher, ConfirmationService);
        var keyManagerVm = new KeyManagerViewModel(
            ProfileStorageService,
            MainViewModel,
            FilePickerService,
            ClipboardService,
            AuthPromptService,
            KeyExportPrompter,
            KeyService);

        MainViewModel.AttachChildViewModels(editProfileVm, settingsVm, portForwardsVm, keyManagerVm);
    }

    public IUiDispatcher UiDispatcher { get; }

    public IAppPathsProvider PathsProvider { get; }

    public IClipboardService ClipboardService { get; }

    public IFilePickerService FilePickerService { get; }

    public AvaloniaAuthPromptService AuthPromptService { get; }

    public AvaloniaConfirmationService ConfirmationService { get; }

    public AvaloniaKeyExportPrompter KeyExportPrompter { get; }

    public AvaloniaConnectionExportPrompter ConnectionExportPrompter { get; }

    public AvaloniaProfileSyncReviewPrompter ProfileSyncReviewPrompter { get; }

    public SshKeyService KeyService { get; }

    public IThemeService ThemeService { get; }

    public AppSettingsService AppSettingsService { get; }

    public ProfileStorageService ProfileStorageService { get; }

    public SshConnectionManager ConnectionManager { get; }

    public ProfileSyncService ProfileSyncService { get; }

    public MainViewModel MainViewModel { get; }

    public void Dispose()
    {
        MainViewModel.Dispose();
    }
}
