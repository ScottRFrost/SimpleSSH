namespace SimpleSSH.Core.Models;

/// <summary>
/// Sort field options for local and remote SFTP file browser panes.
/// </summary>
public enum FileBrowserSortField
{
    Name,
    Extension,
    ModifiedDate
}

/// <summary>
/// Represents a file or folder item displayed in the local or remote SFTP pane.
/// </summary>
public sealed class FileBrowserEntry
{
    public string Name { get; set; } = string.Empty;

    public string FullPath { get; set; } = string.Empty;

    public bool IsDirectory { get; set; }

    public bool IsParentLink { get; set; }

    public bool IsFolder => IsDirectory && !IsParentLink;

    public bool IsFile => !IsDirectory && !IsParentLink;

    public long SizeBytes { get; set; }

    public DateTimeOffset LastModified { get; set; }

    public string Permissions { get; set; } = string.Empty;

    public string IconGlyph => IsParentLink ? "⬆" : (IsDirectory ? "📁" : "📄");

    public string SizeDisplay => IsDirectory ? "<DIR>" : FormatBytes(SizeBytes);

    public string ModifiedDisplay => IsParentLink || LastModified == default
        ? string.Empty
        : LastModified.LocalDateTime.ToString("yyyy-MM-dd HH:mm");

    public string TransferActionLabel => IsDirectory ? "Transfer Entire Folder" : "Transfer File";

    private static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        double value = bytes;
        string[] units = ["KB", "MB", "GB", "TB"];
        var idx = -1;
        while (value >= 1024 && idx < units.Length - 1)
        {
            value /= 1024;
            idx++;
        }
        return $"{value:0.#} {units[idx]}";
    }
}
