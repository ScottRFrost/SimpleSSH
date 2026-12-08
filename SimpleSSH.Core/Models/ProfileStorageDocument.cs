namespace SimpleSSH.Core.Models;

/// <summary>
/// Versioned root JSON document for storing profiles and managed SSH keys together.
/// </summary>
public sealed class ProfileStorageDocument
{
    public int SchemaVersion { get; set; } = 2;

    public List<SshConnectionProfile> Profiles { get; set; } = [];

    public List<ManagedSshKey> ManagedKeys { get; set; } = [];
}
