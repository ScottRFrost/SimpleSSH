using System.Security.Cryptography;
using System.Text;
using SimpleSSH.Core.Models;

namespace SimpleSSH.Core.Services;

/// <summary>
/// Tracks one profile slot across Local, Remote, and Baseline during a 3-way sync merge.
/// </summary>
public enum ProfileSyncSlotAction
{
    Unchanged,
    AutoAddToRemote,
    AutoAddToLocal,
    PendingReview
}

/// <summary>
/// Internal planned operation for one profile slot before applying user decisions.
/// </summary>
public sealed record ProfileSyncSlotPlan(
    Guid CanonicalId,
    ProfileSyncSlotAction Action,
    SshConnectionProfile? LocalProfile,
    SshConnectionProfile? RemoteProfile,
    SshConnectionProfile? BaselineProfile,
    ProfileSyncPendingItem? PendingItem);

/// <summary>
/// Analysis output produced by <see cref="ProfileSyncMerger.Analyze"/> prior to prompting/applying.
/// </summary>
public sealed class ProfileSyncPlan
{
    public ProfileSyncPlan(
        ProfileStorageDocument local,
        ProfileStorageDocument remote,
        ProfileSyncBaselineDocument? baseline,
        string syncTargetLabel,
        IReadOnlyList<ProfileSyncSlotPlan> slots,
        IReadOnlyList<ProfileSyncPendingItem> pendingItems,
        int autoAddedToRemoteCount,
        int autoAddedToLocalCount,
        IReadOnlyDictionary<Guid, Guid> remoteToCanonicalKeyIds)
    {
        Local = local;
        Remote = remote;
        Baseline = baseline;
        SyncTargetLabel = syncTargetLabel;
        Slots = slots;
        PendingItems = pendingItems;
        AutoAddedToRemoteCount = autoAddedToRemoteCount;
        AutoAddedToLocalCount = autoAddedToLocalCount;
        RemoteToCanonicalKeyIds = remoteToCanonicalKeyIds;
        ReviewRequest = new ProfileSyncReviewRequest(
            syncTargetLabel,
            autoAddedToRemoteCount,
            autoAddedToLocalCount,
            pendingItems);
    }

    public ProfileStorageDocument Local { get; }

    public ProfileStorageDocument Remote { get; }

    public ProfileSyncBaselineDocument? Baseline { get; }

    public string SyncTargetLabel { get; }

    public IReadOnlyList<ProfileSyncSlotPlan> Slots { get; }

    public IReadOnlyList<ProfileSyncPendingItem> PendingItems { get; }

    public int AutoAddedToRemoteCount { get; }

    public int AutoAddedToLocalCount { get; }

    public IReadOnlyDictionary<Guid, Guid> RemoteToCanonicalKeyIds { get; }

    public ProfileSyncReviewRequest ReviewRequest { get; }
}

/// <summary>
/// Final merged Local, Remote, and Baseline documents produced by <see cref="ProfileSyncMerger.Apply"/>.
/// </summary>
public sealed record ProfileSyncApplyResult(
    ProfileStorageDocument FinalLocal,
    ProfileStorageDocument FinalRemote,
    ProfileSyncBaselineDocument NextBaseline,
    bool LocalChanged,
    bool RemoteChanged,
    int AddedToLocal,
    int AddedToRemote,
    int UpdatedLocal,
    int UpdatedRemote,
    int DeletedLocal,
    int DeletedRemote,
    int RestoredToLocal,
    int RestoredToRemote,
    int Skipped,
    string DirectionLabel,
    string SummaryMessage);

/// <summary>
/// Pure 3-way per-entry profile &amp; key merger with masked field-level diff computation.
/// </summary>
public static class ProfileSyncMerger
{
    private const string SecretHashPrefix = "__sha256__:";

    /// <summary>
    /// Deterministically hashes a credential value so sync baselines detect secret changes without storing plaintext secrets.
    /// </summary>
    public static string HashSecretForBaseline(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        if (value.StartsWith(SecretHashPrefix, StringComparison.Ordinal))
        {
            return value;
        }

        return SecretHashPrefix + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    }

    /// <summary>
    /// Creates a baseline-safe copy of <paramref name="profile"/> with all secrets hashed and <see cref="SshConnectionProfile.LastConnected"/> cleared.
    /// </summary>
    public static SshConnectionProfile CloneForBaseline(SshConnectionProfile profile)
    {
        var copy = profile.Clone();
        copy.LastConnected = null;
        copy.SavedPassword = HashSecretForBaseline(profile.SavedPassword);
        copy.SavedPassphrase = HashSecretForBaseline(profile.SavedPassphrase);
        copy.TotpSecret = HashSecretForBaseline(profile.TotpSecret);
        copy.ProxyPassword = HashSecretForBaseline(profile.ProxyPassword);
        foreach (var rule in copy.PortForwards)
        {
            rule.ProfileId = copy.Id;
        }
        return copy;
    }

