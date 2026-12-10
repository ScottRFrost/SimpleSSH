using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Renci.SshNet;
using SimpleSSH.Core.Abstractions;
using SimpleSSH.Core.Models;
using SimpleSSH.Core.Services;

namespace SimpleSSH.Core.ViewModels;

/// <summary>
/// Represents a single segment progress bar during segmented SFTP downloads.
/// </summary>
public partial class SegmentProgressItem : ObservableObject
{
    public SegmentProgressItem(int segmentNumber, double percent = 0)
    {
        SegmentNumber = segmentNumber;
        Percent = percent;
    }

    public int SegmentNumber { get; }

    public string Label => $"Seg {SegmentNumber}";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PercentText))]
    public partial double Percent { get; set; }

    public string PercentText => $"{Percent:0}%";
}

/// <summary>
/// Dual-pane SFTP browser and file/folder transfer coordinator (local left pane, remote SFTP right pane).
/// </summary>
public partial class SftpSessionViewModel : ObservableObject, IDisposable
{
    private readonly SshConnectionManager _connectionManager;
    private readonly IUiDispatcher _uiDispatcher;
    private readonly IConfirmationPrompter _confirmationPrompter;
    private readonly SshConnectionProfile _profile;
    private readonly string? _cachedPassword;
    private readonly Action<SessionState, string>? _stateChangedCallback;
    private readonly Action? _closeTabCallback;
    private readonly Func<AppSettings> _settingsProvider;
    private readonly IInteractiveAuthPrompter? _authPrompter;
    private readonly SemaphoreSlim _sftpLock = new(1, 1);

    private SftpClient? _sftpClient;
    private CancellationTokenSource? _transferCts;
    private Stopwatch? _transferStopwatch;
    private bool _disposed;

    public SftpSessionViewModel(
        SshConnectionManager connectionManager,
        IUiDispatcher uiDispatcher,
        IConfirmationPrompter confirmationPrompter,
        SshConnectionProfile profile,
        string? cachedPassword,
        Action<SessionState, string>? stateChangedCallback = null,
        Action? closeTabCallback = null,
        Func<AppSettings>? settingsProvider = null,
        IInteractiveAuthPrompter? authPrompter = null)
    {
        _connectionManager = connectionManager;
        _uiDispatcher = uiDispatcher;
        _confirmationPrompter = confirmationPrompter;
        _profile = profile.Clone();
        _cachedPassword = cachedPassword;
        _stateChangedCallback = stateChangedCallback;
        _closeTabCallback = closeTabCallback;
        _settingsProvider = settingsProvider ?? (() => new AppSettings());
        _authPrompter = authPrompter;

        ProfileName = string.IsNullOrWhiteSpace(_profile.Name) ? _profile.DisplayEndpoint : _profile.Name;
        EndpointLabel = _profile.DisplayEndpoint;
        LocalPath = GetInitialLocalDirectory();
        RemotePath = "/";
        StatusText = "Disconnected";
        ErrorMessage = string.Empty;
        TransferStatusText = string.Empty;

        RefreshLocal();
    }

    public string ProfileName { get; }

    public string EndpointLabel { get; }

    public string ConnectionKey => SshConnectionManager.BuildKey(_profile.Host, _profile.Port, _profile.Username);

    [ObservableProperty]
    public partial bool IsSidebarExpanded { get; set; }

    [RelayCommand]
    private void ToggleSidebar()
    {
        IsSidebarExpanded = !IsSidebarExpanded;
    }

    [RelayCommand]
    private void DisconnectSession()
    {
        DisconnectInternal();
        IsConnected = false;
        StatusText = "Disconnected";
        _stateChangedCallback?.Invoke(SessionState.Disconnected, string.Empty);
        _closeTabCallback?.Invoke();
    }

    public ObservableCollection<FileBrowserEntry> LocalEntries { get; } = [];

    public ObservableCollection<FileBrowserEntry> RemoteEntries { get; } = [];

