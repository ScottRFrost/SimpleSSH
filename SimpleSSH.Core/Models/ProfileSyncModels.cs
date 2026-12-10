namespace SimpleSSH.Core.Models;

/// <summary>
/// Categorizes how a saved SSH profile differs between the local vault, remote vault, and sync baseline.
/// </summary>
public enum ProfileSyncChangeKind
{
    UpdateLocal,
    UpdateRemote,
    Conflict,
    DeleteLocal,
    DeleteRemote
}

/// <summary>
/// User decision for a pending profile sync change, conflict, or deletion.
/// </summary>
public enum ProfileSyncDecision
{
    ApplyUpdateLocal,
    ApplyUpdateRemote,
    AcceptDelete,
    DeclineDeleteAndRestore,
    Skip
}

/// <summary>
/// Represents a single field-level difference between two versions of an SSH connection profile.
/// Secrets are always masked before constructing this record.
/// </summary>
public sealed record ProfileSyncFieldChange(
    string FieldName,
    string BeforeValue,
    string AfterValue);

/// <summary>
/// Describes a single profile requiring user confirmation during SFTP sync.
/// </summary>
public sealed record ProfileSyncPendingItem(
    Guid ProfileId,
    string ProfileName,
    string Endpoint,
    ProfileSyncChangeKind Kind,
    string Summary,
    IReadOnlyList<ProfileSyncFieldChange> FieldChanges,
    IReadOnlyList<string> ProfileDetails,
    ProfileSyncDecision DefaultDecision);

/// <summary>
/// Payload presented to the user when profile changes, conflicts, or deletions require confirmation.
/// </summary>
public sealed record ProfileSyncReviewRequest(
    string SyncTargetLabel,
    int AutoAddedToRemoteCount,
    int AutoAddedToLocalCount,
    IReadOnlyList<ProfileSyncPendingItem> PendingItems);

/// <summary>
/// Per-profile decisions returned by the interactive profile sync review prompt.
/// </summary>
public sealed record ProfileSyncReviewResponse(
    IReadOnlyDictionary<Guid, ProfileSyncDecision> Decisions);

/// <summary>
/// Non-secret baseline metadata for a managed SSH key used during 3-way profile sync.
/// </summary>
public sealed class ManagedSshKeyBaselineEntry
{
    public Guid Id { get; set; }

    public string Name { get; set; } = string.Empty;

    public string Fingerprint { get; set; } = string.Empty;
}

/// <summary>
/// Persisted 3-way sync baseline snapshot storing hashed secrets (never plaintext credentials) and key metadata.
/// </summary>
public sealed class ProfileSyncBaselineDocument
{
    public int SchemaVersion { get; set; } = 1;

    public string SyncTargetKey { get; set; } = string.Empty;

    public List<SshConnectionProfile> Profiles { get; set; } = [];

    public List<ManagedSshKeyBaselineEntry> ManagedKeys { get; set; } = [];
}