    /// <summary>
    /// Compares two profiles for persisted configuration equality, ignoring transient fields (<see cref="SshConnectionProfile.LastConnected"/>)
    /// and comparing hashed secret equivalents uniformly.
    /// </summary>
    public static bool AreProfilesSemanticallyEqual(SshConnectionProfile a, SshConnectionProfile b)
    {
        if (!string.Equals(Norm(a.Name), Norm(b.Name), StringComparison.Ordinal) ||
            !string.Equals(Norm(a.Host), Norm(b.Host), StringComparison.OrdinalIgnoreCase) ||
            a.Port != b.Port ||
            !string.Equals(Norm(a.Username), Norm(b.Username), StringComparison.Ordinal) ||
            a.UsePasswordAuth != b.UsePasswordAuth ||
            !string.Equals(HashSecretForBaseline(a.SavedPassword), HashSecretForBaseline(b.SavedPassword), StringComparison.Ordinal) ||
            a.UsePrivateKey != b.UsePrivateKey ||
            a.PrivateKeyId != b.PrivateKeyId ||
            !string.Equals(Norm(a.PrivateKeyPath), Norm(b.PrivateKeyPath), StringComparison.Ordinal) ||
            !string.Equals(HashSecretForBaseline(a.SavedPassphrase), HashSecretForBaseline(b.SavedPassphrase), StringComparison.Ordinal) ||
            a.UseKeyboardInteractive != b.UseKeyboardInteractive ||
            a.UseTotp != b.UseTotp ||
            !string.Equals(HashSecretForBaseline(a.TotpSecret), HashSecretForBaseline(b.TotpSecret), StringComparison.Ordinal) ||
            a.TimeoutSeconds != b.TimeoutSeconds ||
            a.ChannelCloseTimeoutSeconds != b.ChannelCloseTimeoutSeconds ||
            a.KeepAliveIntervalSeconds != b.KeepAliveIntervalSeconds ||
            a.RetryAttempts != b.RetryAttempts ||
            a.MaxSessions != b.MaxSessions ||
            !string.Equals(Norm(a.EncodingName), Norm(b.EncodingName), StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(Norm(a.ProxyType), Norm(b.ProxyType), StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(Norm(a.ProxyHost), Norm(b.ProxyHost), StringComparison.OrdinalIgnoreCase) ||
            a.ProxyPort != b.ProxyPort ||
            !string.Equals(Norm(a.ProxyUsername), Norm(b.ProxyUsername), StringComparison.Ordinal) ||
            !string.Equals(HashSecretForBaseline(a.ProxyPassword), HashSecretForBaseline(b.ProxyPassword), StringComparison.Ordinal) ||
            !string.Equals(Norm(a.TerminalName), Norm(b.TerminalName), StringComparison.Ordinal) ||
            a.Columns != b.Columns ||
            a.Rows != b.Rows ||
            a.TerminalWidthPixels != b.TerminalWidthPixels ||
            a.TerminalHeightPixels != b.TerminalHeightPixels ||
            a.ShellBufferSize != b.ShellBufferSize ||
            !AreAlgorithmListsEqual(a.EnabledEncryptions, b.EnabledEncryptions) ||
            !AreAlgorithmListsEqual(a.EnabledKeyExchangeAlgorithms, b.EnabledKeyExchangeAlgorithms) ||
            !AreAlgorithmListsEqual(a.EnabledHostKeyAlgorithms, b.EnabledHostKeyAlgorithms) ||
            !AreAlgorithmListsEqual(a.EnabledHmacAlgorithms, b.EnabledHmacAlgorithms) ||
            a.EnableCompression != b.EnableCompression ||
            a.TrustAllHostKeys != b.TrustAllHostKeys ||
            !string.Equals(Norm(a.ExpectedHostKeyFingerprint), Norm(b.ExpectedHostKeyFingerprint), StringComparison.Ordinal) ||
            !ArePortForwardsEqual(a.PortForwards, b.PortForwards))
        {
            return false;
        }

        return true;
    }

    /// <summary>
    /// Computes field-by-field differences between <paramref name="before"/> and <paramref name="after"/>
    /// with all sensitive credentials masked.
    /// </summary>
    public static IReadOnlyList<ProfileSyncFieldChange> ComputeFieldDiffs(
        SshConnectionProfile before,
        SshConnectionProfile after,
        IReadOnlyDictionary<Guid, string>? keyLabels = null)
    {
        var diffs = new List<ProfileSyncFieldChange>();

        AddTextDiff(diffs, "Name", Norm(before.Name), Norm(after.Name), StringComparison.Ordinal);
        AddTextDiff(diffs, "Host", Norm(before.Host), Norm(after.Host), StringComparison.OrdinalIgnoreCase);
        if (before.Port != after.Port)
        {
            diffs.Add(new ProfileSyncFieldChange("Port", before.Port.ToString(), after.Port.ToString()));
        }
        AddTextDiff(diffs, "Username", Norm(before.Username), Norm(after.Username), StringComparison.Ordinal);

        AddBoolDiff(diffs, "Password Auth", before.UsePasswordAuth, after.UsePasswordAuth);
        AddSecretDiff(diffs, "Saved Password", before.SavedPassword, after.SavedPassword);
        AddBoolDiff(diffs, "Private Key Auth", before.UsePrivateKey, after.UsePrivateKey);

        if (before.PrivateKeyId != after.PrivateKeyId)
        {
            diffs.Add(new ProfileSyncFieldChange(
                "SSH Private Key",
                FormatKeyLabel(before.PrivateKeyId, keyLabels),
                FormatKeyLabel(after.PrivateKeyId, keyLabels)));
        }

        AddTextDiff(diffs, "Legacy Key Path", Norm(before.PrivateKeyPath), Norm(after.PrivateKeyPath), StringComparison.Ordinal);
        AddSecretDiff(diffs, "Key Passphrase", before.SavedPassphrase, after.SavedPassphrase);
        AddBoolDiff(diffs, "Keyboard-Interactive", before.UseKeyboardInteractive, after.UseKeyboardInteractive);
        AddBoolDiff(diffs, "2FA TOTP Auth", before.UseTotp, after.UseTotp);
        AddSecretDiff(diffs, "TOTP Secret", before.TotpSecret, after.TotpSecret);

        if (before.TimeoutSeconds != after.TimeoutSeconds)
        {
            diffs.Add(new ProfileSyncFieldChange("Connect Timeout", $"{before.TimeoutSeconds}s", $"{after.TimeoutSeconds}s"));
        }
        if (before.ChannelCloseTimeoutSeconds != after.ChannelCloseTimeoutSeconds)
        {
            diffs.Add(new ProfileSyncFieldChange("Channel Close Timeout", $"{before.ChannelCloseTimeoutSeconds}s", $"{after.ChannelCloseTimeoutSeconds}s"));
        }
        if (before.KeepAliveIntervalSeconds != after.KeepAliveIntervalSeconds)
        {
            diffs.Add(new ProfileSyncFieldChange(
                "Keep-Alive Interval",
                FormatKeepAlive(before.KeepAliveIntervalSeconds),
                FormatKeepAlive(after.KeepAliveIntervalSeconds)));
        }
        if (before.RetryAttempts != after.RetryAttempts)
        {
            diffs.Add(new ProfileSyncFieldChange("Retry Attempts", before.RetryAttempts.ToString(), after.RetryAttempts.ToString()));
        }
        if (before.MaxSessions != after.MaxSessions)
        {
            diffs.Add(new ProfileSyncFieldChange("Max Sessions", before.MaxSessions.ToString(), after.MaxSessions.ToString()));
        }
        AddTextDiff(diffs, "Encoding", Norm(before.EncodingName), Norm(after.EncodingName), StringComparison.OrdinalIgnoreCase);

        AddTextDiff(diffs, "Proxy Type", Norm(before.ProxyType), Norm(after.ProxyType), StringComparison.OrdinalIgnoreCase);
        AddTextDiff(diffs, "Proxy Host", Norm(before.ProxyHost), Norm(after.ProxyHost), StringComparison.OrdinalIgnoreCase);
        if (before.ProxyPort != after.ProxyPort)
        {
            diffs.Add(new ProfileSyncFieldChange("Proxy Port", before.ProxyPort.ToString(), after.ProxyPort.ToString()));
        }
        AddTextDiff(diffs, "Proxy Username", Norm(before.ProxyUsername), Norm(after.ProxyUsername), StringComparison.Ordinal);
        AddSecretDiff(diffs, "Proxy Password", before.ProxyPassword, after.ProxyPassword);

        AddTextDiff(diffs, "Terminal Type", Norm(before.TerminalName), Norm(after.TerminalName), StringComparison.Ordinal);
        if (before.Columns != after.Columns || before.Rows != after.Rows)
        {
            diffs.Add(new ProfileSyncFieldChange(
                "Terminal Size",
                $"{before.Columns}x{before.Rows}",
                $"{after.Columns}x{after.Rows}"));
        }
        if (before.TerminalWidthPixels != after.TerminalWidthPixels || before.TerminalHeightPixels != after.TerminalHeightPixels)
        {
            diffs.Add(new ProfileSyncFieldChange(
                "Terminal Pixels",
                $"{before.TerminalWidthPixels}x{before.TerminalHeightPixels}",
                $"{after.TerminalWidthPixels}x{after.TerminalHeightPixels}"));
        }
        if (before.ShellBufferSize != after.ShellBufferSize)
        {
            diffs.Add(new ProfileSyncFieldChange(
                "Shell Buffer Size",
                $"{before.ShellBufferSize} bytes",
                $"{after.ShellBufferSize} bytes"));
        }

        if (!AreAlgorithmListsEqual(before.EnabledEncryptions, after.EnabledEncryptions))
        {
            diffs.Add(new ProfileSyncFieldChange(
                "Encryption Algorithms",
                FormatAlgorithmList(before.EnabledEncryptions),
                FormatAlgorithmList(after.EnabledEncryptions)));
        }
        if (!AreAlgorithmListsEqual(before.EnabledKeyExchangeAlgorithms, after.EnabledKeyExchangeAlgorithms))
        {
            diffs.Add(new ProfileSyncFieldChange(
                "Key Exchange Algorithms",
                FormatAlgorithmList(before.EnabledKeyExchangeAlgorithms),
                FormatAlgorithmList(after.EnabledKeyExchangeAlgorithms)));
        }
        if (!AreAlgorithmListsEqual(before.EnabledHostKeyAlgorithms, after.EnabledHostKeyAlgorithms))
        {
            diffs.Add(new ProfileSyncFieldChange(
                "Host Key Algorithms",
                FormatAlgorithmList(before.EnabledHostKeyAlgorithms),
                FormatAlgorithmList(after.EnabledHostKeyAlgorithms)));
        }
        if (!AreAlgorithmListsEqual(before.EnabledHmacAlgorithms, after.EnabledHmacAlgorithms))
        {
            diffs.Add(new ProfileSyncFieldChange(
                "HMAC Algorithms",
                FormatAlgorithmList(before.EnabledHmacAlgorithms),
                FormatAlgorithmList(after.EnabledHmacAlgorithms)));
        }

        AddBoolDiff(diffs, "Compression", before.EnableCompression, after.EnableCompression);
        AddBoolDiff(diffs, "Trust All Host Keys", before.TrustAllHostKeys, after.TrustAllHostKeys);
        AddTextDiff(diffs, "Expected Host Key", Norm(before.ExpectedHostKeyFingerprint), Norm(after.ExpectedHostKeyFingerprint), StringComparison.Ordinal);

        if (!ArePortForwardsEqual(before.PortForwards, after.PortForwards))
        {
            diffs.Add(new ProfileSyncFieldChange(
                "Port Forwards",
                FormatPortForwards(before.PortForwards),
                FormatPortForwards(after.PortForwards)));
        }

        return diffs;
    }

    /// <summary>
    /// Compares Local, Remote, and optional 3-way Baseline vaults to classify automatic additions vs prompt-required changes/deletions.
    /// </summary>
    public static ProfileSyncPlan Analyze(
        ProfileStorageDocument local,
        ProfileStorageDocument remote,
        ProfileSyncBaselineDocument? baseline,
        string syncTargetLabel)
    {
        var keyLabels = BuildKeyLabelLookup(local, remote, baseline);
        var remoteToCanonicalKeyIds = BuildRemoteKeyIdAliasMap(local.ManagedKeys, remote.ManagedKeys);

        var localById = IndexProfilesById(local.Profiles);
        var remoteById = IndexProfilesById(remote.Profiles, remoteToCanonicalKeyIds);
        var baseById = baseline is not null
            ? IndexProfilesById(baseline.Profiles)
            : new Dictionary<Guid, SshConnectionProfile>();

        // Pair identical profiles that exist on both sides with different GUIDs (e.g., default Localhost SSH on two fresh installs).
        var unpairedLocalIds = new List<Guid>();
        foreach (var localId in localById.Keys)
        {
            if (!remoteById.ContainsKey(localId) && !baseById.ContainsKey(localId))
            {
                unpairedLocalIds.Add(localId);
            }
        }

        if (unpairedLocalIds.Count > 0)
        {
            var matchedRemoteIds = new HashSet<Guid>(remoteById.Keys.Where(id => localById.ContainsKey(id) || baseById.ContainsKey(id)));
            foreach (var localId in unpairedLocalIds)
            {
                var localProfile = localById[localId];
                Guid? matchingRemoteId = null;
                foreach (var (remId, remProfile) in remoteById)
                {
                    if (matchedRemoteIds.Contains(remId) || baseById.ContainsKey(remId) || localById.ContainsKey(remId))
                    {
                        continue;
                    }

                    if (AreProfilesSemanticallyEqual(localProfile, remProfile))
                    {
                        matchingRemoteId = remId;
                        break;
                    }
                }

                if (matchingRemoteId is { } oldRemoteId)
                {
                    var remClone = remoteById[oldRemoteId].Clone();
                    remClone.Id = localId;
                    foreach (var pf in remClone.PortForwards)
                    {
                        pf.ProfileId = localId;
                    }
                    remoteById.Remove(oldRemoteId);
                    remoteById[localId] = remClone;
                    matchedRemoteIds.Add(localId);
                }
            }
        }

        // Preserve local display order first, then remote-only, then any deleted baseline entries.
        var orderedIds = new List<Guid>(localById.Count + remoteById.Count);
        var seenIds = new HashSet<Guid>();
        foreach (var p in local.Profiles)
        {
            if (seenIds.Add(p.Id))
            {
                orderedIds.Add(p.Id);
            }
        }
        foreach (var id in remoteById.Keys)
        {
            if (seenIds.Add(id))
            {
                orderedIds.Add(id);
            }
        }
        foreach (var id in baseById.Keys)
        {
            if (seenIds.Add(id))
            {
                orderedIds.Add(id);
            }
        }

        var slots = new List<ProfileSyncSlotPlan>(orderedIds.Count);
        var pendingItems = new List<ProfileSyncPendingItem>();
        var autoAddedToRemote = 0;
        var autoAddedToLocal = 0;

        foreach (var id in orderedIds)
        {
            localById.TryGetValue(id, out var loc);
            remoteById.TryGetValue(id, out var rem);
            baseById.TryGetValue(id, out var bas);

            if (loc is null && rem is null)
            {
                // Deleted on both sides: omit cleanly without prompting.
                continue;
            }

            if (loc is not null && rem is null)
            {
                if (bas is null)
                {
                    autoAddedToRemote++;
                    slots.Add(new ProfileSyncSlotPlan(id, ProfileSyncSlotAction.AutoAddToRemote, loc, null, null, null));
                }
                else
                {
                    var pending = new ProfileSyncPendingItem(
                        id,
                        GetDisplayName(loc),
                        loc.DisplayEndpoint,
                        ProfileSyncChangeKind.DeleteLocal,
                        "Removed from remote vault since last sync. Accept to delete locally, or decline to keep and re-add to remote.",
                        FieldChanges: [],
                        ProfileDetails: BuildProfileDetails(loc, keyLabels),
                        DefaultDecision: ProfileSyncDecision.DeclineDeleteAndRestore);
                    pendingItems.Add(pending);
                    slots.Add(new ProfileSyncSlotPlan(id, ProfileSyncSlotAction.PendingReview, loc, null, bas, pending));
                }
                continue;
            }

            if (loc is null && rem is not null)
            {
                if (bas is null)
                {
                    autoAddedToLocal++;
                    slots.Add(new ProfileSyncSlotPlan(id, ProfileSyncSlotAction.AutoAddToLocal, null, rem, null, null));
                }
                else
                {
                    var pending = new ProfileSyncPendingItem(
                        id,
                        GetDisplayName(rem),
                        rem.DisplayEndpoint,
                        ProfileSyncChangeKind.DeleteRemote,
                        "Removed locally since last sync. Accept to delete from remote, or decline to keep and add back locally.",
                        FieldChanges: [],
                        ProfileDetails: BuildProfileDetails(rem, keyLabels),
                        DefaultDecision: ProfileSyncDecision.DeclineDeleteAndRestore);
                    pendingItems.Add(pending);
                    slots.Add(new ProfileSyncSlotPlan(id, ProfileSyncSlotAction.PendingReview, null, rem, bas, pending));
                }
                continue;
            }

            // Both loc and rem are non-null.
            if (AreProfilesSemanticallyEqual(loc!, rem!))
            {
                slots.Add(new ProfileSyncSlotPlan(id, ProfileSyncSlotAction.Unchanged, loc, rem, bas, null));
                continue;
            }

            var locMatchesBase = bas is not null && AreProfilesSemanticallyEqual(loc!, bas);
            var remMatchesBase = bas is not null && AreProfilesSemanticallyEqual(rem!, bas);

            ProfileSyncChangeKind kind;
            string summary;
            IReadOnlyList<ProfileSyncFieldChange> fieldDiffs;
            ProfileSyncDecision defaultDecision;

            if (locMatchesBase && !remMatchesBase)
            {
                kind = ProfileSyncChangeKind.UpdateLocal;
                summary = "Modified on remote since last sync. Confirm to update your local profile with remote changes.";
                fieldDiffs = ComputeFieldDiffs(loc!, rem!, keyLabels);
                defaultDecision = ProfileSyncDecision.ApplyUpdateLocal;
            }
            else if (remMatchesBase && !locMatchesBase)
            {
                kind = ProfileSyncChangeKind.UpdateRemote;
                summary = "Modified locally since last sync. Confirm to update the remote profile with your local changes.";
                fieldDiffs = ComputeFieldDiffs(rem!, loc!, keyLabels);
                defaultDecision = ProfileSyncDecision.ApplyUpdateRemote;
            }
            else
            {
                kind = ProfileSyncChangeKind.Conflict;
                summary = bas is null
                    ? "Differs between local and remote (no prior baseline). Choose whether to keep Local or Remote, or Skip."
                    : "Modified on both local and remote since last sync. Choose which version to keep, or Skip.";
                // Show Local vs Remote in field table (Before = Remote, After = Local).
                fieldDiffs = ComputeFieldDiffs(rem!, loc!, keyLabels);
                defaultDecision = ProfileSyncDecision.Skip;
            }

            var changeItem = new ProfileSyncPendingItem(
                id,
                GetDisplayName(loc!),
                loc!.DisplayEndpoint,
                kind,
                summary,
                fieldDiffs,
                ProfileDetails: [],
                defaultDecision);
            pendingItems.Add(changeItem);
            slots.Add(new ProfileSyncSlotPlan(id, ProfileSyncSlotAction.PendingReview, loc, rem, bas, changeItem));
        }

        return new ProfileSyncPlan(
            local,
            remote,
            baseline,
            syncTargetLabel,
            slots,
            pendingItems,
            autoAddedToRemote,
            autoAddedToLocal,
            remoteToCanonicalKeyIds);
    }

    /// <summary>
    /// Applies automatic additions and user decisions to produce the final Local, Remote, and Baseline documents.
    /// </summary>
    public static ProfileSyncApplyResult Apply(
        ProfileSyncPlan plan,
        IReadOnlyDictionary<Guid, ProfileSyncDecision>? decisions,
        string syncTargetKey)
    {
        var finalLocalProfiles = new List<SshConnectionProfile>(plan.Slots.Count);
        var finalRemoteProfiles = new List<SshConnectionProfile>(plan.Slots.Count);
        var nextBaselineProfiles = new List<SshConnectionProfile>(plan.Slots.Count);

        var localChanged = false;
        var remoteChanged = false;
        var addedToLocal = 0;
        var addedToRemote = 0;
        var updatedLocal = 0;
        var updatedRemote = 0;
        var deletedLocal = 0;
        var deletedRemote = 0;
        var restoredToLocal = 0;
        var restoredToRemote = 0;
        var skipped = 0;

        foreach (var slot in plan.Slots)
        {
            switch (slot.Action)
            {
                case ProfileSyncSlotAction.Unchanged:
                {
                    var mergedLastConnected = MaxTimestamp(slot.LocalProfile!.LastConnected, slot.RemoteProfile!.LastConnected);
                    var locOut = slot.LocalProfile.Clone();
                    var remOut = slot.RemoteProfile.Clone();
                    locOut.LastConnected = mergedLastConnected;
                    remOut.LastConnected = mergedLastConnected;
                    finalLocalProfiles.Add(locOut);
                    finalRemoteProfiles.Add(remOut);
                    nextBaselineProfiles.Add(CloneForBaseline(locOut));
                    break;
                }

                case ProfileSyncSlotAction.AutoAddToRemote:
                {
                    var locOut = slot.LocalProfile!.Clone();
                    var remOut = locOut.Clone();
                    finalLocalProfiles.Add(locOut);
                    finalRemoteProfiles.Add(remOut);
                    nextBaselineProfiles.Add(CloneForBaseline(locOut));
                    addedToRemote++;
                    remoteChanged = true;
                    break;
                }

                case ProfileSyncSlotAction.AutoAddToLocal:
                {
                    var remOut = slot.RemoteProfile!.Clone();
                    var locOut = remOut.Clone();
                    finalLocalProfiles.Add(locOut);
                    finalRemoteProfiles.Add(remOut);
                    nextBaselineProfiles.Add(CloneForBaseline(remOut));
                    addedToLocal++;
                    localChanged = true;
                    break;
                }

                case ProfileSyncSlotAction.PendingReview:
                {
                    var item = slot.PendingItem!;
                    var decision = decisions is not null && decisions.TryGetValue(item.ProfileId, out var chosen)
                        ? chosen
                        : item.DefaultDecision;

                    switch (item.Kind)
                    {
                        case ProfileSyncChangeKind.UpdateLocal:
                            if (decision == ProfileSyncDecision.ApplyUpdateLocal)
                            {
                                var mergedTs = MaxTimestamp(slot.LocalProfile!.LastConnected, slot.RemoteProfile!.LastConnected);
                                var remOut = slot.RemoteProfile.Clone();
                                remOut.LastConnected = mergedTs;
                                var locOut = remOut.Clone();
                                finalLocalProfiles.Add(locOut);
                                finalRemoteProfiles.Add(remOut);
                                nextBaselineProfiles.Add(CloneForBaseline(remOut));
                                updatedLocal++;
                                localChanged = true;
                            }
                            else
                            {
                                KeepBothUnchanged(slot, finalLocalProfiles, finalRemoteProfiles, nextBaselineProfiles);
                                skipped++;
                            }
                            break;

                        case ProfileSyncChangeKind.UpdateRemote:
                            if (decision == ProfileSyncDecision.ApplyUpdateRemote)
                            {
                                var mergedTs = MaxTimestamp(slot.LocalProfile!.LastConnected, slot.RemoteProfile!.LastConnected);
                                var locOut = slot.LocalProfile.Clone();
                                locOut.LastConnected = mergedTs;
                                var remOut = locOut.Clone();
                                finalLocalProfiles.Add(locOut);
                                finalRemoteProfiles.Add(remOut);
                                nextBaselineProfiles.Add(CloneForBaseline(locOut));
                                updatedRemote++;
                                remoteChanged = true;
                            }
                            else
                            {
                                KeepBothUnchanged(slot, finalLocalProfiles, finalRemoteProfiles, nextBaselineProfiles);
                                skipped++;
                            }
                            break;

                        case ProfileSyncChangeKind.Conflict:
                            if (decision == ProfileSyncDecision.ApplyUpdateLocal)
                            {
                                var mergedTs = MaxTimestamp(slot.LocalProfile!.LastConnected, slot.RemoteProfile!.LastConnected);
                                var remOut = slot.RemoteProfile.Clone();
                                remOut.LastConnected = mergedTs;
                                var locOut = remOut.Clone();
                                finalLocalProfiles.Add(locOut);
                                finalRemoteProfiles.Add(remOut);
                                nextBaselineProfiles.Add(CloneForBaseline(remOut));
                                updatedLocal++;
                                localChanged = true;
                            }
                            else if (decision == ProfileSyncDecision.ApplyUpdateRemote)
                            {
                                var mergedTs = MaxTimestamp(slot.LocalProfile!.LastConnected, slot.RemoteProfile!.LastConnected);
                                var locOut = slot.LocalProfile.Clone();
                                locOut.LastConnected = mergedTs;
                                var remOut = locOut.Clone();
                                finalLocalProfiles.Add(locOut);
                                finalRemoteProfiles.Add(remOut);
                                nextBaselineProfiles.Add(CloneForBaseline(locOut));
                                updatedRemote++;
                                remoteChanged = true;
                            }
                            else
                            {
                                KeepBothUnchanged(slot, finalLocalProfiles, finalRemoteProfiles, nextBaselineProfiles);
                                skipped++;
                            }
                            break;

                        case ProfileSyncChangeKind.DeleteLocal:
                            if (decision == ProfileSyncDecision.AcceptDelete)
                            {
                                deletedLocal++;
                                localChanged = true;
                            }
                            else if (decision == ProfileSyncDecision.Skip)
                            {
                                finalLocalProfiles.Add(slot.LocalProfile!.Clone());
                                if (slot.BaselineProfile is not null)
                                {
                                    nextBaselineProfiles.Add(CloneForBaseline(slot.BaselineProfile));
                                }
                                skipped++;
                            }
                            else
                            {
                                // DeclineDeleteAndRestore: keep locally AND add back to remote.
                                var locOut = slot.LocalProfile!.Clone();
                                var remOut = locOut.Clone();
                                finalLocalProfiles.Add(locOut);
                                finalRemoteProfiles.Add(remOut);
                                nextBaselineProfiles.Add(CloneForBaseline(locOut));
                                restoredToRemote++;
                                remoteChanged = true;
                            }
                            break;

                        case ProfileSyncChangeKind.DeleteRemote:
                            if (decision == ProfileSyncDecision.AcceptDelete)
                            {
                                deletedRemote++;
                                remoteChanged = true;
                            }
                            else if (decision == ProfileSyncDecision.Skip)
                            {
                                finalRemoteProfiles.Add(slot.RemoteProfile!.Clone());
                                if (slot.BaselineProfile is not null)
                                {
                                    nextBaselineProfiles.Add(CloneForBaseline(slot.BaselineProfile));
                                }
                                skipped++;
                            }
                            else
                            {
                                // DeclineDeleteAndRestore: keep remotely AND add back to local.
                                var remOut = slot.RemoteProfile!.Clone();
                                var locOut = remOut.Clone();
                                finalLocalProfiles.Add(locOut);
                                finalRemoteProfiles.Add(remOut);
                                nextBaselineProfiles.Add(CloneForBaseline(remOut));
                                restoredToLocal++;
                                localChanged = true;
                            }
                            break;
                    }
                    break;
                }
            }
        }

        // Merge managed SSH keys: auto-add new keys both ways, protect keys referenced by surviving profiles,
        // and only propagate deletion of unreferenced baseline keys.
        var (finalLocalKeys, finalRemoteKeys, nextBaselineKeys, keysChangedLocal, keysChangedRemote) = MergeManagedKeys(
            plan.Local.ManagedKeys,
            plan.Remote.ManagedKeys,
            plan.Baseline?.ManagedKeys ?? [],
            plan.RemoteToCanonicalKeyIds,
            finalLocalProfiles,
            finalRemoteProfiles);

        localChanged |= keysChangedLocal;
        remoteChanged |= keysChangedRemote;

        var finalLocalDoc = new ProfileStorageDocument
        {
            SchemaVersion = 2,
            Profiles = finalLocalProfiles,
            ManagedKeys = finalLocalKeys
        };

        var finalRemoteDoc = new ProfileStorageDocument
        {
            SchemaVersion = 2,
            Profiles = finalRemoteProfiles,
            ManagedKeys = finalRemoteKeys
        };

        var nextBaselineDoc = new ProfileSyncBaselineDocument
        {
            SchemaVersion = 1,
            SyncTargetKey = syncTargetKey,
            Profiles = nextBaselineProfiles,
            ManagedKeys = nextBaselineKeys
        };

        var direction = (localChanged, remoteChanged) switch
        {
            (true, true) => "Merged",
            (true, false) => "Downloaded",
            (false, true) => "Uploaded",
            _ => "UpToDate"
        };

        var summary = BuildSummaryMessage(
            plan.SyncTargetLabel,
            localChanged,
            remoteChanged,
            addedToLocal,
            addedToRemote,
            updatedLocal,
            updatedRemote,
            deletedLocal,
            deletedRemote,
            restoredToLocal,
            restoredToRemote,
            skipped,
            keysChangedLocal,
            keysChangedRemote);

        return new ProfileSyncApplyResult(
            finalLocalDoc,
            finalRemoteDoc,
            nextBaselineDoc,
            localChanged,
            remoteChanged,
            addedToLocal,
            addedToRemote,
            updatedLocal,
            updatedRemote,
            deletedLocal,
            deletedRemote,
            restoredToLocal,
            restoredToRemote,
            skipped,
            direction,
            summary);
    }

    private static void KeepBothUnchanged(
        ProfileSyncSlotPlan slot,
        List<SshConnectionProfile> finalLocalProfiles,
        List<SshConnectionProfile> finalRemoteProfiles,
        List<SshConnectionProfile> nextBaselineProfiles)
    {
        if (slot.LocalProfile is not null)
        {
            finalLocalProfiles.Add(slot.LocalProfile.Clone());
        }
        if (slot.RemoteProfile is not null)
        {
            finalRemoteProfiles.Add(slot.RemoteProfile.Clone());
        }
        if (slot.BaselineProfile is not null)
        {
            nextBaselineProfiles.Add(CloneForBaseline(slot.BaselineProfile));
        }
    }

    private static (
        List<ManagedSshKey> FinalLocal,
        List<ManagedSshKey> FinalRemote,
        List<ManagedSshKeyBaselineEntry> NextBaseline,
        bool ChangedLocal,
        bool ChangedRemote) MergeManagedKeys(
        IReadOnlyList<ManagedSshKey> localKeys,
        IReadOnlyList<ManagedSshKey> remoteKeys,
        IReadOnlyList<ManagedSshKeyBaselineEntry> baselineKeys,
        IReadOnlyDictionary<Guid, Guid> remoteToCanonicalKeyIds,
        IReadOnlyList<SshConnectionProfile> finalLocalProfiles,
        IReadOnlyList<SshConnectionProfile> finalRemoteProfiles)
    {
        var localById = localKeys.GroupBy(k => k.Id).ToDictionary(g => g.Key, g => CloneKey(g.First()));
        var remoteById = new Dictionary<Guid, ManagedSshKey>();
        foreach (var rk in remoteKeys)
        {
            var canonicalId = remoteToCanonicalKeyIds.TryGetValue(rk.Id, out var mapped) ? mapped : rk.Id;
            if (!remoteById.ContainsKey(canonicalId))
            {
                var cloned = CloneKey(rk);
                cloned.Id = canonicalId;
                remoteById[canonicalId] = cloned;
            }
        }
        var baseIds = baselineKeys.Select(b => b.Id).ToHashSet();

        var referencedLocal = new HashSet<Guid>();
        foreach (var p in finalLocalProfiles)
        {
            if (p.PrivateKeyId is { } kid)
            {
                referencedLocal.Add(kid);
            }
        }

        var referencedRemote = new HashSet<Guid>();
        foreach (var p in finalRemoteProfiles)
        {
            if (p.PrivateKeyId is { } kid)
            {
                referencedRemote.Add(kid);
            }
        }

        var allKeyIds = new List<Guid>();
        var seen = new HashSet<Guid>();
        foreach (var k in localKeys)
        {
            if (seen.Add(k.Id)) allKeyIds.Add(k.Id);
        }
        foreach (var id in remoteById.Keys)
        {
            if (seen.Add(id)) allKeyIds.Add(id);
        }

        var finalLocal = new List<ManagedSshKey>();
        var finalRemote = new List<ManagedSshKey>();
        var nextBaseline = new List<ManagedSshKeyBaselineEntry>();
        var changedLocal = false;
        var changedRemote = false;

        foreach (var id in allKeyIds)
        {
            localById.TryGetValue(id, out var locKey);
            remoteById.TryGetValue(id, out var remKey);
            var inBase = baseIds.Contains(id);

            if (locKey is not null && remKey is not null)
            {
                finalLocal.Add(locKey);
                finalRemote.Add(remKey);
                nextBaseline.Add(new ManagedSshKeyBaselineEntry { Id = id, Name = locKey.Name, Fingerprint = locKey.Fingerprint });
            }
            else if (locKey is not null)
            {
                // Present only locally. Remove only if it was in baseline AND nothing anywhere references it.
                if (inBase && !referencedLocal.Contains(id) && !referencedRemote.Contains(id))
                {
                    changedLocal = true;
                }
                else
                {
                    finalLocal.Add(locKey);
                    finalRemote.Add(CloneKey(locKey));
                    nextBaseline.Add(new ManagedSshKeyBaselineEntry { Id = id, Name = locKey.Name, Fingerprint = locKey.Fingerprint });
                    changedRemote = true;
                }
            }
            else if (remKey is not null)
            {
                // Present only remotely. Remove only if it was in baseline AND nothing anywhere references it.
                if (inBase && !referencedLocal.Contains(id) && !referencedRemote.Contains(id))
                {
                    changedRemote = true;
                }
                else
                {
                    finalLocal.Add(CloneKey(remKey));
                    finalRemote.Add(remKey);
                    nextBaseline.Add(new ManagedSshKeyBaselineEntry { Id = id, Name = remKey.Name, Fingerprint = remKey.Fingerprint });
                    changedLocal = true;
                }
            }
        }

        return (finalLocal, finalRemote, nextBaseline, changedLocal, changedRemote);
    }

    private static Dictionary<Guid, Guid> BuildRemoteKeyIdAliasMap(
        IReadOnlyList<ManagedSshKey> localKeys,
        IReadOnlyList<ManagedSshKey> remoteKeys)
    {
        var map = new Dictionary<Guid, Guid>();
        var localIds = localKeys.Select(k => k.Id).ToHashSet();
        var localByFingerprint = new Dictionary<string, Guid>(StringComparer.Ordinal);
        foreach (var k in localKeys)
        {
            if (!string.IsNullOrWhiteSpace(k.Fingerprint) && !localByFingerprint.ContainsKey(k.Fingerprint))
            {
                localByFingerprint[k.Fingerprint] = k.Id;
            }
        }

        foreach (var rk in remoteKeys)
        {
            if (localIds.Contains(rk.Id))
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(rk.Fingerprint) &&
                localByFingerprint.TryGetValue(rk.Fingerprint, out var matchingLocalId))
            {
                map[rk.Id] = matchingLocalId;
            }
        }

        return map;
    }

    private static Dictionary<Guid, SshConnectionProfile> IndexProfilesById(
        IReadOnlyList<SshConnectionProfile> profiles,
        IReadOnlyDictionary<Guid, Guid>? keyAliasMap = null)
    {
        var dict = new Dictionary<Guid, SshConnectionProfile>(profiles.Count);
        foreach (var profile in profiles)
        {
            var cloned = profile.Clone();
            if (keyAliasMap is not null &&
                cloned.PrivateKeyId is { } kid &&
                keyAliasMap.TryGetValue(kid, out var canonicalKid))
            {
                cloned.PrivateKeyId = canonicalKid;
            }

            foreach (var pf in cloned.PortForwards)
            {
                pf.ProfileId = cloned.Id;
            }

            dict[cloned.Id] = cloned;
        }
        return dict;
    }

    private static Dictionary<Guid, string> BuildKeyLabelLookup(
        ProfileStorageDocument local,
        ProfileStorageDocument remote,
        ProfileSyncBaselineDocument? baseline)
    {
        var lookup = new Dictionary<Guid, string>();
        if (baseline is not null)
        {
            foreach (var k in baseline.ManagedKeys)
            {
                if (!lookup.ContainsKey(k.Id))
                {
                    lookup[k.Id] = string.IsNullOrWhiteSpace(k.Name) ? k.Fingerprint : k.Name;
                }
            }
        }

        foreach (var k in remote.ManagedKeys)
        {
            lookup[k.Id] = k.DisplayLabel;
        }

        foreach (var k in local.ManagedKeys)
        {
            lookup[k.Id] = k.DisplayLabel;
        }

        return lookup;
    }

    private static IReadOnlyList<string> BuildProfileDetails(
        SshConnectionProfile profile,
        IReadOnlyDictionary<Guid, string> keyLabels)
    {
        var details = new List<string>(4)
        {
            $"Endpoint: {profile.DisplayEndpoint}",
            $"Auth: {profile.AuthSummary}"
        };

        if (profile.UsePrivateKey && profile.PrivateKeyId is { } keyId)
        {
            details.Add($"SSH Key: {FormatKeyLabel(keyId, keyLabels)}");
        }

        if (profile.PortForwards.Count > 0)
        {
            details.Add($"Port Forwards ({profile.PortForwards.Count}): {FormatPortForwards(profile.PortForwards)}");
        }

        return details;
    }

    private static string BuildSummaryMessage(
        string syncTargetLabel,
        bool localChanged,
        bool remoteChanged,
        int addedToLocal,
        int addedToRemote,
        int updatedLocal,
        int updatedRemote,
        int deletedLocal,
        int deletedRemote,
        int restoredToLocal,
        int restoredToRemote,
        int skipped,
        bool keysChangedLocal,
        bool keysChangedRemote)
    {
        if (!localChanged && !remoteChanged)
        {
            return skipped > 0
                ? $"No changes applied to {syncTargetLabel} ({skipped} skipped)."
                : $"Profiles are in sync with {syncTargetLabel}.";
        }

        var parts = new List<string>();
        if (addedToLocal > 0) parts.Add($"{addedToLocal} added to local");
        if (addedToRemote > 0) parts.Add($"{addedToRemote} added to remote");
        if (updatedLocal > 0) parts.Add($"{updatedLocal} updated locally");
        if (updatedRemote > 0) parts.Add($"{updatedRemote} updated remotely");
        if (deletedLocal > 0) parts.Add($"{deletedLocal} deleted locally");
        if (deletedRemote > 0) parts.Add($"{deletedRemote} deleted remotely");
        if (restoredToLocal > 0) parts.Add($"{restoredToLocal} restored to local");
        if (restoredToRemote > 0) parts.Add($"{restoredToRemote} restored to remote");
        if (skipped > 0) parts.Add($"{skipped} skipped");

        if (parts.Count == 0 && (keysChangedLocal || keysChangedRemote))
        {
            parts.Add("SSH keys synced");
        }

        return $"Synced with {syncTargetLabel}: {string.Join(", ", parts)}.";
    }

    private static ManagedSshKey CloneKey(ManagedSshKey source) => new()
    {
        Id = source.Id,
        Name = source.Name,
        Algorithm = source.Algorithm,
        KeyBits = source.KeyBits,
        Fingerprint = source.Fingerprint,
        PublicKeyOpenSsh = source.PublicKeyOpenSsh,
        PrivateKeyPem = source.PrivateKeyPem,
        CreatedAt = source.CreatedAt
    };

    private static DateTimeOffset? MaxTimestamp(DateTimeOffset? a, DateTimeOffset? b)
    {
        if (a is null) return b;
        if (b is null) return a;
        return a.Value >= b.Value ? a : b;
    }

    private static string GetDisplayName(SshConnectionProfile p) =>
        string.IsNullOrWhiteSpace(p.Name) ? p.DisplayEndpoint : p.Name;

    private static string Norm(string? s) => string.IsNullOrWhiteSpace(s) ? string.Empty : s.Trim();

    private static bool AreAlgorithmListsEqual(IReadOnlyList<string>? a, IReadOnlyList<string>? b)
    {
        var countA = a?.Count ?? 0;
        var countB = b?.Count ?? 0;
        if (countA != countB) return false;
        if (countA == 0) return true;
        for (var i = 0; i < countA; i++)
        {
            if (!string.Equals(a![i], b![i], StringComparison.Ordinal))
            {
                return false;
            }
        }
        return true;
    }

    private static bool ArePortForwardsEqual(IReadOnlyList<SshPortForwardRule>? a, IReadOnlyList<SshPortForwardRule>? b)
    {
        var countA = a?.Count ?? 0;
        var countB = b?.Count ?? 0;
        if (countA != countB) return false;
        if (countA == 0) return true;

        var listA = CanonicalizeRules(a!);
        var listB = CanonicalizeRules(b!);
        for (var i = 0; i < listA.Count; i++)
        {
            if (!listA[i].Equals(listB[i]))
            {
                return false;
            }
        }
        return true;
    }

    private static List<(Guid Id, PortForwardType Type, string Name, string BoundHost, int BoundPort, string TargetHost, int TargetPort, bool AutoStart)>
        CanonicalizeRules(IReadOnlyList<SshPortForwardRule> rules)
    {
        return rules
            .Select(r => (
                r.Id,
                r.ForwardType,
                Norm(r.Name),
                Norm(r.BoundHost),
                r.BoundPort,
                Norm(r.TargetHost),
                r.TargetPort,
                r.AutoStart))
            .OrderBy(t => t.Id)
            .ToList();
    }

    private static void AddTextDiff(
        List<ProfileSyncFieldChange> diffs,
        string field,
        string before,
        string after,
        StringComparison comparison)
    {
        if (!string.Equals(before, after, comparison))
        {
            diffs.Add(new ProfileSyncFieldChange(
                field,
                string.IsNullOrEmpty(before) ? "(empty)" : before,
                string.IsNullOrEmpty(after) ? "(empty)" : after));
        }
    }

    private static void AddBoolDiff(List<ProfileSyncFieldChange> diffs, string field, bool before, bool after)
    {
        if (before != after)
        {
            diffs.Add(new ProfileSyncFieldChange(field, before ? "Enabled" : "Disabled", after ? "Enabled" : "Disabled"));
        }
    }

    private static void AddSecretDiff(List<ProfileSyncFieldChange> diffs, string field, string before, string after)
    {
        var hashBefore = HashSecretForBaseline(before);
        var hashAfter = HashSecretForBaseline(after);
        if (string.Equals(hashBefore, hashAfter, StringComparison.Ordinal))
        {
            return;
        }

        var beforeLabel = string.IsNullOrEmpty(hashBefore) ? "(not set)" : "(set)";
        var afterLabel = string.IsNullOrEmpty(hashAfter)
            ? "(cleared)"
            : (string.IsNullOrEmpty(hashBefore) ? "(set)" : "(changed)");
        diffs.Add(new ProfileSyncFieldChange(field, beforeLabel, afterLabel));
    }

    private static string FormatKeyLabel(Guid? keyId, IReadOnlyDictionary<Guid, string>? keyLabels)
    {
        if (keyId is null)
        {
            return "(none)";
        }

        return keyLabels is not null && keyLabels.TryGetValue(keyId.Value, out var label) && !string.IsNullOrWhiteSpace(label)
            ? label
            : keyId.Value.ToString("D");
    }

    private static string FormatKeepAlive(int seconds) =>
        seconds <= 0 ? "0s (Disabled)" : $"{seconds}s";

    private static string FormatAlgorithmList(IReadOnlyList<string>? items) =>
        items is { Count: > 0 } ? string.Join(", ", items) : "(default)";

    private static string FormatPortForwards(IReadOnlyList<SshPortForwardRule>? rules)
    {
        if (rules is not { Count: > 0 })
        {
            return "(none)";
        }

        return string.Join("; ", rules.Select(r =>
            $"{(string.IsNullOrWhiteSpace(r.Name) ? r.MappingSummary : r.Name)} [{r.TypeBadge}: {r.MappingSummary}, Auto={(r.AutoStart ? "On" : "Off")}]"));
    }
}
