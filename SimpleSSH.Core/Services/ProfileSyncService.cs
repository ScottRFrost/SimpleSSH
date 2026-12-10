using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Renci.SshNet;
using SimpleSSH.Core.Models;
using SimpleSSH.Core.Security;
using SimpleSSH.Core.Serialization;

namespace SimpleSSH.Core.Services;

public sealed record ProfileSyncResult(
    bool Success,
    bool LocalFileUpdated,
    string Direction,
    string Message);

/// <summary>
/// Synchronizes the local profile/key vault file (<c>profiles.json</c>) with a remote file via SFTP
/// using 3-way SHA-256 baseline comparison with UTC timestamp tie-breaking.
/// </summary>
public sealed class ProfileSyncService
{
    private readonly AppSettingsService _appSettingsService;
    private readonly ProfileStorageService _profileStorageService;
    private readonly SshConnectionManager _connectionManager;

    public ProfileSyncService(
        AppSettingsService appSettingsService,
        ProfileStorageService profileStorageService,
        SshConnectionManager connectionManager)
    {
        _appSettingsService = appSettingsService;
        _profileStorageService = profileStorageService;
        _connectionManager = connectionManager;
    }

    public async Task<ProfileSyncResult> SyncAsync(
        SshConnectionProfile hostProfile,
        string remoteFilePath,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(hostProfile.Host) || string.IsNullOrWhiteSpace(hostProfile.Username))
        {
            return new ProfileSyncResult(false, false, "Error", "Sync host profile must have a valid host and username.");
        }

        if (string.IsNullOrWhiteSpace(remoteFilePath))
        {
            return new ProfileSyncResult(false, false, "Error", "Remote sync file path cannot be empty.");
        }

        var localPath = _profileStorageService.CurrentStoragePath;
        var cachedPw = _connectionManager.GetCachedSessionPassword(
            SshConnectionManager.BuildKey(hostProfile.Host, hostProfile.Port, hostProfile.Username));

        using var client = await _connectionManager.AcquireSftpClientAsync(hostProfile, cachedPw, cancellationToken)
            .ConfigureAwait(false);

        var resolvedRemotePath = ResolveRemotePath(client, remoteFilePath);
        var localExists = File.Exists(localPath);
        var localBytes = localExists
            ? await File.ReadAllBytesAsync(localPath, cancellationToken).ConfigureAwait(false)
            : [];
        var localHash = localBytes.Length > 0 ? ComputeSha256Hex(localBytes) : string.Empty;
        var localMtimeUtc = localExists ? File.GetLastWriteTimeUtc(localPath) : DateTime.MinValue;

        var remoteExists = await client.ExistsAsync(resolvedRemotePath, cancellationToken).ConfigureAwait(false);
        if (!remoteExists)
        {
            if (localBytes.Length == 0)
            {
                return new ProfileSyncResult(false, false, "Error", "Neither local nor remote profile file exists yet.");
            }

            await UploadAndRecordAsync(client, localPath, localBytes, localHash, resolvedRemotePath, cancellationToken)
                .ConfigureAwait(false);
            return new ProfileSyncResult(true, false, "Uploaded",
                $"Uploaded initial profiles vault to {hostProfile.Name}:{resolvedRemotePath}");
        }

        var remoteAttrs = await client.GetAttributesAsync(resolvedRemotePath, cancellationToken).ConfigureAwait(false);
        var remoteMtimeUtc = DateTime.SpecifyKind(remoteAttrs.LastWriteTimeUtc, DateTimeKind.Utc);

        byte[] remoteBytes;
        using (var ms = new MemoryStream())
        {
            await client.DownloadFileAsync(resolvedRemotePath, ms, null, cancellationToken).ConfigureAwait(false);
            remoteBytes = ms.ToArray();
        }

        var remoteHash = ComputeSha256Hex(remoteBytes);

        if (!string.IsNullOrEmpty(localHash) && string.Equals(localHash, remoteHash, StringComparison.Ordinal))
        {
            await UpdateSyncBaselineHashAsync(localHash).ConfigureAwait(false);
            return new ProfileSyncResult(true, false, "UpToDate",
                $"Profiles are already in sync with {hostProfile.Name}:{resolvedRemotePath}");
        }

        var baseHash = _appSettingsService.Current.ProfileSyncLastHash ?? string.Empty;
        var localUnchangedSinceLastSync = !string.IsNullOrEmpty(baseHash) &&
                                          string.Equals(localHash, baseHash, StringComparison.Ordinal);
        var remoteUnchangedSinceLastSync = !string.IsNullOrEmpty(baseHash) &&
                                           string.Equals(remoteHash, baseHash, StringComparison.Ordinal);

        bool shouldDownload;
        if (localBytes.Length == 0 || localUnchangedSinceLastSync)
        {
            shouldDownload = true;
        }
        else if (remoteUnchangedSinceLastSync)
        {
            shouldDownload = false;
        }
        else
        {
            // Both sides changed or no baseline exists: keep the newer UTC timestamp.
            shouldDownload = remoteMtimeUtc > localMtimeUtc;
        }

