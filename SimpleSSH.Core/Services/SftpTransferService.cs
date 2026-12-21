using System.Buffers;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;
using Renci.SshNet;
using Renci.SshNet.Common;
using Renci.SshNet.Sftp;
using SimpleSSH.Core.Models;

namespace SimpleSSH.Core.Services;

/// <summary>
/// Provides local filesystem & remote SFTP directory listing and recursive file/folder transfers.
/// </summary>
public static class SftpTransferService
{
    public const string WindowsDrivesRoot = "__COMPUTER__";

    public const long DefaultMinSegmentBytes = 65536;

    [SupportedOSPlatform("windows")]
    private static class WindowsNativeMethods
    {
        public static readonly Guid DownloadsKnownFolderId = new("374DE290-123F-4565-9164-39C4925E467B");

        [DllImport("shell32.dll", ExactSpelling = true)]
        public static extern int SHGetKnownFolderPath(ref Guid rfid, uint dwFlags, IntPtr hToken, out IntPtr ppszPath);
    }

    public static string GetDefaultLocalDirectory()
    {
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        string? downloads = null;
        if (OperatingSystem.IsWindows())
        {
            downloads = TryGetWindowsDownloadsFolder(userProfile);
        }
        else if (OperatingSystem.IsMacOS())
        {
            downloads = TryGetMacOsDownloadsFolder(userProfile);
        }
        else if (OperatingSystem.IsLinux() && !OperatingSystem.IsAndroid())
        {
            downloads = TryGetLinuxDownloadsFolder(userProfile);
        }

        if (!string.IsNullOrWhiteSpace(downloads) && Directory.Exists(downloads))
        {
            return downloads;
        }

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

    [SupportedOSPlatform("windows")]
    private static string? TryGetWindowsDownloadsFolder(string? userProfile)
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        var folderId = WindowsNativeMethods.DownloadsKnownFolderId;
        IntPtr ppszPath = IntPtr.Zero;
        try
        {
            var hr = WindowsNativeMethods.SHGetKnownFolderPath(ref folderId, 0, IntPtr.Zero, out ppszPath);
            if (hr == 0 && ppszPath != IntPtr.Zero)
            {
                var knownPath = Marshal.PtrToStringUni(ppszPath);
                if (!string.IsNullOrWhiteSpace(knownPath) && Directory.Exists(knownPath))
                {
                    return knownPath;
                }
            }
        }
        catch
        {
            // Fall back to UserProfile\Downloads if shell32 lookup fails.
        }
        finally
        {
            if (ppszPath != IntPtr.Zero)
            {
                Marshal.FreeCoTaskMem(ppszPath);
            }
        }

        if (!string.IsNullOrWhiteSpace(userProfile))
        {
            var fallback = Path.Combine(userProfile, "Downloads");
            if (Directory.Exists(fallback))
            {
                return fallback;
            }
        }

        return null;
    }

    [SupportedOSPlatform("macos")]
    private static string? TryGetMacOsDownloadsFolder(string? userProfile)
    {
        if (!OperatingSystem.IsMacOS())
        {
            return null;
        }

        var home = !string.IsNullOrWhiteSpace(userProfile)
            ? userProfile
            : Environment.GetEnvironmentVariable("HOME");
        if (string.IsNullOrWhiteSpace(home))
        {
            return null;
        }

        var downloads = Path.Combine(home, "Downloads");
        return Directory.Exists(downloads) ? downloads : null;
    }

    [SupportedOSPlatform("linux")]
    private static string? TryGetLinuxDownloadsFolder(string? userProfile)
    {
        if (!OperatingSystem.IsLinux() || OperatingSystem.IsAndroid())
        {
            return null;
        }

        var home = !string.IsNullOrWhiteSpace(userProfile)
            ? userProfile
            : Environment.GetEnvironmentVariable("HOME");

        var xdgEnv = Environment.GetEnvironmentVariable("XDG_DOWNLOAD_DIR");
        if (!string.IsNullOrWhiteSpace(xdgEnv))
        {
            var expanded = ExpandUnixHomePath(xdgEnv.Trim(), home);
            if (!string.IsNullOrWhiteSpace(expanded) && Path.IsPathRooted(expanded) && Directory.Exists(expanded))
            {
                return expanded;
            }
        }

        if (!string.IsNullOrWhiteSpace(home))
        {
            try
            {
                var configHome = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
                if (string.IsNullOrWhiteSpace(configHome))
                {
                    configHome = Path.Combine(home, ".config");
                }

                var userDirsFile = Path.Combine(configHome, "user-dirs.dirs");
                if (File.Exists(userDirsFile))
                {
                    var parsed = TryParseXdgDownloadDir(File.ReadLines(userDirsFile), home);
                    if (!string.IsNullOrWhiteSpace(parsed) && Path.IsPathRooted(parsed) && Directory.Exists(parsed))
                    {
                        return parsed;
                    }
                }
            }
            catch
            {
                // Fall back to ~/Downloads if reading XDG config fails.
            }

            var fallback = Path.Combine(home, "Downloads");
            if (Directory.Exists(fallback))
            {
                return fallback;
            }
        }

        return null;
    }

    public static string? TryParseXdgDownloadDir(IEnumerable<string> lines, string? homeDir)
    {
        ArgumentNullException.ThrowIfNull(lines);

        const string prefix = "XDG_DOWNLOAD_DIR=";
        foreach (var rawLine in lines)
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line[0] == '#')
            {
                continue;
            }

            if (!line.StartsWith(prefix, StringComparison.Ordinal))
            {
                continue;
            }

            var value = line[prefix.Length..].Trim();
            if (value.Length >= 2 &&
                ((value[0] == '"' && value[^1] == '"') || (value[0] == '\'' && value[^1] == '\'')))
            {
                value = value[1..^1];
            }

            value = value.Replace("\\\"", "\"", StringComparison.Ordinal)
                         .Replace("\\\\", "\\", StringComparison.Ordinal);

