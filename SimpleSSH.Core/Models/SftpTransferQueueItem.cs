namespace SimpleSSH.Core.Models;

/// <summary>
/// Represents a queued SFTP upload or download item with snapshotted source and destination paths.
/// </summary>
public sealed class SftpTransferQueueItem
{
    private static readonly string[] ByteUnits = ["KB", "MB", "GB", "TB"];

    public Guid Id { get; } = Guid.NewGuid();

    public required bool IsUpload { get; init; }

    public required bool IsDirectory { get; init; }

    public required string Name { get; init; }

    public required string SourcePath { get; init; }

    public required string DestinationPath { get; init; }

    public required string SourceDirectory { get; init; }

    public required string DestinationDirectory { get; init; }

    public long SizeBytes { get; init; }

    public SftpFolderSyncPlan? SyncPlan { get; init; }

    public bool DeleteExtraEntries { get; init; }

    public bool IsSync => SyncPlan is not null;

    public string DirectionLabel => IsSync
        ? (IsUpload ? "Sync → Remote" : "Sync → Local")
        : (IsUpload ? "Upload" : "Download");

    public string RouteSummary => $"{SourceDirectory} → {DestinationDirectory}";

    public string SizeDisplay => IsSync
        ? (SizeBytes > 0 ? FormatBytes(SizeBytes) : "<SYNC>")
        : (IsDirectory ? "<DIR>" : FormatBytes(SizeBytes));

    private static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        double value = bytes;
        var idx = -1;
        while (value >= 1024 && idx < ByteUnits.Length - 1)
        {
            value /= 1024;
            idx++;
        }
        return $"{value:0.#} {ByteUnits[idx]}";
    }
}
