using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Renci.SshNet;
using SimpleSSH.Core.Abstractions;
using SimpleSSH.Core.Models;
using SimpleSSH.Core.Serialization;

namespace SimpleSSH.Core.Services;

public sealed record ProfileSyncResult(
    bool Success,
    bool LocalFileUpdated,
    string Direction,
    string Message);

/// <summary>
/// Synchronizes SSH connection profiles and managed keys with a remote SFTP file using 3-way per-entry merging.
/// New entries are added automatically in both directions; profile modifications, conflicts, and deletions prompt for user review.
/// </summary>
public sealed class ProfileSyncService
{
    private readonly AppSettingsService _appSettingsService;
    private readonly ProfileStorageService _profileStorageService;
    private readonly SshConnectionManager _connectionManager;
    private readonly IProfileSyncReviewPrompter? _reviewPrompter;

    public ProfileSyncService(
        AppSettingsService appSettingsService,
        ProfileStorageService profileStorageService,
        SshConnectionManager connectionManager,
        IProfileSyncReviewPrompter? reviewPrompter = null)
    {
        _appSettingsService = appSettingsService;
        _profileStorageService = profileStorageService;
        _connectionManager = connectionManager;
        _reviewPrompter = reviewPrompter;
    }

    private string BaselineFilePath => Path.Combine(_appSettingsService.AppDataDirectory, "sync-baseline.json");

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

        if (_profileStorageService.IsLocked)
        {
            return new ProfileSyncResult(false, false, "Error", "Unlock encrypted profile storage in Settings before syncing.");
        }

        var localPath = _profileStorageService.CurrentStoragePath;
        var localExists = File.Exists(localPath);
        byte[] localBytes = localExists
            ? await File.ReadAllBytesAsync(localPath, cancellationToken).ConfigureAwait(false)
            : [];

        ProfileStorageDocument localDoc;
        if (localBytes.Length > 0)
        {
            var localRaw = Encoding.UTF8.GetString(localBytes);
            var localDecrypted = await _profileStorageService
                .DecryptRemotePayloadAsync(localRaw, Path.GetFileName(localPath), cancellationToken)
                .ConfigureAwait(false);
            if (localDecrypted is null)
            {
                return new ProfileSyncResult(false, false, "Canceled", "Sync canceled - local vault passphrase was not provided.");
            }

            localDoc = ProfileStorageService.ParseStorageDocument(localDecrypted.PlaintextJson);
        }
        else
        {
            localDoc = new ProfileStorageDocument();
        }

        var cachedPw = _connectionManager.GetCachedSessionPassword(
            SshConnectionManager.BuildKey(hostProfile.Host, hostProfile.Port, hostProfile.Username));

        using var client = await _connectionManager.AcquireSftpClientAsync(hostProfile, cachedPw, cancellationToken)
            .ConfigureAwait(false);

        var resolvedRemotePath = ResolveRemotePath(client, remoteFilePath);
        var targetLabel = $"{(string.IsNullOrWhiteSpace(hostProfile.Name) ? hostProfile.DisplayEndpoint : hostProfile.Name)}:{resolvedRemotePath}";
        var syncTargetKey = $"{hostProfile.Id:D}:{resolvedRemotePath}";

        var remoteExists = await client.ExistsAsync(resolvedRemotePath, cancellationToken).ConfigureAwait(false);
        if (!remoteExists)
        {
            if (localBytes.Length == 0)
            {
                return new ProfileSyncResult(false, false, "Error", "Neither local nor remote profile file exists yet.");
            }

            var initialHash = ComputeSha256Hex(localBytes);
            await UploadRemotePayloadAsync(client, localBytes, resolvedRemotePath, cancellationToken).ConfigureAwait(false);
            await SaveBaselineAsync(BuildBaselineDocument(localDoc, syncTargetKey), cancellationToken).ConfigureAwait(false);
            await UpdateSyncBaselineHashAsync(initialHash).ConfigureAwait(false);
            return new ProfileSyncResult(true, false, "Uploaded",
                $"Uploaded initial profiles vault to {targetLabel}");
        }

        byte[] remoteBytes;
        using (var ms = new MemoryStream())
        {
            await client.DownloadFileAsync(resolvedRemotePath, ms, null, cancellationToken).ConfigureAwait(false);
            remoteBytes = ms.ToArray();
        }

        if (remoteBytes.Length == 0)
        {
            return new ProfileSyncResult(false, false, "Error",
                $"Remote file '{resolvedRemotePath}' is empty.");
        }

        var remoteRaw = Encoding.UTF8.GetString(remoteBytes);
        var remoteDecrypted = await _profileStorageService
            .DecryptRemotePayloadAsync(remoteRaw, targetLabel, cancellationToken)
            .ConfigureAwait(false);
        if (remoteDecrypted is null)
        {
            return new ProfileSyncResult(false, false, "Canceled",
                "Profile sync canceled - remote encryption password was not provided.");
        }

