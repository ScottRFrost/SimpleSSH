namespace SimpleSSH.Core.Models;

/// <summary>
/// Authenticated AES-256-GCM envelope storing encrypted profiles and managed SSH keys.
/// </summary>
public sealed class EncryptedProfileEnvelope
{
    public string Format { get; set; } = string.Empty;

    public int Version { get; set; }

    public string Kdf { get; set; } = string.Empty;

    public int Iterations { get; set; }

    public string Cipher { get; set; } = string.Empty;

    public string Salt { get; set; } = string.Empty;

    public string Nonce { get; set; } = string.Empty;

    public string Tag { get; set; } = string.Empty;

    public string Ciphertext { get; set; } = string.Empty;
}
