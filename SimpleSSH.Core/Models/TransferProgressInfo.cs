namespace SimpleSSH.Core.Models;

/// <summary>
/// Progress snapshot reported during SFTP single-file or recursive directory transfers.
/// </summary>
public sealed record TransferProgressInfo(
    string CurrentFileName,
    int CompletedFiles,
    int TotalFiles,
    long BytesTransferred,
    long TotalBytes,
    bool IsUpload,
    int ActiveSegments = 1,
    double[]? SegmentPercents = null)
{
    public double Percent => TotalBytes > 0
        ? Math.Clamp(BytesTransferred * 100.0 / TotalBytes, 0.0, 100.0)
        : (TotalFiles > 0 ? Math.Clamp(CompletedFiles * 100.0 / TotalFiles, 0.0, 100.0) : 0.0);
}
