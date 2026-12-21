using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Net.Sockets;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Renci.SshNet;
using Renci.SshNet.Common;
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
    private static readonly TimeSpan BrowseProbeInterval = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan BrowseProbeTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan BrowseHealthTickInterval = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan SleepResumeWallClockThreshold = TimeSpan.FromSeconds(25);

    private readonly SshConnectionManager _connectionManager;
    private readonly IUiDispatcher _uiDispatcher;
    private readonly IConfirmationPrompter _confirmationPrompter;
    private readonly SshConnectionProfile _profile;
    private readonly string? _cachedPassword;
    private readonly Action<SessionState, string>? _stateChangedCallback;
    private readonly Action? _closeTabCallback;
    private readonly Func<AppSettings> _settingsProvider;
    private readonly IInteractiveAuthPrompter? _authPrompter;
    private readonly SemaphoreSlim _browseLock = new(1, 1);
    private readonly object _queueSync = new();
    private readonly List<SftpTransferQueueItem> _pendingQueue = [];
    private readonly Timer _browseProbeTimer;

    private SftpClient? _sftpClient;
    private SftpClient? _transferClient;
    private SftpTransferQueueItem? _activeTransferItem;
    private CancellationTokenSource? _queueCts;
    private CancellationTokenSource? _currentTransferCts;
    private Stopwatch? _transferStopwatch;
    private bool _isQueueWorkerRunning;
    private DateTimeOffset _lastBrowseProbeUtc = DateTimeOffset.UtcNow;
    private DateTimeOffset _lastBrowseTimerTickUtc = DateTimeOffset.UtcNow;
    private int _browseProbeInProgress;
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
        _browseProbeTimer = new Timer(OnBrowseProbeTimerTick, null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);

        ProfileName = string.IsNullOrWhiteSpace(_profile.Name) ? _profile.DisplayEndpoint : _profile.Name;
        EndpointLabel = _profile.DisplayEndpoint;
        LocalPath = SftpTransferService.GetDefaultLocalDirectory();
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

    public ObservableCollection<SftpTransferQueueItem> QueuedTransfers { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(
        nameof(IsLocalSortNameAsc),
        nameof(IsLocalSortNameDesc),
        nameof(IsLocalSortExtensionAsc),
        nameof(IsLocalSortExtensionDesc),
        nameof(IsLocalSortModifiedAsc),
        nameof(IsLocalSortModifiedDesc))]
    public partial FileBrowserSortField LocalSortField { get; set; } = FileBrowserSortField.Name;

    [ObservableProperty]
    [NotifyPropertyChangedFor(
        nameof(IsLocalSortNameAsc),
        nameof(IsLocalSortNameDesc),
        nameof(IsLocalSortExtensionAsc),
        nameof(IsLocalSortExtensionDesc),
        nameof(IsLocalSortModifiedAsc),
        nameof(IsLocalSortModifiedDesc))]
    public partial bool LocalSortDescending { get; set; }

    public bool IsLocalSortNameAsc => LocalSortField == FileBrowserSortField.Name && !LocalSortDescending;
    public bool IsLocalSortNameDesc => LocalSortField == FileBrowserSortField.Name && LocalSortDescending;
    public bool IsLocalSortExtensionAsc => LocalSortField == FileBrowserSortField.Extension && !LocalSortDescending;
    public bool IsLocalSortExtensionDesc => LocalSortField == FileBrowserSortField.Extension && LocalSortDescending;
    public bool IsLocalSortModifiedAsc => LocalSortField == FileBrowserSortField.ModifiedDate && !LocalSortDescending;
    public bool IsLocalSortModifiedDesc => LocalSortField == FileBrowserSortField.ModifiedDate && LocalSortDescending;

    [ObservableProperty]
    [NotifyPropertyChangedFor(
        nameof(IsRemoteSortNameAsc),
        nameof(IsRemoteSortNameDesc),
        nameof(IsRemoteSortExtensionAsc),
        nameof(IsRemoteSortExtensionDesc),
        nameof(IsRemoteSortModifiedAsc),
        nameof(IsRemoteSortModifiedDesc))]
    public partial FileBrowserSortField RemoteSortField { get; set; } = FileBrowserSortField.Name;

    [ObservableProperty]
    [NotifyPropertyChangedFor(
        nameof(IsRemoteSortNameAsc),
        nameof(IsRemoteSortNameDesc),
        nameof(IsRemoteSortExtensionAsc),
        nameof(IsRemoteSortExtensionDesc),
        nameof(IsRemoteSortModifiedAsc),
        nameof(IsRemoteSortModifiedDesc))]
    public partial bool RemoteSortDescending { get; set; }

    public bool IsRemoteSortNameAsc => RemoteSortField == FileBrowserSortField.Name && !RemoteSortDescending;
    public bool IsRemoteSortNameDesc => RemoteSortField == FileBrowserSortField.Name && RemoteSortDescending;
    public bool IsRemoteSortExtensionAsc => RemoteSortField == FileBrowserSortField.Extension && !RemoteSortDescending;
    public bool IsRemoteSortExtensionDesc => RemoteSortField == FileBrowserSortField.Extension && RemoteSortDescending;
    public bool IsRemoteSortModifiedAsc => RemoteSortField == FileBrowserSortField.ModifiedDate && !RemoteSortDescending;
    public bool IsRemoteSortModifiedDesc => RemoteSortField == FileBrowserSortField.ModifiedDate && RemoteSortDescending;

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
    [NotifyPropertyChangedFor(nameof(LocalTransferMenuHeader), nameof(RemoteTransferMenuHeader))]
    public partial bool IsTransferring { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasQueuedTransfers), nameof(QueuedTransfersBadgeText))]
    public partial int QueuedTransferCount { get; set; }

    public bool HasQueuedTransfers => QueuedTransferCount > 0;

    public string QueuedTransfersBadgeText => QueuedTransferCount == 1 ? "+1 queued" : $"+{QueuedTransferCount} queued";

    public string LocalTransferMenuHeader => IsTransferring ? "Queue Transfer" : "Transfer";

    public string RemoteTransferMenuHeader => IsTransferring ? "Queue Transfer" : "Transfer";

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

        await _browseLock.WaitAsync();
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
            _lastBrowseProbeUtc = DateTimeOffset.UtcNow;
            RemotePath = string.IsNullOrWhiteSpace(client.WorkingDirectory) ? "/" : client.WorkingDirectory;
            IsConnected = true;
            IsConnecting = false;
            StatusText = "SFTP Ready";
            _stateChangedCallback?.Invoke(SessionState.Connected, string.Empty);
            StartBrowseProbeTimer();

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
            _browseLock.Release();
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
    private void SetLocalSort(string? mode)
    {
        if (!TryParseSortMode(mode, out var field, out var descending))
        {
            return;
        }

        LocalSortField = field;
        LocalSortDescending = descending;
        ApplySortToCollection(LocalEntries, field, descending, entry => SelectedLocalEntry = entry, SelectedLocalEntry);
    }

    [RelayCommand]
    private void SetRemoteSort(string? mode)
    {
        if (!TryParseSortMode(mode, out var field, out var descending))
        {
            return;
        }

        RemoteSortField = field;
        RemoteSortDescending = descending;
        ApplySortToCollection(RemoteEntries, field, descending, entry => SelectedRemoteEntry = entry, SelectedRemoteEntry);
    }

    private static bool TryParseSortMode(string? mode, out FileBrowserSortField field, out bool descending)
    {
        switch (mode)
        {
            case "NameAsc":
                field = FileBrowserSortField.Name;
                descending = false;
                return true;
            case "NameDesc":
                field = FileBrowserSortField.Name;
                descending = true;
                return true;
            case "ExtensionAsc":
                field = FileBrowserSortField.Extension;
                descending = false;
                return true;
            case "ExtensionDesc":
                field = FileBrowserSortField.Extension;
                descending = true;
                return true;
            case "ModifiedAsc":
                field = FileBrowserSortField.ModifiedDate;
                descending = false;
                return true;
            case "ModifiedDesc":
                field = FileBrowserSortField.ModifiedDate;
                descending = true;
                return true;
            default:
                field = FileBrowserSortField.Name;
                descending = false;
                return false;
        }
    }

    private static void ApplySortToCollection(
        ObservableCollection<FileBrowserEntry> collection,
        FileBrowserSortField field,
        bool descending,
        Action<FileBrowserEntry?> restoreSelection,
        FileBrowserEntry? previousSelection)
    {
        if (collection.Count == 0)
        {
            return;
        }

        var selectedPath = previousSelection?.FullPath;
        var sorted = SftpTransferService.SortEntries(collection, field, descending);
        collection.Clear();
        FileBrowserEntry? match = null;
        foreach (var item in sorted)
        {
            collection.Add(item);
            if (selectedPath is not null && string.Equals(item.FullPath, selectedPath, StringComparison.Ordinal))
            {
                match = item;
            }
        }

        restoreSelection(match);
    }

    [RelayCommand]
    private void RefreshLocal()
    {
        ErrorMessage = string.Empty;
        try
        {
            var items = SftpTransferService.ListLocalDirectory(LocalPath, LocalSortField, LocalSortDescending);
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

        EnqueueUpload(entry);
        await Task.CompletedTask;
    }

    [RelayCommand]
    private async Task TransferLocalEntryAsync(FileBrowserEntry? entry)
    {
        if (entry is null || entry.IsParentLink)
        {
            return;
        }

        EnqueueUpload(entry);
        await Task.CompletedTask;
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
        if (!IsConnected && _sftpClient is null)
        {
            ErrorMessage = "SFTP session is not connected.";
            return;
        }

        await _browseLock.WaitAsync();
        try
        {
            ErrorMessage = string.Empty;
            var client = _sftpClient;
            if (client is null || !client.IsConnected)
            {
                client = await TrySilentReconnectBrowseClientLockedAsync().ConfigureAwait(false);
                if (client is null)
                {
                    ErrorMessage = "SFTP session is not connected.";
                    return;
                }
            }

            try
            {
                await RefreshRemoteInternalAsync(client, RemotePath, CancellationToken.None);
            }
            catch (Exception ex) when (IsTransportLossException(ex, client))
            {
                var reconnected = await TrySilentReconnectBrowseClientLockedAsync().ConfigureAwait(false);
                if (reconnected is null)
                {
                    throw;
                }
                await RefreshRemoteInternalAsync(reconnected, RemotePath, CancellationToken.None);
            }
        }
        catch (Exception ex)
        {
            ErrorMessage = $"Remote browse error: {ex.Message}";
        }
        finally
        {
            _browseLock.Release();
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

        EnqueueDownload(entry);
    }

    [RelayCommand]
    private async Task TransferRemoteEntryAsync(FileBrowserEntry? entry)
    {
        if (entry is null || entry.IsParentLink)
        {
            return;
        }

        EnqueueDownload(entry);
        await Task.CompletedTask;
    }

    [RelayCommand]
    private void CancelTransfer()
    {
        _currentTransferCts?.Cancel();
        TransferStatusText = "Canceling current transfer...";
    }

    [RelayCommand]
    private void RemoveQueuedTransfer(SftpTransferQueueItem? item)
    {
        if (item is null)
        {
            return;
        }

        bool removed;
        int remaining;
        lock (_queueSync)
        {
            removed = _pendingQueue.Remove(item);
            remaining = _pendingQueue.Count;
        }

        if (removed)
        {
            PostToUi(() =>
            {
                QueuedTransfers.Remove(item);
                QueuedTransferCount = remaining;
            });
        }
    }

    [RelayCommand]
    private void ClearTransferQueue()
    {
        lock (_queueSync)
        {
            _pendingQueue.Clear();
        }

        PostToUi(() =>
        {
            QueuedTransfers.Clear();
            QueuedTransferCount = 0;
        });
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
        await _browseLock.WaitAsync();
        try
        {
            var activeClient = _sftpClient;
            if (activeClient is null || !activeClient.IsConnected)
            {
                activeClient = await TrySilentReconnectBrowseClientLockedAsync().ConfigureAwait(false);
                if (activeClient is null)
                {
                    ErrorMessage = "SFTP session is not connected.";
                    return;
                }
            }

            try
            {
                await SftpTransferService.DeleteRemoteEntryAsync(activeClient, entry.FullPath, entry.IsDirectory, CancellationToken.None);
                await RefreshRemoteInternalAsync(activeClient, RemotePath, CancellationToken.None);
            }
            catch (Exception ex) when (IsTransportLossException(ex, activeClient))
            {
                var reconnected = await TrySilentReconnectBrowseClientLockedAsync().ConfigureAwait(false);
                if (reconnected is null)
                {
                    throw;
                }
                await SftpTransferService.DeleteRemoteEntryAsync(reconnected, entry.FullPath, entry.IsDirectory, CancellationToken.None);
                await RefreshRemoteInternalAsync(reconnected, RemotePath, CancellationToken.None);
            }

            TransferStatusText = $"Deleted remote {kind} '{entry.Name}'.";
        }
        catch (Exception ex)
        {
            ErrorMessage = $"Remote delete failed: {ex.Message}";
        }
        finally
        {
            _browseLock.Release();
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
        await _browseLock.WaitAsync();
        try
        {
            var activeClient = _sftpClient;
            if (activeClient is null || !activeClient.IsConnected)
            {
                activeClient = await TrySilentReconnectBrowseClientLockedAsync().ConfigureAwait(false);
                if (activeClient is null)
                {
                    ErrorMessage = "SFTP session is not connected.";
                    return;
                }
            }

            try
            {
                await SftpTransferService.RenameRemoteEntryAsync(activeClient, entry.FullPath, newName, CancellationToken.None);
                await RefreshRemoteInternalAsync(activeClient, RemotePath, CancellationToken.None);
            }
            catch (Exception ex) when (IsTransportLossException(ex, activeClient))
            {
                var reconnected = await TrySilentReconnectBrowseClientLockedAsync().ConfigureAwait(false);
                if (reconnected is null)
                {
                    throw;
                }
                await SftpTransferService.RenameRemoteEntryAsync(reconnected, entry.FullPath, newName, CancellationToken.None);
                await RefreshRemoteInternalAsync(reconnected, RemotePath, CancellationToken.None);
            }

            TransferStatusText = $"Renamed remote '{entry.Name}' to '{newName.Trim()}'.";
        }
        catch (Exception ex)
        {
            ErrorMessage = $"Remote rename failed: {ex.Message}";
        }
        finally
        {
            _browseLock.Release();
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
        await _browseLock.WaitAsync();
        try
        {
            var activeClient = _sftpClient;
            if (activeClient is null || !activeClient.IsConnected)
            {
                activeClient = await TrySilentReconnectBrowseClientLockedAsync().ConfigureAwait(false);
                if (activeClient is null)
                {
                    ErrorMessage = "SFTP session is not connected.";
                    return;
                }
            }

            try
            {
                await SftpTransferService.CreateRemoteDirectoryAsync(activeClient, RemotePath, folderName, CancellationToken.None);
                await RefreshRemoteInternalAsync(activeClient, RemotePath, CancellationToken.None);
            }
            catch (Exception ex) when (IsTransportLossException(ex, activeClient))
            {
                var reconnected = await TrySilentReconnectBrowseClientLockedAsync().ConfigureAwait(false);
                if (reconnected is null)
                {
                    throw;
                }
                await SftpTransferService.CreateRemoteDirectoryAsync(reconnected, RemotePath, folderName, CancellationToken.None);
                await RefreshRemoteInternalAsync(reconnected, RemotePath, CancellationToken.None);
            }

            TransferStatusText = $"Created remote folder '{folderName.Trim()}'.";
        }
        catch (Exception ex)
        {
            ErrorMessage = $"Create remote folder failed: {ex.Message}";
        }
        finally
        {
            _browseLock.Release();
        }
    }

    private void EnqueueUpload(FileBrowserEntry entry)
    {
        if (!IsConnected && _sftpClient is null)
        {
            ErrorMessage = "Connect SFTP before transferring files.";
            return;
        }

        var localDir = LocalPath;
        var remoteDir = RemotePath;
        var item = new SftpTransferQueueItem
        {
            IsUpload = true,
            IsDirectory = entry.IsDirectory,
            Name = entry.Name,
            SourcePath = entry.FullPath,
            DestinationPath = SftpTransferService.CombineRemotePath(remoteDir, entry.Name),
            SourceDirectory = localDir,
            DestinationDirectory = remoteDir,
            SizeBytes = entry.SizeBytes
        };

        EnqueueTransferItem(item);
    }

    private void EnqueueDownload(FileBrowserEntry entry)
    {
        if (!IsConnected && _sftpClient is null)
        {
            ErrorMessage = "Connect SFTP before transferring files.";
            return;
        }

        var localDir = LocalPath;
        if (string.Equals(localDir, SftpTransferService.WindowsDrivesRoot, StringComparison.Ordinal))
        {
            ErrorMessage = "Open a drive/folder in the local pane before downloading.";
            return;
        }

        var remoteDir = RemotePath;
        var item = new SftpTransferQueueItem
        {
            IsUpload = false,
            IsDirectory = entry.IsDirectory,
            Name = entry.Name,
            SourcePath = entry.FullPath,
            DestinationPath = Path.Combine(localDir, entry.Name),
            SourceDirectory = remoteDir,
            DestinationDirectory = localDir,
            SizeBytes = entry.SizeBytes
        };

        EnqueueTransferItem(item);
    }

    private void EnqueueTransferItem(SftpTransferQueueItem item)
    {
        ErrorMessage = string.Empty;

        bool shouldStartWorker;
        int queueCount;
        lock (_queueSync)
        {
            _pendingQueue.Add(item);
            queueCount = _pendingQueue.Count;
            shouldStartWorker = !_isQueueWorkerRunning;
            if (shouldStartWorker)
            {
                _isQueueWorkerRunning = true;
                _queueCts?.Dispose();
                _queueCts = new CancellationTokenSource();
            }
        }

        PostToUi(() =>
        {
            QueuedTransfers.Add(item);
            QueuedTransferCount = queueCount;
            if (!shouldStartWorker || IsTransferring)
            {
                TransferStatusText = $"Queued '{item.Name}' ({queueCount} in queue).";
            }
        });

        if (shouldStartWorker)
        {
            _ = ProcessTransferQueueAsync();
        }
    }

    private async Task ProcessTransferQueueAsync()
    {
        try
        {
            while (!_disposed)
            {
                SftpTransferQueueItem? nextItem;
                int remainingAfterDequeue;
                CancellationToken queueToken;

                lock (_queueSync)
                {
                    if (_queueCts is null || _queueCts.IsCancellationRequested || _pendingQueue.Count == 0)
                    {
                        break;
                    }

                    nextItem = _pendingQueue[0];
                    _pendingQueue.RemoveAt(0);
                    remainingAfterDequeue = _pendingQueue.Count;
                    queueToken = _queueCts.Token;
                }

                await _uiDispatcher.InvokeAsync(() =>
                {
                    QueuedTransfers.Remove(nextItem);
                    QueuedTransferCount = remainingAfterDequeue;
                    _activeTransferItem = nextItem;
                    _transferStopwatch = Stopwatch.StartNew();
                    IsUploadTransfer = nextItem.IsUpload;
                    HasSegmentedProgress = false;
                    SegmentProgressItems.Clear();
                    IsTransferring = true;
                    TransferProgressPercent = 0;
                    TransferDirectionTitle = nextItem.IsUpload
                        ? (nextItem.IsDirectory ? "Uploading batch" : "Uploading file")
                        : (nextItem.IsDirectory ? "Downloading batch" : "Downloading file");
                    TransferBatchBadge = nextItem.IsDirectory ? "Preparing files..." : "1 of 1 files";
                    TransferRouteSummary = nextItem.RouteSummary;
                    TransferCurrentFileName = nextItem.Name;
                    TransferMetricsText = nextItem.IsUpload ? "Starting upload..." : "Starting download...";
                    TransferCompactStatus = nextItem.IsUpload
                        ? $"Uploading: {nextItem.Name} • 0%"
                        : $"Downloading: {nextItem.Name} • 0%";
                    TransferStatusText = nextItem.IsUpload
                        ? $"Preparing upload: {nextItem.Name}..."
                        : $"Preparing download: {nextItem.Name}...";
                }).ConfigureAwait(false);

                using var itemCts = CancellationTokenSource.CreateLinkedTokenSource(queueToken);
                _currentTransferCts = itemCts;

                var progress = new Progress<TransferProgressInfo>(OnTransferProgress);
                var usedDedicatedClient = false;

                try
                {
                    var transferClient = await EnsureDedicatedTransferClientAsync(itemCts.Token).ConfigureAwait(false);
                    if (transferClient is not null)
                    {
                        usedDedicatedClient = true;
                        await ExecuteTransferItemAsync(transferClient, nextItem, progress, itemCts.Token).ConfigureAwait(false);
                    }
                    else
                    {
                        // Fallback when server restricts concurrent sessions or requires interactive auth.
                        await _browseLock.WaitAsync(itemCts.Token).ConfigureAwait(false);
                        try
                        {
                            var browseClient = _sftpClient;
                            if (browseClient is null || !browseClient.IsConnected)
                            {
                                browseClient = await TrySilentReconnectBrowseClientLockedAsync().ConfigureAwait(false);
                            }
                            if (browseClient is null || !browseClient.IsConnected)
                            {
                                throw new SshConnectionException("SFTP session is not connected.");
                            }

                            await ExecuteTransferItemAsync(browseClient, nextItem, progress, itemCts.Token).ConfigureAwait(false);
                        }
                        finally
                        {
                            _browseLock.Release();
                        }
                    }

                    // Refresh the relevant pane if the user is still viewing the transfer destination folder.
                    if (nextItem.IsUpload)
                    {
                        var destDir = nextItem.DestinationDirectory;
                        PostToUi(() => TransferStatusText = nextItem.IsDirectory
                            ? $"Uploaded folder '{nextItem.Name}' to {destDir}"
                            : $"Uploaded '{nextItem.Name}' to {destDir}");

                        if (string.Equals(RemotePath, destDir, StringComparison.Ordinal))
                        {
                            await TryRefreshRemoteAfterTransferAsync(destDir).ConfigureAwait(false);
                        }
                    }
                    else
                    {
                        var destDir = nextItem.DestinationDirectory;
                        PostToUi(() =>
                        {
                            TransferStatusText = nextItem.IsDirectory
                                ? $"Downloaded folder '{nextItem.Name}' to {destDir}"
                                : $"Downloaded '{nextItem.Name}' to {destDir}";

                            if (string.Equals(LocalPath, destDir, StringComparison.OrdinalIgnoreCase))
                            {
                                RefreshLocal();
                            }
                        });
                    }
                }
                catch (OperationCanceledException)
                {
                    if (usedDedicatedClient)
                    {
                        DisposeTransferClient();
                    }
                    PostToUi(() => TransferStatusText = nextItem.IsUpload ? "Upload canceled." : "Download canceled.");
                }
                catch (Exception ex)
                {
                    if (usedDedicatedClient)
                    {
                        DisposeTransferClient();
                    }
                    var verb = nextItem.IsUpload ? "Upload" : "Download";
                    PostToUi(() =>
                    {
                        ErrorMessage = $"{verb} failed: {ex.Message}";
                        TransferStatusText = $"{verb} failed.";
                    });
                }
                finally
                {
                    _transferStopwatch?.Stop();
                    _currentTransferCts = null;
                    _activeTransferItem = null;
                }
            }
        }
        finally
        {
            CancellationTokenSource? ctsToDispose;
            lock (_queueSync)
            {
                _isQueueWorkerRunning = false;
                ctsToDispose = _queueCts;
                _queueCts = null;
            }
            ctsToDispose?.Dispose();

            DisposeTransferClient();

            PostToUi(() =>
            {
                IsTransferring = false;
                HasSegmentedProgress = false;
                SegmentProgressItems.Clear();
                TransferCompactStatus = string.Empty;
            });
        }
    }

    private async Task<SftpClient?> EnsureDedicatedTransferClientAsync(CancellationToken ct)
    {
        var existing = _transferClient;
        if (existing is not null && existing.IsConnected)
        {
            return existing;
        }

        DisposeTransferClient();
        try
        {
            var client = await _connectionManager.AcquireSftpClientAsync(
                _profile,
                _cachedPassword,
                ct,
                promptCallback: static (_, _) => Task.FromResult<string?>(null)).ConfigureAwait(false);
            if (!client.IsConnected)
            {
                try { client.Dispose(); } catch { }
                return null;
            }

            _transferClient = client;
            return client;
        }
        catch
        {
            return null;
        }
    }

    private async Task ExecuteTransferItemAsync(
        SftpClient client,
        SftpTransferQueueItem item,
        IProgress<TransferProgressInfo> progress,
        CancellationToken ct)
    {
        if (item.IsUpload)
        {
            if (item.IsDirectory)
            {
                await SftpTransferService.UploadDirectoryAsync(
                    client,
                    item.SourcePath,
                    item.DestinationPath,
                    progress,
                    ct).ConfigureAwait(false);
            }
            else
            {
                await SftpTransferService.UploadFileAsync(
                    client,
                    item.SourcePath,
                    item.DestinationPath,
                    progress,
                    ct).ConfigureAwait(false);
            }
        }
        else
        {
            var settings = _settingsProvider();
            var segmentedOptions = new SftpTransferService.SegmentedDownloadOptions(
                settings.SegmentedSftpDownloadsEnabled,
                settings.SegmentedSftpMinFileSizeMb,
                settings.SegmentedSftpSegmentCount,
                workerCt => _connectionManager.AcquireSftpClientAsync(
                    _profile,
                    _cachedPassword,
                    workerCt,
                    promptCallback: static (_, _) => Task.FromResult<string?>(null)));

            if (item.IsDirectory)
            {
                await SftpTransferService.DownloadDirectoryAsync(
                    client,
                    item.SourcePath,
                    item.DestinationPath,
                    progress,
                    ct,
                    segmentedOptions).ConfigureAwait(false);
            }
            else
            {
                await SftpTransferService.DownloadFileAsync(
                    client,
                    item.SourcePath,
                    item.SizeBytes,
                    item.DestinationPath,
                    segmentedOptions,
                    progress,
                    ct).ConfigureAwait(false);
            }
        }
    }

    private async Task TryRefreshRemoteAfterTransferAsync(string expectedPath)
    {
        if (!_browseLock.Wait(0))
        {
            return;
        }

        try
        {
            var client = _sftpClient;
            if (client is not null && client.IsConnected && string.Equals(RemotePath, expectedPath, StringComparison.Ordinal))
            {
                await RefreshRemoteInternalAsync(client, expectedPath, CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch
        {
            // Best-effort refresh after upload completes.
        }
        finally
        {
            _browseLock.Release();
        }
    }

    private void DisposeTransferClient()
    {
        var client = Interlocked.Exchange(ref _transferClient, null);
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
                // Ignore transfer client teardown errors.
            }
        }
    }

    private void PostToUi(Action action)
    {
        if (_uiDispatcher.CheckAccess())
        {
            action();
        }
        else
        {
            _uiDispatcher.Post(action);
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
            if (_activeTransferItem is { } activeItem)
            {
                TransferRouteSummary = activeItem.RouteSummary;
            }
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
        var items = await SftpTransferService.ListRemoteDirectoryAsync(client, path, ct, RemoteSortField, RemoteSortDescending)
            .ConfigureAwait(false);
        var remoteFree = await SftpTransferService.TryGetRemoteFreeSpaceBytesAsync(client, path, ct).ConfigureAwait(false);
        _lastBrowseProbeUtc = DateTimeOffset.UtcNow;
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

    private void StartBrowseProbeTimer()
    {
        if (_disposed)
        {
            return;
        }

        _lastBrowseTimerTickUtc = DateTimeOffset.UtcNow;
        _lastBrowseProbeUtc = DateTimeOffset.UtcNow;
        try
        {
            _browseProbeTimer.Change(BrowseHealthTickInterval, BrowseHealthTickInterval);
        }
        catch (ObjectDisposedException) { }
    }

    private void StopBrowseProbeTimer()
    {
        try
        {
            _browseProbeTimer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }
        catch (ObjectDisposedException) { }
    }

    private void OnBrowseProbeTimerTick(object? state)
    {
        if (_disposed || !IsConnected || IsConnecting || Interlocked.CompareExchange(ref _browseProbeInProgress, 1, 0) != 0)
        {
            return;
        }

        var nowUtc = DateTimeOffset.UtcNow;
        var wallElapsed = nowUtc - _lastBrowseTimerTickUtc;
        _lastBrowseTimerTickUtc = nowUtc;
        var systemResumed = wallElapsed >= SleepResumeWallClockThreshold;

        if (!systemResumed && (nowUtc - _lastBrowseProbeUtc < BrowseProbeInterval))
        {
            Volatile.Write(ref _browseProbeInProgress, 0);
            return;
        }

        _ = ProbeBrowseClientAsync();
    }

    private async Task ProbeBrowseClientAsync()
    {
        try
        {
            if (_disposed || !IsConnected || IsConnecting)
            {
                return;
            }

            if (!_browseLock.Wait(0))
            {
                return;
            }

            try
            {
                var client = _sftpClient;
                if (client is null || !client.IsConnected)
                {
                    await TrySilentReconnectBrowseClientLockedAsync().ConfigureAwait(false);
                    return;
                }

                try
                {
#pragma warning disable CS0618
                    client.SendKeepAlive();
#pragma warning restore CS0618
                }
                catch
                {
                    await TrySilentReconnectBrowseClientLockedAsync().ConfigureAwait(false);
                    return;
                }

                var pathToProbe = string.IsNullOrWhiteSpace(RemotePath) ? "/" : RemotePath;
                using var probeCts = new CancellationTokenSource(BrowseProbeTimeout);
                var probeTask = Task.Run(() => client.ExistsAsync(pathToProbe, probeCts.Token));
                _ = probeTask.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);

                var completed = await Task.WhenAny(probeTask, Task.Delay(BrowseProbeTimeout)).ConfigureAwait(false);
                if (completed != probeTask)
                {
                    try { probeCts.Cancel(); } catch { }
                    await TrySilentReconnectBrowseClientLockedAsync().ConfigureAwait(false);
                    return;
                }

                try
                {
                    await probeTask.ConfigureAwait(false);
                    if (!client.IsConnected)
                    {
                        await TrySilentReconnectBrowseClientLockedAsync().ConfigureAwait(false);
                        return;
                    }
                    _lastBrowseProbeUtc = DateTimeOffset.UtcNow;
                }
                catch
                {
                    await TrySilentReconnectBrowseClientLockedAsync().ConfigureAwait(false);
                }
            }
            finally
            {
                _browseLock.Release();
            }
        }
        finally
        {
            Volatile.Write(ref _browseProbeInProgress, 0);
        }
    }

    private async Task<SftpClient?> TrySilentReconnectBrowseClientLockedAsync()
    {
        if (_disposed)
        {
            return null;
        }

        var oldClient = _sftpClient;
        _sftpClient = null;
        if (oldClient is not null)
        {
            try
            {
                if (oldClient.IsConnected)
                {
                    oldClient.Disconnect();
                }
                oldClient.Dispose();
            }
            catch { }
        }

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var reconnected = await _connectionManager.AcquireSftpClientAsync(
                _profile,
                _cachedPassword,
                cts.Token,
                promptCallback: static (_, _) => Task.FromResult<string?>(null)).ConfigureAwait(false);

            if (!reconnected.IsConnected)
            {
                try { reconnected.Dispose(); } catch { }
                throw new SshConnectionException("SFTP silent reconnect did not complete.");
            }

            _sftpClient = reconnected;
            _lastBrowseProbeUtc = DateTimeOffset.UtcNow;
            PostToUi(() =>
            {
                IsConnected = true;
                StatusText = "SFTP Ready";
                _stateChangedCallback?.Invoke(SessionState.Connected, string.Empty);
            });
            return reconnected;
        }
        catch
        {
            PostToUi(() =>
            {
                IsConnected = false;
                StatusText = "Reconnecting...";
            });
            return null;
        }
    }

    private static bool IsTransportLossException(Exception ex, SftpClient? client) =>
        client is null ||
        !client.IsConnected ||
        ex is SshConnectionException or SshOperationTimeoutException or SocketException or IOException or ObjectDisposedException;

    public void UpdateKeepAliveInterval(int keepAliveSeconds)
    {
        var normalized = SshConnectionManager.NormalizeKeepAliveSeconds(keepAliveSeconds);
        _profile.KeepAliveIntervalSeconds = normalized;

        ApplyKeepAliveToSftpClient(_sftpClient, normalized);
        ApplyKeepAliveToSftpClient(_transferClient, normalized);
    }

    private static void ApplyKeepAliveToSftpClient(SftpClient? client, int normalizedSeconds)
    {
        if (client is null)
        {
            return;
        }

        try
        {
            if (client.IsConnected)
            {
                client.KeepAliveInterval = SshConnectionManager.ResolveKeepAliveInterval(normalizedSeconds);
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
        StopBrowseProbeTimer();
        lock (_queueSync)
        {
            _pendingQueue.Clear();
            _queueCts?.Cancel();
        }
        _currentTransferCts?.Cancel();
        PostToUi(() =>
        {
            QueuedTransfers.Clear();
            QueuedTransferCount = 0;
        });

        DisposeTransferClient();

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
        try { _browseProbeTimer.Dispose(); } catch { }
        _queueCts?.Dispose();
        _browseLock.Dispose();
        GC.SuppressFinalize(this);
    }
}
