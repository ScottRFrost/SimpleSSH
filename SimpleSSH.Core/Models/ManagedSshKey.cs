using System.Text.Json.Serialization;
using SimpleSSH.Core.Security;

namespace SimpleSSH.Core.Models;

/// <summary>
/// Represents an SSH keypair stored and managed inside SimpleSSH.
/// </summary>
public sealed class ManagedSshKey
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public string Name { get; set; } = string.Empty;

    public string Algorithm { get; set; } = string.Empty;

    public int KeyBits { get; set; }

    public string Fingerprint { get; set; } = string.Empty;

    public string PublicKeyOpenSsh { get; set; } = string.Empty;

    public string PrivateKeyPem { get; set; } = string.Empty;

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    [JsonIgnore]
    public bool IsPostQuantum => SshAlgorithmCatalog.IsPostQuantum(Algorithm);

    [JsonIgnore]
    public string AlgorithmDisplay => KeyBits > 0 ? $"{Algorithm} ({KeyBits} bit)" : Algorithm;

    [JsonIgnore]
    public string DisplayLabel => string.IsNullOrWhiteSpace(Name)
        ? $"{AlgorithmDisplay}"
        : $"{Name} - {AlgorithmDisplay}";
}