            var expanded = ExpandUnixHomePath(value, homeDir);
            if (!string.IsNullOrWhiteSpace(expanded))
            {
                return expanded;
            }
        }

        return null;
    }

    private static string? ExpandUnixHomePath(string value, string? homeDir)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(homeDir))
        {
            var cleanHome = homeDir.TrimEnd('/');
            if (string.Equals(value, "$HOME", StringComparison.Ordinal) ||
                string.Equals(value, "${HOME}", StringComparison.Ordinal) ||
                string.Equals(value, "~", StringComparison.Ordinal))
            {
                return homeDir;
            }

            if (value.StartsWith("$HOME/", StringComparison.Ordinal))
            {
                return $"{cleanHome}/{value[6..]}";
            }

            if (value.StartsWith("${HOME}/", StringComparison.Ordinal))
            {
                return $"{cleanHome}/{value[8..]}";
            }

            if (value.StartsWith("~/", StringComparison.Ordinal))
            {
                return $"{cleanHome}/{value[2..]}";
            }
        }

        return value;
    }

    public static string GetSortExtension(string? fileName)
    {
        if (string.IsNullOrEmpty(fileName))
        {
            return string.Empty;
        }

        var lastDot = fileName.LastIndexOf('.');
        if (lastDot <= 0 || lastDot == fileName.Length - 1)
        {
            return string.Empty;
        }

        return fileName[(lastDot + 1)..];
    }

    public static List<FileBrowserEntry> SortEntries(
        IEnumerable<FileBrowserEntry> entries,
        FileBrowserSortField sortField,
        bool descending)
    {
        var parentLinks = new List<FileBrowserEntry>();
        var directories = new List<FileBrowserEntry>();
        var files = new List<FileBrowserEntry>();

        foreach (var entry in entries)
        {
            if (entry.IsParentLink)
            {
                parentLinks.Add(entry);
            }
            else if (entry.IsDirectory)
            {
                directories.Add(entry);
            }
            else
            {
                files.Add(entry);
            }
        }

        IEnumerable<FileBrowserEntry> sortedDirs = sortField switch
        {
            FileBrowserSortField.ModifiedDate => descending
                ? directories.OrderByDescending(d => d.LastModified).ThenBy(d => d.Name, StringComparer.OrdinalIgnoreCase)
                : directories.OrderBy(d => d.LastModified).ThenBy(d => d.Name, StringComparer.OrdinalIgnoreCase),
            _ => descending
                ? directories.OrderByDescending(d => d.Name, StringComparer.OrdinalIgnoreCase)
                : directories.OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase)
        };

        IEnumerable<FileBrowserEntry> sortedFiles = sortField switch
        {
            FileBrowserSortField.Extension => descending
                ? files.OrderByDescending(f => GetSortExtension(f.Name), StringComparer.OrdinalIgnoreCase)
                    .ThenBy(f => f.Name, StringComparer.OrdinalIgnoreCase)
                : files.OrderBy(f => GetSortExtension(f.Name), StringComparer.OrdinalIgnoreCase)
                    .ThenBy(f => f.Name, StringComparer.OrdinalIgnoreCase),
            FileBrowserSortField.ModifiedDate => descending
                ? files.OrderByDescending(f => f.LastModified).ThenBy(f => f.Name, StringComparer.OrdinalIgnoreCase)
                : files.OrderBy(f => f.LastModified).ThenBy(f => f.Name, StringComparer.OrdinalIgnoreCase),
            _ => descending
                ? files.OrderByDescending(f => f.Name, StringComparer.OrdinalIgnoreCase)
                : files.OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase)
        };

        var result = new List<FileBrowserEntry>(parentLinks.Count + directories.Count + files.Count);
        result.AddRange(parentLinks);
        result.AddRange(sortedDirs);
        result.AddRange(sortedFiles);
        return result;
    }

    public readonly record struct ByteRangeSegment(int Index, long Offset, long Length);

    public sealed record SegmentedDownloadOptions(
        bool Enabled,
        int MinFileSizeMb,
        int SegmentCount,
        Func<CancellationToken, Task<SftpClient>> AcquireWorkerClientAsync);

    public static List<ByteRangeSegment> ComputeSegments(
        long totalBytes,
        int requestedSegments,
        long minSegmentBytes = DefaultMinSegmentBytes)
    {
        if (totalBytes <= 0)
        {
            return [];
        }

        var safeMinSegment = Math.Max(1L, minSegmentBytes);
        var maxBySize = (int)Math.Max(1L, totalBytes / safeMinSegment);
        var actualCount = Math.Clamp(requestedSegments, 1, Math.Min(32, maxBySize));

        var baseLen = totalBytes / actualCount;
        var remainder = totalBytes % actualCount;
        var result = new List<ByteRangeSegment>(actualCount);
        long offset = 0;

        for (var i = 0; i < actualCount; i++)
        {
            var len = baseLen + (i < remainder ? 1L : 0L);
            result.Add(new ByteRangeSegment(i, offset, len));
            offset += len;
        }

        return result;
    }

    public static bool ShouldUseSegmentedDownload(
        long remoteSizeBytes,
        bool enabled,
        int minFileSizeMb,
        int segmentCount)
    {
        if (!enabled || segmentCount <= 1 || remoteSizeBytes < 2L * DefaultMinSegmentBytes)
        {
            return false;
        }

        var thresholdBytes = Math.Max(1L, minFileSizeMb) * 1024L * 1024L;
        return remoteSizeBytes >= thresholdBytes;
    }

    public static async Task DownloadSegmentsToFileAsync(
        long totalBytes,
        int workerCount,
        Func<int, long, long, CancellationToken, Task<Stream>> openSegmentStreamAsync,
        string localFilePath,
        string displayFileName,
        int completedFilesBefore,
        int totalFiles,
        long completedBytesBefore,
        long batchTotalBytes,
        IProgress<TransferProgressInfo>? progress,
        CancellationToken cancellationToken)
    {
        var segments = ComputeSegments(totalBytes, workerCount);
        if (segments.Count == 0)
        {
            throw new InvalidOperationException("Cannot run segmented download on an empty file.");
        }

        var parentDir = Path.GetDirectoryName(localFilePath);
        if (!string.IsNullOrEmpty(parentDir))
        {
            Directory.CreateDirectory(parentDir);
        }

        var tempPath = $"{localFilePath}.{Guid.NewGuid():N}.simplessh.part";
        long fileBytesDownloaded = 0;
        var segmentDownloaded = new long[segments.Count];
        var lastProgressTick = Environment.TickCount64;
        var progressLock = new object();

        void ReportThrottled(bool force)
        {
            if (progress is null)
            {
                return;
            }

            var now = Environment.TickCount64;
            lock (progressLock)
            {
                if (!force && now - lastProgressTick < 50)
                {
                    return;
                }
                lastProgressTick = now;
            }

            var currentFileBytes = Math.Clamp(Interlocked.Read(ref fileBytesDownloaded), 0L, totalBytes);
            var segPercents = new double[segments.Count];
            for (var s = 0; s < segments.Count; s++)
            {
                var len = segments[s].Length;
                var done = Math.Clamp(Volatile.Read(ref segmentDownloaded[s]), 0L, len);
                segPercents[s] = len > 0 ? Math.Clamp(done * 100.0 / len, 0.0, 100.0) : 100.0;
            }

            progress.Report(new TransferProgressInfo(
                displayFileName,
                completedFilesBefore,
                totalFiles,
                completedBytesBefore + currentFileBytes,
                batchTotalBytes,
                IsUpload: false,
                ActiveSegments: segments.Count,
                SegmentPercents: segPercents));
        }

        try
        {
            ReportThrottled(force: true);

            using (var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            using (SafeFileHandle handle = File.OpenHandle(
                tempPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                FileOptions.Asynchronous | FileOptions.RandomAccess,
                preallocationSize: totalBytes))
            {
                RandomAccess.SetLength(handle, totalBytes);

                var tasks = new Task[segments.Count];
                for (var i = 0; i < segments.Count; i++)
                {
                    var seg = segments[i];
                    tasks[i] = Task.Run(async () =>
                    {
                        try
                        {
                            await using var remoteStream = await openSegmentStreamAsync(
                                    seg.Index,
                                    seg.Offset,
                                    seg.Length,
                                    linkedCts.Token)
                                .ConfigureAwait(false);

                            const int chunkSize = 262144;
                            var rented = ArrayPool<byte>.Shared.Rent(chunkSize);
                            try
                            {
                                long segmentBytesRead = 0;
                                while (segmentBytesRead < seg.Length)
                                {
                                    linkedCts.Token.ThrowIfCancellationRequested();
                                    var toRead = (int)Math.Min(chunkSize, seg.Length - segmentBytesRead);
                                    var read = await remoteStream.ReadAsync(rented.AsMemory(0, toRead), linkedCts.Token)
                                        .ConfigureAwait(false);
                                    if (read == 0)
                                    {
                                        throw new EndOfStreamException(
                                            $"Segment {seg.Index} ended unexpectedly at {segmentBytesRead}/{seg.Length} bytes.");
                                    }

                                    await RandomAccess.WriteAsync(
                                            handle,
                                            rented.AsMemory(0, read),
                                            seg.Offset + segmentBytesRead,
                                            linkedCts.Token)
                                        .ConfigureAwait(false);

                                    segmentBytesRead += read;
                                    Volatile.Write(ref segmentDownloaded[seg.Index], segmentBytesRead);
                                    Interlocked.Add(ref fileBytesDownloaded, read);
                                    ReportThrottled(force: false);
                                }
                            }
                            finally
                            {
                                ArrayPool<byte>.Shared.Return(rented);
                            }
                        }
                        catch
                        {
                            try { linkedCts.Cancel(); } catch { }
                            throw;
                        }
                    }, linkedCts.Token);
                }

                await Task.WhenAll(tasks).ConfigureAwait(false);
            }

            var totalDownloaded = Interlocked.Read(ref fileBytesDownloaded);
            if (totalDownloaded != totalBytes)
            {
                throw new IOException(
                    $"Segmented transfer byte count mismatch for '{displayFileName}': expected {totalBytes} bytes, received {totalDownloaded} bytes.");
            }

            var tempSize = new FileInfo(tempPath).Length;
            if (tempSize != totalBytes)
            {
                throw new IOException(
                    $"Reassembled file size mismatch before commit for '{displayFileName}': remote {totalBytes} bytes vs local temp {tempSize} bytes.");
            }

            File.Move(tempPath, localFilePath, overwrite: true);

            var finalSize = new FileInfo(localFilePath).Length;
            if (finalSize != totalBytes)
            {
                throw new IOException(
                    $"Final local file size mismatch for '{displayFileName}': remote {totalBytes} bytes vs local {finalSize} bytes.");
            }

            ReportThrottled(force: true);
        }
        catch
        {
            TryDeleteFileQuietly(tempPath);
            throw;
        }
    }

    public static string CombineRemotePath(string directory, string name)
    {
        var cleanDir = string.IsNullOrWhiteSpace(directory) ? "/" : directory.TrimEnd('/');
        if (cleanDir.Length == 0)
        {
            return "/" + name.TrimStart('/');
        }
        return $"{cleanDir}/{name.TrimStart('/')}";
    }

    public static string GetParentRemotePath(string directory)
    {
        if (string.IsNullOrWhiteSpace(directory) || directory == "/")
        {
            return "/";
        }

        var trimmed = directory.TrimEnd('/');
        var lastSlash = trimmed.LastIndexOf('/');
        if (lastSlash <= 0)
        {
            return "/";
        }

        return trimmed[..lastSlash];
    }

    public static List<FileBrowserEntry> ListLocalDirectory(
        string path,
        FileBrowserSortField sortField = FileBrowserSortField.Name,
        bool descending = false)
    {
        var entries = new List<FileBrowserEntry>();

        if (OperatingSystem.IsWindows() && path == WindowsDrivesRoot)
        {
            foreach (var drive in DriveInfo.GetDrives().OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase))
            {
                entries.Add(new FileBrowserEntry
                {
                    Name = drive.Name.TrimEnd('\\'),
                    FullPath = drive.RootDirectory.FullName,
                    IsDirectory = true
                });
            }
            return entries;
        }

        var dirInfo = new DirectoryInfo(path);
        if (!dirInfo.Exists)
        {
            throw new DirectoryNotFoundException($"Local directory '{path}' does not exist.");
        }

        if (dirInfo.Parent is { } parent)
        {
            entries.Add(new FileBrowserEntry
            {
                Name = "..",
                FullPath = parent.FullName,
                IsDirectory = true,
                IsParentLink = true
            });
        }
        else if (OperatingSystem.IsWindows())
        {
            entries.Add(new FileBrowserEntry
            {
                Name = ".. (Drives)",
                FullPath = WindowsDrivesRoot,
                IsDirectory = true,
                IsParentLink = true
            });
        }

        foreach (var d in dirInfo.EnumerateDirectories().Where(d => !d.Attributes.HasFlag(FileAttributes.ReparsePoint)))
        {
            entries.Add(new FileBrowserEntry
            {
                Name = d.Name,
                FullPath = d.FullName,
                IsDirectory = true,
                LastModified = d.LastWriteTimeUtc
            });
        }

        foreach (var f in dirInfo.EnumerateFiles())
        {
            entries.Add(new FileBrowserEntry
            {
                Name = f.Name,
                FullPath = f.FullName,
                IsDirectory = false,
                SizeBytes = f.Length,
                LastModified = f.LastWriteTimeUtc
            });
        }

        return SortEntries(entries, sortField, descending);
    }

    public static async Task<List<FileBrowserEntry>> ListRemoteDirectoryAsync(
        SftpClient client,
        string remotePath,
        CancellationToken cancellationToken,
        FileBrowserSortField sortField = FileBrowserSortField.Name,
        bool descending = false)
    {
        var items = new List<Renci.SshNet.Sftp.ISftpFile>();
        await foreach (var item in client.ListDirectoryAsync(remotePath, cancellationToken).ConfigureAwait(false))
        {
            if (item.Name is "." or "..")
            {
                continue;
            }
            items.Add(item);
        }

        var result = new List<FileBrowserEntry>(items.Count + 1);
        if (remotePath != "/")
        {
            result.Add(new FileBrowserEntry
            {
                Name = "..",
                FullPath = GetParentRemotePath(remotePath),
                IsDirectory = true,
                IsParentLink = true
            });
        }

        foreach (var item in items)
        {
            if (item.IsDirectory)
            {
                result.Add(new FileBrowserEntry
                {
                    Name = item.Name,
                    FullPath = item.FullName,
                    IsDirectory = true,
                    LastModified = item.LastWriteTimeUtc,
                    Permissions = FormatPermissions(item)
                });
            }
            else
            {
                result.Add(new FileBrowserEntry
                {
                    Name = item.Name,
                    FullPath = item.FullName,
                    IsDirectory = false,
                    SizeBytes = item.Length,
                    LastModified = item.LastWriteTimeUtc,
                    Permissions = FormatPermissions(item)
                });
            }
        }

        return SortEntries(result, sortField, descending);
    }

    public static ulong? TryComputeAvailableBytes(
        ulong totalBlocks,
        ulong availableBlocks,
        ulong fileSystemBlockSize,
        ulong blockSize)
    {
        if (totalBlocks == 0)
        {
            return null;
        }

        var effectiveBlockSize = fileSystemBlockSize > 0 ? fileSystemBlockSize : blockSize;
        if (effectiveBlockSize == 0)
        {
            return null;
        }

        if (availableBlocks == 0)
        {
            return 0UL;
        }

        return availableBlocks > ulong.MaxValue / effectiveBlockSize
            ? ulong.MaxValue
            : availableBlocks * effectiveBlockSize;
    }

    private static async Task<SftpFileSystemInformation?> TryGetFileSystemInfoAsync(
        SftpClient client,
        string remoteDir,
        CancellationToken ct)
    {
        var target = string.IsNullOrWhiteSpace(remoteDir) ? "/" : remoteDir;
        try
        {
            return await client.GetStatusAsync(target, ct).ConfigureAwait(false);
        }
        catch
        {
            return null;
        }
    }

    private static readonly string[] CompactSizeUnits = ["KB", "MB", "GB", "TB", "PB"];
    private static readonly string[] StandardSizeUnits = ["KB", "MB", "GB", "TB"];

    private static string FormatByteSize(ulong bytes)
    {
        if (bytes < 1024UL)
        {
            return $"{bytes} B";
        }

        double value = bytes;
        var idx = -1;
        while (value >= 1024.0 && idx < StandardSizeUnits.Length - 1)
        {
            value /= 1024.0;
            idx++;
        }

        return $"{value:0.#} {StandardSizeUnits[idx]}";
    }

    public static async Task UploadFileAsync(
        SftpClient client,
        string localFilePath,
        string remoteFilePath,
        IProgress<TransferProgressInfo>? progress,
        CancellationToken cancellationToken)
    {
        var fi = new FileInfo(localFilePath);
        var totalBytes = fi.Length;
        var fileName = fi.Name;
        var remoteParentDir = GetParentRemotePath(remoteFilePath);

        await ValidateRemoteUploadCapacityAsync(client, remoteParentDir, totalBytes, cancellationToken)
            .ConfigureAwait(false);

        await UploadSingleFileCoreAsync(
            client,
            localFilePath,
            remoteFilePath,
            remoteParentDir,
            totalBytes,
            fileName,
            completedFilesBefore: 0,
            totalFiles: 1,
            completedBytesBefore: 0,
            batchTotalBytes: totalBytes,
            progress,
            cancellationToken).ConfigureAwait(false);

        progress?.Report(new TransferProgressInfo(fileName, 1, 1, totalBytes, totalBytes, IsUpload: true));
    }

    private static async Task ValidateRemoteUploadCapacityAsync(
        SftpClient client,
        string remoteDir,
        long requiredBytes,
        CancellationToken cancellationToken)
    {
        var fsInfo = await TryGetFileSystemInfoAsync(client, remoteDir, cancellationToken).ConfigureAwait(false);
        if (fsInfo is null)
        {
            return;
        }

        if (fsInfo.IsReadOnly)
        {
            throw new IOException($"Remote filesystem at '{remoteDir}' is read-only.");
        }

        if (requiredBytes > 0 &&
            TryComputeAvailableBytes(fsInfo.TotalBlocks, fsInfo.AvailableBlocks, fsInfo.FileSystemBlockSize, fsInfo.BlockSize) is { } availBytes &&
            availBytes < (ulong)requiredBytes)
        {
            throw new IOException(
                $"Insufficient disk space on remote server at '{remoteDir}': {FormatByteSize(availBytes)} available, {FormatByteSize((ulong)requiredBytes)} required.");
        }
    }

    private static async Task UploadSingleFileCoreAsync(
        SftpClient client,
        string localFilePath,
        string remoteFilePath,
        string remoteParentDir,
        long fileSizeBytes,
        string fileName,
        int completedFilesBefore,
        int totalFiles,
        long completedBytesBefore,
        long batchTotalBytes,
        IProgress<TransferProgressInfo>? progress,
        CancellationToken cancellationToken)
    {
        progress?.Report(new TransferProgressInfo(
            fileName,
            completedFilesBefore,
            totalFiles,
            completedBytesBefore,
            batchTotalBytes,
            IsUpload: true));

        long lastUploadedBytes = 0;
        var lastTick = Environment.TickCount64;
        var throttleLock = new object();

        var reporter = new InlineProgress<UploadFileProgressReport>(rpt =>
        {
            var uploaded = (long)rpt.TotalBytesUploaded;
            Volatile.Write(ref lastUploadedBytes, uploaded);

            if (progress is null)
            {
                return;
            }

            var now = Environment.TickCount64;
            lock (throttleLock)
            {
                if (now - lastTick < 50 && uploaded < fileSizeBytes)
                {
                    return;
                }
                lastTick = now;
            }

            progress.Report(new TransferProgressInfo(
                fileName,
                completedFilesBefore,
                totalFiles,
                completedBytesBefore + uploaded,
                batchTotalBytes,
                IsUpload: true));
        });

        try
        {
            await using var fs = new FileStream(localFilePath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, useAsync: true);
            await client.UploadFileAsync(fs, remoteFilePath, canOverride: true, reporter, cancellationToken).ConfigureAwait(false);
        }
        catch (SftpException ex) when (ex.StatusCode == StatusCode.Failure)
        {
            var uploadedSoFar = Volatile.Read(ref lastUploadedBytes);
            var fsInfoAfter = await TryGetFileSystemInfoAsync(client, remoteParentDir, CancellationToken.None).ConfigureAwait(false);
            var freeSpaceNote = fsInfoAfter is not null &&
                TryComputeAvailableBytes(fsInfoAfter.TotalBlocks, fsInfoAfter.AvailableBlocks, fsInfoAfter.FileSystemBlockSize, fsInfoAfter.BlockSize) is { } freeBytes
                ? $" Remote free space reported: {FormatByteSize(freeBytes)}."
                : string.Empty;

            throw new IOException(
                $"SFTP server returned generic Failure (SSH_FX_FAILURE) while uploading '{remoteFilePath}' after {FormatByteSize((ulong)Math.Max(0, uploadedSoFar))} of {FormatByteSize((ulong)Math.Max(0, fileSizeBytes))}.{freeSpaceNote} Common causes: remote disk/quota full, file size limit exceeded, or server write restriction.",
                ex);
        }
    }

    public static Task DownloadFileAsync(
        SftpClient client,
        string remoteFilePath,
        long knownSizeBytes,
        string localFilePath,
        IProgress<TransferProgressInfo>? progress,
        CancellationToken cancellationToken)
    {
        return DownloadFileAsync(
            client,
            remoteFilePath,
            knownSizeBytes,
            localFilePath,
            segmentedOptions: null,
            progress,
            cancellationToken);
    }

    public static async Task DownloadFileAsync(
        SftpClient client,
        string remoteFilePath,
        long knownSizeBytes,
        string localFilePath,
        SegmentedDownloadOptions? segmentedOptions,
        IProgress<TransferProgressInfo>? progress,
        CancellationToken cancellationToken)
    {
        var attrs = await client.GetAttributesAsync(remoteFilePath, cancellationToken).ConfigureAwait(false);
        var remoteSize = attrs.Size >= 0 ? attrs.Size : Math.Max(0L, knownSizeBytes);
        var fileName = Path.GetFileName(localFilePath);

        await DownloadSingleFileCoreAsync(
            client,
            remoteFilePath,
            remoteSize,
            localFilePath,
            fileName,
            completedFilesBefore: 0,
            totalFiles: 1,
            completedBytesBefore: 0,
            batchTotalBytes: remoteSize,
            segmentedOptions,
            progress,
            cancellationToken).ConfigureAwait(false);

        progress?.Report(new TransferProgressInfo(fileName, 1, 1, remoteSize, remoteSize, IsUpload: false));
    }

    private static async Task DownloadSingleFileCoreAsync(
        SftpClient primaryClient,
        string remoteFilePath,
        long remoteSize,
        string localFilePath,
        string fileName,
        int completedFilesBefore,
        int totalFiles,
        long completedBytesBefore,
        long batchTotalBytes,
        SegmentedDownloadOptions? segmentedOptions,
        IProgress<TransferProgressInfo>? progress,
        CancellationToken cancellationToken)
    {
        var parentDir = Path.GetDirectoryName(localFilePath);
        if (!string.IsNullOrEmpty(parentDir))
        {
            Directory.CreateDirectory(parentDir);
        }

        if (segmentedOptions is not null &&
            ShouldUseSegmentedDownload(
                remoteSize,
                segmentedOptions.Enabled,
                segmentedOptions.MinFileSizeMb,
                segmentedOptions.SegmentCount))
        {
            var desiredWorkers = ComputeSegments(remoteSize, segmentedOptions.SegmentCount).Count;
            if (desiredWorkers > 1)
            {
                var extraClients = new List<SftpClient>(desiredWorkers - 1);
                try
                {
                    var connectTasks = new Task<SftpClient?>[desiredWorkers - 1];
                    for (var i = 0; i < connectTasks.Length; i++)
                    {
                        connectTasks[i] = TryAcquireWorkerAsync(segmentedOptions.AcquireWorkerClientAsync, cancellationToken);
                    }

                    var acquired = await Task.WhenAll(connectTasks).ConfigureAwait(false);
                    foreach (var worker in acquired)
                    {
                        if (worker is not null)
                        {
                            extraClients.Add(worker);
                        }
                    }

                    if (extraClients.Count > 0)
                    {
                        var workers = new List<SftpClient>(1 + extraClients.Count) { primaryClient };
                        workers.AddRange(extraClients);

                        await DownloadSegmentsToFileAsync(
                            remoteSize,
                            workers.Count,
                            async (workerIndex, offset, _, ct) =>
                            {
                                var stream = await workers[workerIndex]
                                    .OpenAsync(remoteFilePath, FileMode.Open, FileAccess.Read, ct)
                                    .ConfigureAwait(false);
                                if (offset > 0)
                                {
                                    stream.Seek(offset, SeekOrigin.Begin);
                                }
                                return stream;
                            },
                            localFilePath,
                            fileName,
                            completedFilesBefore,
                            totalFiles,
                            completedBytesBefore,
                            batchTotalBytes,
                            progress,
                            cancellationToken).ConfigureAwait(false);
                        return;
                    }
                }
                finally
                {
                    foreach (var extra in extraClients)
                    {
                        try { extra.Dispose(); } catch { }
                    }
                }
            }
        }

        // Fallback / standard single-stream download with temp file and strict size verification
        var tempPath = $"{localFilePath}.{Guid.NewGuid():N}.simplessh.part";
        progress?.Report(new TransferProgressInfo(
            fileName,
            completedFilesBefore,
            totalFiles,
            completedBytesBefore,
            batchTotalBytes,
            IsUpload: false));

        try
        {
            var lastTick = Environment.TickCount64;
            var throttleLock = new object();

            await using (var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, useAsync: true))
            {
                var reporter = new InlineProgress<DownloadFileProgressReport>(rpt =>
                {
                    if (progress is null)
                    {
                        return;
                    }

                    var downloaded = (long)rpt.TotalBytesDownloaded;
                    var now = Environment.TickCount64;
                    lock (throttleLock)
                    {
                        if (now - lastTick < 50 && downloaded < remoteSize)
                        {
                            return;
                        }
                        lastTick = now;
                    }

                    progress.Report(new TransferProgressInfo(
                        fileName,
                        completedFilesBefore,
                        totalFiles,
                        completedBytesBefore + downloaded,
                        batchTotalBytes,
                        IsUpload: false));
                });

                await primaryClient.DownloadFileAsync(remoteFilePath, fs, reporter, cancellationToken).ConfigureAwait(false);
            }

            var tempSize = new FileInfo(tempPath).Length;
            if (tempSize != remoteSize)
            {
                throw new IOException(
                    $"Downloaded file size mismatch for '{fileName}': remote {remoteSize} bytes vs local temp {tempSize} bytes.");
            }

            File.Move(tempPath, localFilePath, overwrite: true);

            var finalSize = new FileInfo(localFilePath).Length;
            if (finalSize != remoteSize)
            {
                throw new IOException(
                    $"Final local file size mismatch for '{fileName}': remote {remoteSize} bytes vs local {finalSize} bytes.");
            }
        }
        catch
        {
            TryDeleteFileQuietly(tempPath);
            throw;
        }
    }

    private static async Task<SftpClient?> TryAcquireWorkerAsync(
        Func<CancellationToken, Task<SftpClient>> acquireAsync,
        CancellationToken cancellationToken)
    {
        try
        {
            var worker = await acquireAsync(cancellationToken).ConfigureAwait(false);
            if (!worker.IsConnected)
            {
                try { worker.Dispose(); } catch { }
                return null;
            }
            worker.BufferSize = 65536;
            return worker;
        }
        catch
        {
            return null;
        }
    }

    private static void TryDeleteFileQuietly(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Best-effort cleanup of temp .part file
        }
    }

    public static ulong? TryGetLocalFreeSpaceBytes(string localPath)
    {
        if (string.IsNullOrWhiteSpace(localPath) ||
            string.Equals(localPath, WindowsDrivesRoot, StringComparison.Ordinal))
        {
            return null;
        }

        try
        {
            var fullPath = Path.GetFullPath(localPath);
            var root = Path.GetPathRoot(fullPath);
            if (string.IsNullOrWhiteSpace(root))
            {
                return null;
            }

            var drive = new DriveInfo(root);
            if (!drive.IsReady)
            {
                return null;
            }

            return (ulong)Math.Max(0L, drive.AvailableFreeSpace);
        }
        catch
        {
            return null;
        }
    }

    public static async Task<ulong?> TryGetRemoteFreeSpaceBytesAsync(
        SftpClient client,
        string remotePath,
        CancellationToken cancellationToken)
    {
        var fsInfo = await TryGetFileSystemInfoAsync(client, remotePath, cancellationToken).ConfigureAwait(false);
        if (fsInfo is null)
        {
            return null;
        }

        return TryComputeAvailableBytes(fsInfo.TotalBlocks, fsInfo.AvailableBlocks, fsInfo.FileSystemBlockSize, fsInfo.BlockSize);
    }

    public static string FormatCompactFreeSpace(ulong bytes)
    {
        if (bytes < 1024UL)
        {
            return $"{bytes}B";
        }

        double value = bytes;
        var idx = -1;
        while (value >= 1024.0 && idx < CompactSizeUnits.Length - 1)
        {
            value /= 1024.0;
            idx++;
        }

        return $"{value:0.0}{CompactSizeUnits[idx]}";
    }

    private static string ValidateEntryName(string newName, bool checkLocalInvalidChars)
    {
        var trimmed = newName?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            throw new ArgumentException("Name cannot be empty.", nameof(newName));
        }

        if (trimmed is "." or "..")
        {
            throw new ArgumentException("Name cannot be '.' or '..'.", nameof(newName));
        }

        if (trimmed.Contains('/') || trimmed.Contains('\\'))
        {
            throw new ArgumentException("Name cannot contain path separators ('/' or '\\').", nameof(newName));
        }

        if (checkLocalInvalidChars && trimmed.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            throw new ArgumentException("Name contains invalid filename characters.", nameof(newName));
        }

        return trimmed;
    }

    public static void RenameLocalEntry(string fullPath, bool isDirectory, string newName)
    {
        if (string.IsNullOrWhiteSpace(fullPath))
        {
            throw new ArgumentException("Target path cannot be empty.", nameof(fullPath));
        }

        var cleanName = ValidateEntryName(newName, checkLocalInvalidChars: true);
        var parentDir = Path.GetDirectoryName(fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        if (string.IsNullOrWhiteSpace(parentDir))
        {
            throw new InvalidOperationException("Cannot rename a root drive or top-level mount.");
        }

        var destPath = Path.Combine(parentDir, cleanName);
        if (string.Equals(fullPath, destPath, StringComparison.Ordinal))
        {
            return;
        }

        var isCaseOnlyRename = string.Equals(fullPath, destPath, StringComparison.OrdinalIgnoreCase);
        if (!isCaseOnlyRename && (File.Exists(destPath) || Directory.Exists(destPath)))
        {
            throw new IOException($"An item named '{cleanName}' already exists.");
        }

        if (isDirectory)
        {
            if (isCaseOnlyRename)
            {
                var tempPath = Path.Combine(parentDir, $".rename_{Guid.NewGuid():N}");
                Directory.Move(fullPath, tempPath);
                Directory.Move(tempPath, destPath);
            }
            else
            {
                Directory.Move(fullPath, destPath);
            }
        }
        else
        {
            if (isCaseOnlyRename)
            {
                var tempPath = Path.Combine(parentDir, $".rename_{Guid.NewGuid():N}");
                File.Move(fullPath, tempPath);
                File.Move(tempPath, destPath);
            }
            else
            {
                File.Move(fullPath, destPath);
            }
        }
    }

    public static void CreateLocalDirectory(string parentDirPath, string folderName)
    {
        if (string.IsNullOrWhiteSpace(parentDirPath) ||
            string.Equals(parentDirPath, WindowsDrivesRoot, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Open a local directory before creating a folder.");
        }

        var cleanName = ValidateEntryName(folderName, checkLocalInvalidChars: true);
        var newDirPath = Path.Combine(parentDirPath, cleanName);
        if (File.Exists(newDirPath) || Directory.Exists(newDirPath))
        {
            throw new IOException($"An item named '{cleanName}' already exists.");
        }

        Directory.CreateDirectory(newDirPath);
    }

    public static async Task RenameRemoteEntryAsync(
        SftpClient client,
        string remoteFullPath,
        string newName,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(remoteFullPath) || remoteFullPath == "/")
        {
            throw new InvalidOperationException("Cannot rename root remote directory.");
        }

        var cleanName = ValidateEntryName(newName, checkLocalInvalidChars: false);
        var parentDir = GetParentRemotePath(remoteFullPath);
        var destPath = CombineRemotePath(parentDir, cleanName);
        if (string.Equals(remoteFullPath, destPath, StringComparison.Ordinal))
        {
            return;
        }

        await client.RenameFileAsync(remoteFullPath, destPath, cancellationToken).ConfigureAwait(false);
    }

    public static async Task CreateRemoteDirectoryAsync(
        SftpClient client,
        string remoteParentDir,
        string folderName,
        CancellationToken cancellationToken)
    {
        var cleanName = ValidateEntryName(folderName, checkLocalInvalidChars: false);
        var targetPath = CombineRemotePath(remoteParentDir, cleanName);
        await client.CreateDirectoryAsync(targetPath, cancellationToken).ConfigureAwait(false);
    }

    public static void DeleteLocalEntry(string fullPath, bool isDirectory)
    {
        if (string.IsNullOrWhiteSpace(fullPath))
        {
            return;
        }

        if (isDirectory)
        {
            if (Directory.Exists(fullPath))
            {
                Directory.Delete(fullPath, recursive: true);
            }
        }
        else if (File.Exists(fullPath))
        {
            File.Delete(fullPath);
        }
    }

    public static async Task DeleteRemoteEntryAsync(
        SftpClient client,
        string remotePath,
        bool isDirectory,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(remotePath) || remotePath == "/")
        {
            throw new InvalidOperationException("Cannot delete root remote directory.");
        }

        if (!isDirectory)
        {
            await client.DeleteFileAsync(remotePath, cancellationToken).ConfigureAwait(false);
            return;
        }

        var attrs = await client.GetAttributesAsync(remotePath, cancellationToken).ConfigureAwait(false);
        if (attrs.IsSymbolicLink)
        {
            await client.DeleteFileAsync(remotePath, cancellationToken).ConfigureAwait(false);
            return;
        }

        await foreach (var child in client.ListDirectoryAsync(remotePath, cancellationToken).ConfigureAwait(false))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (child.Name is "." or "..")
            {
                continue;
            }

            if (child.IsDirectory && !child.IsSymbolicLink)
            {
                await DeleteRemoteEntryAsync(client, child.FullName, isDirectory: true, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await client.DeleteFileAsync(child.FullName, cancellationToken).ConfigureAwait(false);
            }
        }

        await client.DeleteDirectoryAsync(remotePath, cancellationToken).ConfigureAwait(false);
    }

    public static async Task UploadDirectoryAsync(
        SftpClient client,
        string localDirPath,
        string remoteDirPath,
        IProgress<TransferProgressInfo>? progress,
        CancellationToken cancellationToken)
    {
        var filesToUpload = new List<(string LocalPath, string RemotePath, long Size)>();
        var dirsToCreate = new List<string> { remoteDirPath };
        CollectLocalTree(localDirPath, remoteDirPath, dirsToCreate, filesToUpload, cancellationToken);

        foreach (var dir in dirsToCreate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await EnsureRemoteDirectoryExistsAsync(client, dir, cancellationToken).ConfigureAwait(false);
        }

        var totalFiles = filesToUpload.Count;
        var totalBytes = filesToUpload.Sum(f => f.Size);
        long completedBytes = 0;

        await ValidateRemoteUploadCapacityAsync(client, remoteDirPath, totalBytes, cancellationToken)
            .ConfigureAwait(false);

        for (var i = 0; i < filesToUpload.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (localFile, remoteFile, fileSize) = filesToUpload[i];
            var fileName = Path.GetFileName(localFile);
            var remoteParent = GetParentRemotePath(remoteFile);

            await UploadSingleFileCoreAsync(
                client,
                localFile,
                remoteFile,
                remoteParent,
                fileSize,
                fileName,
                completedFilesBefore: i,
                totalFiles,
                completedBytesBefore: completedBytes,
                batchTotalBytes: totalBytes,
                progress,
                cancellationToken).ConfigureAwait(false);

            completedBytes += fileSize;
            progress?.Report(new TransferProgressInfo(fileName, i + 1, totalFiles, completedBytes, totalBytes, IsUpload: true));
        }
    }

    public static async Task DownloadDirectoryAsync(
        SftpClient client,
        string remoteDirPath,
        string localDirPath,
        IProgress<TransferProgressInfo>? progress,
        CancellationToken cancellationToken,
        SegmentedDownloadOptions? segmentedOptions = null)
    {
        Directory.CreateDirectory(localDirPath);

        var filesToDownload = new List<(string RemotePath, string LocalPath, long Size)>();
        var localDirsToCreate = new List<string> { localDirPath };
        await CollectRemoteTreeAsync(client, remoteDirPath, localDirPath, localDirsToCreate, filesToDownload, cancellationToken)
            .ConfigureAwait(false);

        foreach (var dir in localDirsToCreate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Directory.CreateDirectory(dir);
        }

        var totalFiles = filesToDownload.Count;
        var totalBytes = filesToDownload.Sum(f => f.Size);
        long completedBytes = 0;

        for (var i = 0; i < filesToDownload.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (remoteFile, localFile, listedSize) = filesToDownload[i];
            var fileName = Path.GetFileName(localFile);
            var attrs = await client.GetAttributesAsync(remoteFile, cancellationToken).ConfigureAwait(false);
            var remoteSize = attrs.Size >= 0 ? attrs.Size : listedSize;

            await DownloadSingleFileCoreAsync(
                client,
                remoteFile,
                remoteSize,
                localFile,
                fileName,
                completedFilesBefore: i,
                totalFiles,
                completedBytesBefore: completedBytes,
                batchTotalBytes: totalBytes,
                segmentedOptions,
                progress,
                cancellationToken).ConfigureAwait(false);

            completedBytes += remoteSize;
            progress?.Report(new TransferProgressInfo(fileName, i + 1, totalFiles, completedBytes, totalBytes, IsUpload: false));
        }
    }

    private static void CollectLocalTree(
        string localDir,
        string remoteDir,
        List<string> remoteDirs,
        List<(string LocalPath, string RemotePath, long Size)> files,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var info = new DirectoryInfo(localDir);

        foreach (var file in info.EnumerateFiles())
        {
            files.Add((file.FullName, CombineRemotePath(remoteDir, file.Name), file.Length));
        }

        foreach (var sub in info.EnumerateDirectories())
        {
            if (sub.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                continue;
            }

            var subRemote = CombineRemotePath(remoteDir, sub.Name);
            remoteDirs.Add(subRemote);
            CollectLocalTree(sub.FullName, subRemote, remoteDirs, files, cancellationToken);
        }
    }

    private static async Task CollectRemoteTreeAsync(
        SftpClient client,
        string remoteDir,
        string localDir,
        List<string> localDirs,
        List<(string RemotePath, string LocalPath, long Size)> files,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        await foreach (var entry in client.ListDirectoryAsync(remoteDir, cancellationToken).ConfigureAwait(false))
        {
            if (entry.Name is "." or ".." || entry.IsSymbolicLink)
            {
                continue;
            }

            if (entry.IsDirectory)
            {
                var subLocal = Path.Combine(localDir, entry.Name);
                localDirs.Add(subLocal);
                await CollectRemoteTreeAsync(client, entry.FullName, subLocal, localDirs, files, cancellationToken)
                    .ConfigureAwait(false);
            }
            else if (entry.IsRegularFile || !entry.IsDirectory)
            {
                files.Add((entry.FullName, Path.Combine(localDir, entry.Name), Math.Max(0, entry.Length)));
            }
        }
    }

    private static async Task EnsureRemoteDirectoryExistsAsync(
        SftpClient client,
        string remoteDir,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(remoteDir) || remoteDir == "/")
        {
            return;
        }

        if (!await client.ExistsAsync(remoteDir, cancellationToken).ConfigureAwait(false))
        {
            await client.CreateDirectoryAsync(remoteDir, cancellationToken).ConfigureAwait(false);
        }
    }

    private static string FormatPermissions(Renci.SshNet.Sftp.ISftpFile item)
    {
        Span<char> chars = stackalloc char[10];
        chars[0] = item.IsDirectory ? 'd' : (item.IsSymbolicLink ? 'l' : '-');
        chars[1] = item.OwnerCanRead ? 'r' : '-';
        chars[2] = item.OwnerCanWrite ? 'w' : '-';
        chars[3] = item.OwnerCanExecute ? 'x' : '-';
        chars[4] = item.GroupCanRead ? 'r' : '-';
        chars[5] = item.GroupCanWrite ? 'w' : '-';
        chars[6] = item.GroupCanExecute ? 'x' : '-';
        chars[7] = item.OthersCanRead ? 'r' : '-';
        chars[8] = item.OthersCanWrite ? 'w' : '-';
        chars[9] = item.OthersCanExecute ? 'x' : '-';
        return new string(chars);
    }

    private sealed class InlineProgress<T>(Action<T> handler) : IProgress<T>
    {
        public void Report(T value) => handler(value);
    }
}