        ProfileStorageDocument remoteDoc;
        try
        {
            remoteDoc = ProfileStorageService.ParseStorageDocument(remoteDecrypted.PlaintextJson);
        }
        catch (Exception ex)
        {
            return new ProfileSyncResult(false, false, "Error",
                $"Remote file '{resolvedRemotePath}' failed validation: {ex.Message}");
        }

        var baseline = await LoadBaselineAsync(syncTargetKey, cancellationToken).ConfigureAwait(false);
        var plan = ProfileSyncMerger.Analyze(localDoc, remoteDoc, baseline, targetLabel);

        IReadOnlyDictionary<Guid, ProfileSyncDecision>? decisions = null;
        if (plan.PendingItems.Count > 0)
        {
            if (_reviewPrompter is null)
            {
                return new ProfileSyncResult(false, false, "Canceled",
                    "Sync requires confirmation for profile changes or deletions, but no review dialog is available.");
            }

            var reviewResponse = await _reviewPrompter.ReviewChangesAsync(plan.ReviewRequest, cancellationToken)
                .ConfigureAwait(false);
            if (reviewResponse is null)
            {
                return new ProfileSyncResult(false, false, "Canceled",
                    "Profile sync canceled - no changes were made.");
            }

            decisions = reviewResponse.Decisions;
        }

        var applied = ProfileSyncMerger.Apply(plan, decisions, syncTargetKey);

        if (applied.LocalChanged)
        {
            await _profileStorageService.SaveStorageAsync(applied.FinalLocal.Profiles, applied.FinalLocal.ManagedKeys)
                .ConfigureAwait(false);
        }

        if (applied.RemoteChanged)
        {
            var encodedRemote = _profileStorageService.SerializeForRemote(applied.FinalRemote, remoteDecrypted.EncryptionPassword);
            var encodedRemoteBytes = Encoding.UTF8.GetBytes(encodedRemote);
            await UploadRemotePayloadAsync(client, encodedRemoteBytes, resolvedRemotePath, cancellationToken)
                .ConfigureAwait(false);
        }

        await SaveBaselineAsync(applied.NextBaseline, cancellationToken).ConfigureAwait(false);

        if (File.Exists(localPath))
        {
            var latestLocalBytes = await File.ReadAllBytesAsync(localPath, cancellationToken).ConfigureAwait(false);
            if (latestLocalBytes.Length > 0)
            {
                await UpdateSyncBaselineHashAsync(ComputeSha256Hex(latestLocalBytes)).ConfigureAwait(false);
            }
        }

        return new ProfileSyncResult(true, applied.LocalChanged, applied.DirectionLabel, applied.SummaryMessage);
    }

    private async Task<ProfileSyncBaselineDocument?> LoadBaselineAsync(string syncTargetKey, CancellationToken cancellationToken)
    {
        var json = await _profileStorageService.ReadAuxiliaryFileAsync(BaselineFilePath, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            var doc = JsonSerializer.Deserialize(json, SimpleSshJsonContext.Default.ProfileSyncBaselineDocument);
            if (doc is null || !string.Equals(doc.SyncTargetKey, syncTargetKey, StringComparison.Ordinal))
            {
                return null;
            }

            doc.Profiles ??= [];
            doc.ManagedKeys ??= [];
            return doc;
        }
        catch
        {
            return null;
        }
    }

    private async Task SaveBaselineAsync(ProfileSyncBaselineDocument baseline, CancellationToken cancellationToken)
    {
        var json = JsonSerializer.Serialize(baseline, SimpleSshJsonContext.Default.ProfileSyncBaselineDocument);
        await _profileStorageService.WriteAuxiliaryFileAsync(BaselineFilePath, json, cancellationToken).ConfigureAwait(false);
    }

    private static ProfileSyncBaselineDocument BuildBaselineDocument(ProfileStorageDocument doc, string syncTargetKey) => new()
    {
        SchemaVersion = 1,
        SyncTargetKey = syncTargetKey,
        Profiles = doc.Profiles.Select(ProfileSyncMerger.CloneForBaseline).ToList(),
        ManagedKeys = doc.ManagedKeys.Select(k => new ManagedSshKeyBaselineEntry
        {
            Id = k.Id,
            Name = k.Name,
            Fingerprint = k.Fingerprint
        }).ToList()
    };

    private static async Task UploadRemotePayloadAsync(
        SftpClient client,
        byte[] payloadBytes,
        string resolvedRemotePath,
        CancellationToken cancellationToken)
    {
        var remoteParent = SftpTransferService.GetParentRemotePath(resolvedRemotePath);
        await EnsureRemoteParentChainAsync(client, remoteParent, cancellationToken).ConfigureAwait(false);

        using var ms = new MemoryStream(payloadBytes, writable: false);
        await client.UploadFileAsync(ms, resolvedRemotePath, canOverride: true, null, cancellationToken)
            .ConfigureAwait(false);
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

    private static string ComputeSha256Hex(byte[] data) =>
        Convert.ToHexString(SHA256.HashData(data));
}
