namespace SimpleSSH.Core.Models;

/// <summary>
/// Represents a file discovered during a folder sync scan with a normalized forward-slash relative path.
/// </summary>
public sealed record SyncFileEntry(
    string RelativePath,
    string FullPath,
    long SizeBytes);

/// <summary>
/// Represents a directory discovered during a folder sync scan with a normalized forward-slash relative path.
/// </summary>
public sealed record SyncDirectoryEntry(
    string RelativePath,
    string FullPath);

/// <summary>
/// Represents a missing or size-mismatched file that needs to be transferred during folder sync.
/// </summary>
public sealed record SyncFileTransferItem(
    string RelativePath,
    string SourcePath,
    string DestinationPath,
    long SizeBytes);

/// <summary>
/// Computed difference plan for synchronizing a source folder tree to a destination folder tree.
/// </summary>
public sealed record SftpFolderSyncPlan(
    bool IsUpload,
    string SourceRoot,
    string DestinationRoot,
    IReadOnlyList<string> DirectoriesToCreate,
    IReadOnlyList<SyncFileTransferItem> FilesToTransfer,
    IReadOnlyList<SyncFileEntry> FilesToDelete,
    IReadOnlyList<SyncDirectoryEntry> DirectoriesToDelete,
    int UnchangedFileCount)
{
    public bool HasDeletes => FilesToDelete.Count > 0 || DirectoriesToDelete.Count > 0;

    public bool HasChanges => DirectoriesToCreate.Count > 0 || FilesToTransfer.Count > 0 || HasDeletes;

    public long TotalTransferBytes => FilesToTransfer.Sum(f => f.SizeBytes);
}

/// <summary>
/// Summary of operations performed when executing an <see cref="SftpFolderSyncPlan"/>.
/// </summary>
public sealed record SftpFolderSyncResult(
    int TransferredFiles,
    int DeletedFiles,
    int DeletedDirectories,
    int UnchangedFiles,
    int SkippedDeleteFiles);