    public ObservableCollection<SegmentProgressItem> SegmentProgressItems { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSelectedLocalDeletable))]
    [NotifyPropertyChangedFor(nameof(IsSelectedLocalRenameable))]
    [NotifyPropertyChangedFor(nameof(CanCreateLocalFolder))]
    [NotifyPropertyChangedFor(nameof(LocalItemsSummary))]
    public partial string LocalPath { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RemoteItemsSummary))]
    public partial string RemotePath { get; set; }

    [ObservableProperty]
    public partial string LocalPaneHeader { get; set; } = "Local Filesystem";

    [ObservableProperty]
    public partial string RemotePaneHeader { get; set; } = "Remote SFTP Server";

    [ObservableProperty]
    [NotifyPropertyChangedFor(
        nameof(IsSelectedLocalFile),
        nameof(IsSelectedLocalDirectory),
        nameof(IsSelectedLocalTransferable),
        nameof(IsSelectedLocalDeletable),
        nameof(IsSelectedLocalRenameable),
        nameof(LocalRenameMenuHeader),
        nameof(LocalDeleteMenuHeader))]
    public partial FileBrowserEntry? SelectedLocalEntry { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(
        nameof(IsSelectedRemoteDirectory),
        nameof(IsSelectedRemoteTransferable),
        nameof(IsSelectedRemoteDeletable),
        nameof(IsSelectedRemoteRenameable),
        nameof(RemoteRenameMenuHeader),
        nameof(RemoteDeleteMenuHeader))]
    public partial FileBrowserEntry? SelectedRemoteEntry { get; set; }

    [ObservableProperty]
    public partial bool IsConnecting { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanCreateRemoteFolder))]
    public partial bool IsConnected { get; set; }

    [ObservableProperty]
    public partial string StatusText { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError))]
    public partial string ErrorMessage { get; set; }

    [ObservableProperty]
    public partial bool IsTransferring { get; set; }

    [ObservableProperty]
    public partial double TransferProgressPercent { get; set; }

    [ObservableProperty]
    public partial string TransferStatusText { get; set; }

    [ObservableProperty]
    public partial string TransferDirectionTitle { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string TransferBatchBadge { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string TransferRouteSummary { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string TransferCurrentFileName { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string TransferMetricsText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string TransferCompactStatus { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsUploadTransfer { get; set; }

    [ObservableProperty]
    public partial bool HasSegmentedProgress { get; set; }

    public string LocalItemsSummary => $"Local: {LocalPath} ({LocalEntries.Count} items)";

    public string RemoteItemsSummary => $"Remote: {RemotePath} ({RemoteEntries.Count} items)";

    public bool HasError => !string.IsNullOrWhiteSpace(ErrorMessage);

    public bool IsSelectedLocalFile => SelectedLocalEntry is { IsDirectory: false, IsParentLink: false };

    public bool IsSelectedLocalDirectory => SelectedLocalEntry is { IsDirectory: true };

    public bool IsSelectedLocalTransferable => SelectedLocalEntry is { IsParentLink: false };

    public bool CanCreateLocalFolder =>
        !string.Equals(LocalPath, SftpTransferService.WindowsDrivesRoot, StringComparison.Ordinal);

    public bool IsSelectedLocalDeletable =>
        SelectedLocalEntry is { IsParentLink: false } && CanCreateLocalFolder;

    public bool IsSelectedLocalRenameable => IsSelectedLocalDeletable;

    public string LocalRenameMenuHeader => IsSelectedLocalDirectory ? "Rename Folder" : "Rename File";

    public string LocalDeleteMenuHeader => IsSelectedLocalDirectory ? "Delete Folder" : "Delete File";

    public bool IsSelectedRemoteDirectory => SelectedRemoteEntry is { IsDirectory: true };

    public bool IsSelectedRemoteTransferable => SelectedRemoteEntry is { IsParentLink: false };

    public bool CanCreateRemoteFolder => IsConnected;

    public bool IsSelectedRemoteDeletable =>
        SelectedRemoteEntry is { IsParentLink: false } &&
        SelectedRemoteEntry.FullPath != "/";

    public bool IsSelectedRemoteRenameable => IsSelectedRemoteDeletable;

    public string RemoteRenameMenuHeader => IsSelectedRemoteDirectory ? "Rename Folder" : "Rename File";

    public string RemoteDeleteMenuHeader => IsSelectedRemoteDirectory ? "Delete Folder" : "Delete File";

    public async Task ConnectAsync()
    {
        if (IsConnecting || _disposed)
        {
            return;
        }

        await _sftpLock.WaitAsync();
        try
        {
            DisconnectInternal();

            ErrorMessage = string.Empty;
            IsConnecting = true;
            IsConnected = false;
            StatusText = "Connecting SFTP...";
            _stateChangedCallback?.Invoke(SessionState.Connecting, string.Empty);

            var timeoutSec = Math.Clamp(_profile.TimeoutSeconds, 10, 600);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(Math.Max(timeoutSec, 60)));

            var client = await _connectionManager.AcquireSftpClientAsync(
                _profile,
                _cachedPassword,
                cts.Token);

            _sftpClient = client;
            RemotePath = string.IsNullOrWhiteSpace(client.WorkingDirectory) ? "/" : client.WorkingDirectory;
            IsConnected = true;
            IsConnecting = false;
            StatusText = "SFTP Ready";
            _stateChangedCallback?.Invoke(SessionState.Connected, string.Empty);

            await RefreshRemoteInternalAsync(client, RemotePath, cts.Token);
        }
        catch (Exception ex)
        {
            IsConnecting = false;
            IsConnected = false;
            ErrorMessage = ex.Message;
            StatusText = "SFTP Error";
            _stateChangedCallback?.Invoke(SessionState.Error, ex.Message);
        }
        finally
        {
            _sftpLock.Release();
        }
    }

    [RelayCommand]
    private async Task ReconnectAsync()
    {
        await ConnectAsync();
    }

    [RelayCommand]
    private async Task RefreshBothAsync()
    {
        RefreshLocal();
        await RefreshRemoteAsync();
    }

    [RelayCommand]
    private void RefreshLocal()
    {
        ErrorMessage = string.Empty;
        try
        {
            var items = SftpTransferService.ListLocalDirectory(LocalPath);
            LocalEntries.Clear();
            foreach (var item in items)
            {
                LocalEntries.Add(item);
            }

            var freeBytes = SftpTransferService.TryGetLocalFreeSpaceBytes(LocalPath);
            LocalPaneHeader = freeBytes is { } bytes
                ? $"Local Filesystem - {SftpTransferService.FormatCompactFreeSpace(bytes)} free"
                : "Local Filesystem";

            OnPropertyChanged(nameof(LocalItemsSummary));
        }
        catch (Exception ex)
        {
            ErrorMessage = $"Local browse error: {ex.Message}";
        }
    }

    [RelayCommand]
    private void NavigateLocalUp()
    {
        if (LocalEntries.FirstOrDefault(e => e.IsParentLink) is { } parent)
        {
            LocalPath = parent.FullPath;
            RefreshLocal();
            return;
        }

        if (LocalPath != SftpTransferService.WindowsDrivesRoot)
        {
            var parentDir = Directory.GetParent(LocalPath);
            if (parentDir is not null)
            {
                LocalPath = parentDir.FullName;
                RefreshLocal();
            }
            else if (OperatingSystem.IsWindows())
            {
                LocalPath = SftpTransferService.WindowsDrivesRoot;
                RefreshLocal();
            }
        }
    }

    [RelayCommand]
    private void NavigateLocalToPath()
    {
        RefreshLocal();
    }

    [RelayCommand]
    private async Task OpenLocalEntryAsync(FileBrowserEntry? entry)
    {
        if (entry is null)
        {
            return;
        }

        if (entry.IsDirectory)
        {
            LocalPath = entry.FullPath;
            RefreshLocal();
            return;
        }

        await UploadEntryAsync(entry);
    }

    [RelayCommand]
    private async Task TransferLocalEntryAsync(FileBrowserEntry? entry)
    {
        if (entry is null || entry.IsParentLink)
        {
            return;
        }

        await UploadEntryAsync(entry);
    }

    [RelayCommand]
    private void EditLocalEntry(FileBrowserEntry? entry)
    {
        if (entry is null || entry.IsDirectory || entry.IsParentLink)
        {
            return;
        }

        ErrorMessage = string.Empty;
        if (!File.Exists(entry.FullPath))
        {
            ErrorMessage = $"Local file not found: {entry.FullPath}";
            return;
        }

        if (OperatingSystem.IsAndroid())
        {
            ErrorMessage = "Opening local files in an external editor is not supported on Android.";
            return;
        }

        try
        {
            if (OperatingSystem.IsWindows())
            {
                try
                {
                    using var proc = Process.Start(new ProcessStartInfo(entry.FullPath)
                    {
                        UseShellExecute = true
                    });
                }
                catch (Win32Exception ex) when (ex.NativeErrorCode == 1155) // ERROR_NO_ASSOCIATION
                {
                    using var proc = Process.Start(new ProcessStartInfo(entry.FullPath)
                    {
                        UseShellExecute = true,
                        Verb = "openas"
                    });
                }
            }
            else if (OperatingSystem.IsMacOS())
            {
                using var proc = Process.Start(new ProcessStartInfo("open")
                {
                    UseShellExecute = false,
                    ArgumentList = { entry.FullPath }
                });
            }
            else
            {
                using var proc = Process.Start(new ProcessStartInfo("xdg-open")
                {
                    UseShellExecute = false,
                    ArgumentList = { entry.FullPath }
                });
            }

            TransferStatusText = $"Opened '{entry.Name}' in default editor.";
        }
        catch (Exception ex)
        {
            ErrorMessage = $"Could not open '{entry.Name}': {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task RefreshRemoteAsync()
    {
        var client = _sftpClient;
        if (client is null || !client.IsConnected)
        {
            ErrorMessage = "SFTP session is not connected.";
            return;
        }

        await _sftpLock.WaitAsync();
        try
        {
            ErrorMessage = string.Empty;
            await RefreshRemoteInternalAsync(client, RemotePath, CancellationToken.None);
        }
        catch (Exception ex)
        {
            ErrorMessage = $"Remote browse error: {ex.Message}";
        }
        finally
        {
            _sftpLock.Release();
        }
    }

    [RelayCommand]
    private async Task NavigateRemoteUpAsync()
    {
        var parent = SftpTransferService.GetParentRemotePath(RemotePath);
        if (parent != RemotePath)
        {
            RemotePath = parent;
            await RefreshRemoteAsync();
        }
    }

    [RelayCommand]
    private async Task OpenRemoteEntryAsync(FileBrowserEntry? entry)
    {
        if (entry is null)
        {
            return;
        }

        if (entry.IsDirectory)
        {
            RemotePath = entry.FullPath;
            await RefreshRemoteAsync();
            return;
        }

        await DownloadEntryAsync(entry);
    }

    [RelayCommand]
    private async Task TransferRemoteEntryAsync(FileBrowserEntry? entry)
    {
        if (entry is null || entry.IsParentLink)
        {
            return;
        }

        await DownloadEntryAsync(entry);
    }

    [RelayCommand]
    private void CancelTransfer()
    {
        _transferCts?.Cancel();
        TransferStatusText = "Canceling transfer...";
    }

    [RelayCommand]
    private async Task DeleteLocalEntryAsync(FileBrowserEntry? entry)
    {
        if (entry is null || entry.IsParentLink || LocalPath == SftpTransferService.WindowsDrivesRoot)
        {
            return;
        }

        var kind = entry.IsDirectory ? "folder" : "file";
        var actionLabel = entry.IsDirectory ? "Delete Folder" : "Delete File";
        var confirmed = await _confirmationPrompter.ConfirmAsync(
            actionLabel,
            $"Permanently delete local {kind} '{entry.Name}'?",
            actionLabel,
            isDestructive: true);

        if (!confirmed)
        {
            return;
        }

        ErrorMessage = string.Empty;
        try
        {
            await Task.Run(() => SftpTransferService.DeleteLocalEntry(entry.FullPath, entry.IsDirectory));
            RefreshLocal();
            TransferStatusText = $"Deleted local {kind} '{entry.Name}'.";
        }
        catch (Exception ex)
        {
            ErrorMessage = $"Local delete failed: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task DeleteRemoteEntryAsync(FileBrowserEntry? entry)
    {
        if (entry is null || entry.IsParentLink || entry.FullPath == "/")
        {
            return;
        }

        var client = _sftpClient;
        if (client is null || !client.IsConnected)
        {
            ErrorMessage = "SFTP session is not connected.";
            return;
        }

        var kind = entry.IsDirectory ? "folder" : "file";
        var actionLabel = entry.IsDirectory ? "Delete Folder" : "Delete File";
        var confirmed = await _confirmationPrompter.ConfirmAsync(
            actionLabel,
            $"Permanently delete remote {kind} '{entry.FullPath}'?",
            actionLabel,
            isDestructive: true);

        if (!confirmed)
        {
            return;
        }

        ErrorMessage = string.Empty;
        await _sftpLock.WaitAsync();
        try
        {
            await SftpTransferService.DeleteRemoteEntryAsync(client, entry.FullPath, entry.IsDirectory, CancellationToken.None);
            await RefreshRemoteInternalAsync(client, RemotePath, CancellationToken.None);
            TransferStatusText = $"Deleted remote {kind} '{entry.Name}'.";
        }
        catch (Exception ex)
        {
            ErrorMessage = $"Remote delete failed: {ex.Message}";
        }
        finally
        {
            _sftpLock.Release();
        }
    }

    [RelayCommand]
    private async Task RenameLocalEntryAsync(FileBrowserEntry? entry)
    {
        if (entry is null || entry.IsParentLink || _authPrompter is null)
        {
            return;
        }

        var isDir = entry.IsDirectory;
        var title = isDir ? "Rename Folder" : "Rename File";
        var promptLabel = isDir ? "New folder name:" : "New file name:";

        var newName = await _authPrompter.PromptAsync(
            new AuthPromptRequest(
                title,
                LocalPath,
                $"Current name: {entry.Name}",
                promptLabel,
                IsSecret: false,
                IsTotp: false,
                InitialValue: entry.Name,
                SubmitButtonText: "Rename"));

        if (newName is null)
        {
            return;
        }

        ErrorMessage = string.Empty;
        try
        {
            await Task.Run(() => SftpTransferService.RenameLocalEntry(entry.FullPath, isDir, newName));
            RefreshLocal();
            TransferStatusText = $"Renamed '{entry.Name}' to '{newName.Trim()}'.";
        }
        catch (Exception ex)
        {
            ErrorMessage = $"Local rename failed: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task CreateLocalFolderAsync()
    {
        if (_authPrompter is null || string.Equals(LocalPath, SftpTransferService.WindowsDrivesRoot, StringComparison.Ordinal))
        {
            return;
        }

        var folderName = await _authPrompter.PromptAsync(
            new AuthPromptRequest(
                "Create Folder",
                LocalPath,
                Instruction: null,
                "New folder name:",
                IsSecret: false,
                IsTotp: false,
                InitialValue: string.Empty,
                SubmitButtonText: "Create"));

        if (folderName is null)
        {
            return;
        }

        ErrorMessage = string.Empty;
        try
        {
            await Task.Run(() => SftpTransferService.CreateLocalDirectory(LocalPath, folderName));
            RefreshLocal();
            TransferStatusText = $"Created local folder '{folderName.Trim()}'.";
        }
        catch (Exception ex)
        {
            ErrorMessage = $"Create local folder failed: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task RenameRemoteEntryAsync(FileBrowserEntry? entry)
    {
        if (entry is null || entry.IsParentLink || entry.FullPath == "/" || _authPrompter is null)
        {
            return;
        }

        var client = _sftpClient;
        if (client is null || !client.IsConnected)
        {
            ErrorMessage = "SFTP session is not connected.";
            return;
        }

        var isDir = entry.IsDirectory;
        var title = isDir ? "Rename Folder" : "Rename File";
        var promptLabel = isDir ? "New folder name:" : "New file name:";

        var newName = await _authPrompter.PromptAsync(
            new AuthPromptRequest(
                title,
                EndpointLabel,
                $"Current name: {entry.Name}",
                promptLabel,
                IsSecret: false,
                IsTotp: false,
                InitialValue: entry.Name,
                SubmitButtonText: "Rename"));

        if (newName is null)
        {
            return;
        }

        ErrorMessage = string.Empty;
        await _sftpLock.WaitAsync();
        try
        {
            await SftpTransferService.RenameRemoteEntryAsync(client, entry.FullPath, newName, CancellationToken.None);
            await RefreshRemoteInternalAsync(client, RemotePath, CancellationToken.None);
            TransferStatusText = $"Renamed remote '{entry.Name}' to '{newName.Trim()}'.";
        }
        catch (Exception ex)
        {
            ErrorMessage = $"Remote rename failed: {ex.Message}";
        }
        finally
        {
            _sftpLock.Release();
        }
    }

    [RelayCommand]
    private async Task CreateRemoteFolderAsync()
    {
        if (_authPrompter is null)
        {
            return;
        }

        var client = _sftpClient;
        if (client is null || !client.IsConnected)
        {
            ErrorMessage = "SFTP session is not connected.";
            return;
        }

        var folderName = await _authPrompter.PromptAsync(
            new AuthPromptRequest(
                "Create Folder",
                EndpointLabel,
                $"Parent directory: {RemotePath}",
                "New folder name:",
                IsSecret: false,
                IsTotp: false,
                InitialValue: string.Empty,
                SubmitButtonText: "Create"));

        if (folderName is null)
        {
            return;
        }

        ErrorMessage = string.Empty;
        await _sftpLock.WaitAsync();
        try
        {
            await SftpTransferService.CreateRemoteDirectoryAsync(client, RemotePath, folderName, CancellationToken.None);
            await RefreshRemoteInternalAsync(client, RemotePath, CancellationToken.None);
            TransferStatusText = $"Created remote folder '{folderName.Trim()}'.";
        }
        catch (Exception ex)
        {
            ErrorMessage = $"Create remote folder failed: {ex.Message}";
        }
        finally
        {
            _sftpLock.Release();
        }
    }

    private async Task UploadEntryAsync(FileBrowserEntry entry)
    {
        var client = _sftpClient;
        if (client is null || !client.IsConnected)
        {
            ErrorMessage = "Connect SFTP before transferring files.";
            return;
        }

        if (IsTransferring)
        {
            ErrorMessage = "Wait for the current transfer to finish or cancel it first.";
            return;
        }

        ErrorMessage = string.Empty;
        _transferCts = new CancellationTokenSource();
        _transferStopwatch = Stopwatch.StartNew();
        IsUploadTransfer = true;
        HasSegmentedProgress = false;
        SegmentProgressItems.Clear();
        IsTransferring = true;
        TransferProgressPercent = 0;
        TransferDirectionTitle = entry.IsDirectory ? "Uploading batch" : "Uploading file";
        TransferBatchBadge = entry.IsDirectory ? "Preparing files..." : "1 of 1 files";
        TransferRouteSummary = $"{LocalPath} → {RemotePath}";
        TransferCurrentFileName = entry.Name;
        TransferMetricsText = "Starting upload...";
        TransferCompactStatus = $"Uploading: {entry.Name} • 0%";
        TransferStatusText = $"Preparing upload: {entry.Name}...";

        var progress = new Progress<TransferProgressInfo>(OnTransferProgress);

        await _sftpLock.WaitAsync();
        try
        {
            var destRemotePath = SftpTransferService.CombineRemotePath(RemotePath, entry.Name);
            if (entry.IsDirectory)
            {
                await SftpTransferService.UploadDirectoryAsync(
                    client,
                    entry.FullPath,
                    destRemotePath,
                    progress,
                    _transferCts.Token);
                TransferStatusText = $"Uploaded folder '{entry.Name}' to {RemotePath}";
            }
            else
            {
                await SftpTransferService.UploadFileAsync(
                    client,
                    entry.FullPath,
                    destRemotePath,
                    progress,
                    _transferCts.Token);
                TransferStatusText = $"Uploaded '{entry.Name}' to {RemotePath}";
            }

            await RefreshRemoteInternalAsync(client, RemotePath, CancellationToken.None);
        }
        catch (OperationCanceledException)
        {
            TransferStatusText = "Upload canceled.";
        }
        catch (Exception ex)
        {
            ErrorMessage = $"Upload failed: {ex.Message}";
            TransferStatusText = "Upload failed.";
        }
        finally
        {
            _transferStopwatch?.Stop();
            IsTransferring = false;
            HasSegmentedProgress = false;
            SegmentProgressItems.Clear();
            TransferCompactStatus = string.Empty;
            _transferCts?.Dispose();
            _transferCts = null;
            _sftpLock.Release();
        }
    }

    private async Task DownloadEntryAsync(FileBrowserEntry entry)
    {
        var client = _sftpClient;
        if (client is null || !client.IsConnected)
        {
            ErrorMessage = "Connect SFTP before transferring files.";
            return;
        }

        if (LocalPath == SftpTransferService.WindowsDrivesRoot)
        {
            ErrorMessage = "Open a drive/folder in the local pane before downloading.";
            return;
        }

        if (IsTransferring)
        {
            ErrorMessage = "Wait for the current transfer to finish or cancel it first.";
            return;
        }

        ErrorMessage = string.Empty;
        _transferCts = new CancellationTokenSource();
        _transferStopwatch = Stopwatch.StartNew();
        IsUploadTransfer = false;
        HasSegmentedProgress = false;
        SegmentProgressItems.Clear();
        IsTransferring = true;
        TransferProgressPercent = 0;
        TransferDirectionTitle = entry.IsDirectory ? "Downloading batch" : "Downloading file";
        TransferBatchBadge = entry.IsDirectory ? "Preparing files..." : "1 of 1 files";
        TransferRouteSummary = $"{RemotePath} → {LocalPath}";
        TransferCurrentFileName = entry.Name;
        TransferMetricsText = "Starting download...";
        TransferCompactStatus = $"Downloading: {entry.Name} • 0%";
        TransferStatusText = $"Preparing download: {entry.Name}...";

        var settings = _settingsProvider();
        var segmentedOptions = new SftpTransferService.SegmentedDownloadOptions(
            settings.SegmentedSftpDownloadsEnabled,
            settings.SegmentedSftpMinFileSizeMb,
            settings.SegmentedSftpSegmentCount,
            ct => _connectionManager.AcquireSftpClientAsync(
                _profile,
                _cachedPassword,
                ct,
                promptCallback: (_, _) => Task.FromResult<string?>(null)));

        var progress = new Progress<TransferProgressInfo>(OnTransferProgress);

        await _sftpLock.WaitAsync();
        try
        {
            var destLocalPath = Path.Combine(LocalPath, entry.Name);
            if (entry.IsDirectory)
            {
                await SftpTransferService.DownloadDirectoryAsync(
                    client,
                    entry.FullPath,
                    destLocalPath,
                    progress,
                    _transferCts.Token,
                    segmentedOptions);
                TransferStatusText = $"Downloaded folder '{entry.Name}' to {LocalPath}";
            }
            else
            {
                await SftpTransferService.DownloadFileAsync(
                    client,
                    entry.FullPath,
                    entry.SizeBytes,
                    destLocalPath,
                    segmentedOptions,
                    progress,
                    _transferCts.Token);
                TransferStatusText = $"Downloaded '{entry.Name}' to {LocalPath}";
            }

            _uiDispatcher.Post(RefreshLocal);
        }
        catch (OperationCanceledException)
        {
            TransferStatusText = "Download canceled.";
        }
        catch (Exception ex)
        {
            ErrorMessage = $"Download failed: {ex.Message}";
            TransferStatusText = "Download failed.";
        }
        finally
        {
            _transferStopwatch?.Stop();
            IsTransferring = false;
            HasSegmentedProgress = false;
            SegmentProgressItems.Clear();
            TransferCompactStatus = string.Empty;
            _transferCts?.Dispose();
            _transferCts = null;
            _sftpLock.Release();
        }
    }

    private static readonly string[] ByteSizeUnits = ["KB", "MB", "GB", "TB"];

    private void OnTransferProgress(TransferProgressInfo info)
    {
        var elapsedSeconds = Math.Max(0.1, _transferStopwatch?.Elapsed.TotalSeconds ?? 0.1);

        void Apply()
        {
            IsUploadTransfer = info.IsUpload;
            TransferProgressPercent = info.Percent;
            var verb = info.IsUpload ? "Uploading" : "Downloading";
            var segmentsSuffix = !info.IsUpload && info.ActiveSegments > 1
                ? $" ({info.ActiveSegments} segments)"
                : string.Empty;
            TransferDirectionTitle = info.TotalFiles > 1
                ? $"{verb} batch{segmentsSuffix}"
                : $"{verb} file{segmentsSuffix}";
            var currentIndex = info.TotalFiles > 0 ? Math.Min(info.CompletedFiles + 1, info.TotalFiles) : 1;
            var totalFiles = Math.Max(1, info.TotalFiles);
            TransferBatchBadge = $"{currentIndex} of {totalFiles} files";
            TransferRouteSummary = info.IsUpload
                ? $"{LocalPath} → {RemotePath}"
                : $"{RemotePath} → {LocalPath}";
            TransferCurrentFileName = info.CurrentFileName;

            var bytesPerSec = info.BytesTransferred / elapsedSeconds;
            var speedText = bytesPerSec >= 1024 ? $"{FormatByteCount((long)bytesPerSec)}/s" : string.Empty;
            var remainingBytes = Math.Max(0L, info.TotalBytes - info.BytesTransferred);
            var etaText = bytesPerSec > 100 && remainingBytes > 0
                ? FormatEta(remainingBytes / bytesPerSec)
                : string.Empty;

            var sizeText = info.TotalBytes > 0
                ? $"{FormatByteCount(info.BytesTransferred)} / {FormatByteCount(info.TotalBytes)} ({info.Percent:0}%)"
                : $"{info.Percent:0}%";

            TransferMetricsText = (speedText.Length > 0, etaText.Length > 0) switch
            {
                (true, true) => $"{sizeText} • {speedText} • {etaText}",
                (true, false) => $"{sizeText} • {speedText}",
                (false, true) => $"{sizeText} • {etaText}",
                _ => sizeText
            };
            TransferCompactStatus = info.TotalFiles > 1
                ? $"Transferring: {currentIndex} / {totalFiles} files • {info.Percent:0}%"
                : $"Transferring: {info.CurrentFileName} • {info.Percent:0}%";

            var filesPart = info.TotalFiles > 1 ? $" ({currentIndex}/{totalFiles})" : string.Empty;
            TransferStatusText = $"{verb}{filesPart}{segmentsSuffix}: {info.CurrentFileName} ({info.Percent:0}%)";

            if (!info.IsUpload && info.SegmentPercents is { Length: > 1 } segPercents)
            {
                if (SegmentProgressItems.Count != segPercents.Length)
                {
                    SegmentProgressItems.Clear();
                    for (var i = 0; i < segPercents.Length; i++)
                    {
                        SegmentProgressItems.Add(new SegmentProgressItem(i + 1, segPercents[i]));
                    }
                }
                else
                {
                    for (var i = 0; i < segPercents.Length; i++)
                    {
                        SegmentProgressItems[i].Percent = segPercents[i];
                    }
                }

                HasSegmentedProgress = true;
            }
            else
            {
                HasSegmentedProgress = false;
                if (SegmentProgressItems.Count > 0)
                {
                    SegmentProgressItems.Clear();
                }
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

    private static string FormatByteCount(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        double value = bytes;
        var idx = -1;
        while (value >= 1024 && idx < ByteSizeUnits.Length - 1)
        {
            value /= 1024;
            idx++;
        }
        return $"{value:0.#} {ByteSizeUnits[idx]}";
    }

    private static string FormatEta(double seconds)
    {
        if (seconds < 1) return "<1s remaining";
        if (seconds < 60) return $"~{Math.Ceiling(seconds):0}s remaining";
        var mins = (int)(seconds / 60);
        var secs = (int)(seconds % 60);
        return $"~{mins}m {secs}s remaining";
    }

    private async Task RefreshRemoteInternalAsync(SftpClient client, string path, CancellationToken ct)
    {
        var items = await SftpTransferService.ListRemoteDirectoryAsync(client, path, ct).ConfigureAwait(false);
        var remoteFree = await SftpTransferService.TryGetRemoteFreeSpaceBytesAsync(client, path, ct).ConfigureAwait(false);
        await _uiDispatcher.InvokeAsync(() =>
        {
            RemoteEntries.Clear();
            foreach (var item in items)
            {
                RemoteEntries.Add(item);
            }

            RemotePaneHeader = remoteFree is { } freeBytes
                ? $"Remote SFTP Server - {SftpTransferService.FormatCompactFreeSpace(freeBytes)} free"
                : "Remote SFTP Server";

            OnPropertyChanged(nameof(RemoteItemsSummary));
        });
    }

    private static string GetInitialLocalDirectory()
    {
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(userProfile) && Directory.Exists(userProfile))
        {
            return userProfile;
        }

        var personal = Environment.GetFolderPath(Environment.SpecialFolder.Personal);
        if (!string.IsNullOrWhiteSpace(personal) && Directory.Exists(personal))
        {
            return personal;
        }

        return Directory.GetCurrentDirectory();
    }

    public void UpdateKeepAliveInterval(int keepAliveSeconds)
    {
        var normalized = SshConnectionManager.NormalizeKeepAliveSeconds(keepAliveSeconds);
        _profile.KeepAliveIntervalSeconds = normalized;

        var client = _sftpClient;
        if (client is null)
        {
            return;
        }

        try
        {
            if (client.IsConnected)
            {
                client.KeepAliveInterval = SshConnectionManager.ResolveKeepAliveInterval(normalized);
            }
        }
        catch (ObjectDisposedException)
        {
            // Ignore races with SFTP shutdown.
        }
        catch
        {
            // Ignore transient timer update issues.
        }
    }

    private void DisconnectInternal()
    {
        _transferCts?.Cancel();
        var client = _sftpClient;
        _sftpClient = null;
        if (client is not null)
        {
            try
            {
                if (client.IsConnected)
                {
                    client.Disconnect();
                }
                client.Dispose();
            }
            catch
            {
                // Ignore SFTP teardown errors.
            }
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        DisconnectInternal();
        _transferCts?.Dispose();
        _sftpLock.Dispose();
        GC.SuppressFinalize(this);
    }
}