        if (shouldDownload)
        {
            if (!TryValidateSyncPayload(remoteBytes, out var validationError))
            {
                return new ProfileSyncResult(false, false, "Error",
                    $"Remote file '{resolvedRemotePath}' failed validation: {validationError}");
            }

            var localDir = Path.GetDirectoryName(localPath);
            if (!string.IsNullOrEmpty(localDir))
            {
                Directory.CreateDirectory(localDir);
            }

            var tempPath = localPath + ".sync.tmp";
            await File.WriteAllBytesAsync(tempPath, remoteBytes, cancellationToken).ConfigureAwait(false);
            File.Move(tempPath, localPath, overwrite: true);
            try { File.SetLastWriteTimeUtc(localPath, remoteMtimeUtc); } catch { }

            await UpdateSyncBaselineHashAsync(remoteHash).ConfigureAwait(false);
            return new ProfileSyncResult(true, true, "Downloaded",
                $"Downloaded newer profiles vault from {hostProfile.Name}:{resolvedRemotePath}");
        }

        await UploadAndRecordAsync(client, localPath, localBytes, localHash, resolvedRemotePath, cancellationToken)
            .ConfigureAwait(false);
        return new ProfileSyncResult(true, false, "Uploaded",
            $"Uploaded newer local profiles vault to {hostProfile.Name}:{resolvedRemotePath}");
    }

    private async Task UploadAndRecordAsync(
        SftpClient client,
        string localPath,
        byte[] localBytes,
        string localHash,
        string resolvedRemotePath,
        CancellationToken cancellationToken)
    {
        var remoteParent = SftpTransferService.GetParentRemotePath(resolvedRemotePath);
        await EnsureRemoteParentChainAsync(client, remoteParent, cancellationToken).ConfigureAwait(false);

        using var ms = new MemoryStream(localBytes, writable: false);
        await client.UploadFileAsync(ms, resolvedRemotePath, canOverride: true, null, cancellationToken)
            .ConfigureAwait(false);

        try
        {
            var attrs = await client.GetAttributesAsync(resolvedRemotePath, cancellationToken).ConfigureAwait(false);
            var remoteUtc = DateTime.SpecifyKind(attrs.LastWriteTimeUtc, DateTimeKind.Utc);
            File.SetLastWriteTimeUtc(localPath, remoteUtc);
        }
        catch
        {
            // Ignore timestamp alignment failures on filesystems without mtime support.
        }

        await UpdateSyncBaselineHashAsync(localHash).ConfigureAwait(false);
    }

    private async Task UpdateSyncBaselineHashAsync(string hash)
    {
        if (string.Equals(_appSettingsService.Current.ProfileSyncLastHash, hash, StringComparison.Ordinal))
        {
            return;
        }

        _appSettingsService.Current.ProfileSyncLastHash = hash;
        await _appSettingsService.SaveAsync(_appSettingsService.Current).ConfigureAwait(false);
    }

    private static string ResolveRemotePath(SftpClient client, string rawPath)
    {
        var trimmed = rawPath.Trim().Replace('\\', '/');
        if (trimmed.StartsWith('/'))
        {
            return trimmed;
        }

        var home = string.IsNullOrWhiteSpace(client.WorkingDirectory) ? "/" : client.WorkingDirectory;
        if (trimmed.StartsWith("~/", StringComparison.Ordinal))
        {
            trimmed = trimmed[2..];
        }
        else if (trimmed == "~")
        {
            trimmed = "simplessh-profiles.json";
        }

        return SftpTransferService.CombineRemotePath(home, trimmed);
    }

    private static async Task EnsureRemoteParentChainAsync(
        SftpClient client,
        string remoteDir,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(remoteDir) || remoteDir == "/")
        {
            return;
        }

        var parts = remoteDir.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var current = string.Empty;
        foreach (var part in parts)
        {
            cancellationToken.ThrowIfCancellationRequested();
            current = $"{current}/{part}";
            if (!await client.ExistsAsync(current, cancellationToken).ConfigureAwait(false))
            {
                await client.CreateDirectoryAsync(current, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private static bool TryValidateSyncPayload(byte[] bytes, out string error)
    {
        if (bytes.Length == 0)
        {
            error = "File is empty.";
            return false;
        }

        try
        {
            var json = Encoding.UTF8.GetString(bytes);
            if (ProfileEncryptionService.IsEncryptedJson(json))
            {
                error = string.Empty;
                return true;
            }

            var trimmed = json.AsSpan().TrimStart();
            if (!trimmed.IsEmpty && trimmed[0] == '[')
            {
                var legacy = JsonSerializer.Deserialize(json, SimpleSshJsonContext.Default.ListSshConnectionProfile);
                if (legacy is not null)
                {
                    error = string.Empty;
                    return true;
                }
            }
            else
            {
                var doc = JsonSerializer.Deserialize(json, SimpleSshJsonContext.Default.ProfileStorageDocument);
                if (doc is not null)
                {
                    error = string.Empty;
                    return true;
                }
            }

            error = "Unrecognized JSON format.";
            return false;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    private static string ComputeSha256Hex(byte[] data) =>
        Convert.ToHexString(SHA256.HashData(data));
}
