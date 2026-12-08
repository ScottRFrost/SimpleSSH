using Renci.SshNet;

namespace SimpleSSH.Core.Security;

/// <summary>
/// Provides SSH.NET supported algorithms ordered from most secure to least secure,
/// with legacy/insecure algorithms unchecked by default.
/// </summary>
public static class SshAlgorithmCatalog
{
    private static readonly string[] EncryptionPriority =
    [
        // Secure (default enabled)
        "chacha20-poly1305@openssh.com",
        "aes256-gcm@openssh.com",
        "aes128-gcm@openssh.com",
        "aes256-ctr",
        "aes192-ctr",
        "aes128-ctr",
        // Insecure / legacy (unchecked by default)
        "aes256-cbc",
        "aes192-cbc",
        "aes128-cbc",
        "3des-cbc"
    ];

    private static readonly string[] KeyExchangePriority =
    [
        // Secure (default enabled)
        "mlkem768x25519-sha256",
        "sntrup761x25519-sha512",
        "sntrup761x25519-sha512@openssh.com",
        "curve25519-sha256",
        "curve25519-sha256@libssh.org",
        "ecdh-sha2-nistp521",
        "ecdh-sha2-nistp384",
        "ecdh-sha2-nistp256",
        "diffie-hellman-group18-sha512",
        "diffie-hellman-group16-sha512",
        "diffie-hellman-group-exchange-sha256",
        "diffie-hellman-group14-sha256",
        // Insecure / legacy SHA-1 (unchecked by default)
        "diffie-hellman-group-exchange-sha1",
        "diffie-hellman-group14-sha1",
        "diffie-hellman-group1-sha1"
    ];

    private static readonly string[] HostKeyPriority =
    [
        // Post-quantum hybrid & secure (default enabled)
        MlDsa44Ed25519Key.AlgorithmName,
        "ssh-ed25519-cert-v01@openssh.com",
        "ssh-ed25519",
        "ecdsa-sha2-nistp521-cert-v01@openssh.com",
        "ecdsa-sha2-nistp521",
        "ecdsa-sha2-nistp384-cert-v01@openssh.com",
        "ecdsa-sha2-nistp384",
        "ecdsa-sha2-nistp256-cert-v01@openssh.com",
        "ecdsa-sha2-nistp256",
        "rsa-sha2-512-cert-v01@openssh.com",
        "rsa-sha2-512",
        "rsa-sha2-256-cert-v01@openssh.com",
        "rsa-sha2-256",
        // Insecure / legacy SHA-1 RSA (unchecked by default)
        "ssh-rsa-cert-v01@openssh.com",
        "ssh-rsa"
    ];

    private static readonly string[] HmacPriority =
    [
        // Secure (default enabled)
        "hmac-sha2-512-etm@openssh.com",
        "hmac-sha2-256-etm@openssh.com",
        "hmac-sha2-512",
        "hmac-sha2-256",
        // Insecure / legacy SHA-1 (unchecked by default)
        "hmac-sha1-etm@openssh.com",
        "hmac-sha1"
    ];

    private static readonly HashSet<string> InsecureAlgorithms = new(StringComparer.Ordinal)
    {
        "aes256-cbc",
        "aes192-cbc",
        "aes128-cbc",
        "3des-cbc",
        "diffie-hellman-group-exchange-sha1",
        "diffie-hellman-group14-sha1",
        "diffie-hellman-group1-sha1",
        "ssh-rsa-cert-v01@openssh.com",
        "ssh-rsa",
        "hmac-sha1-etm@openssh.com",
        "hmac-sha1"
    };

    private static readonly HashSet<string> PostQuantumAlgorithms = new(StringComparer.Ordinal)
    {
        "mlkem768x25519-sha256",
        "sntrup761x25519-sha512",
        "sntrup761x25519-sha512@openssh.com",
        MlDsa44Ed25519Key.AlgorithmName,
        "ssh-mldsa44-ed25519-cert",
        "ssh-mldsa44-ed25519-cert-v01@openssh.com"
    };

    static SshAlgorithmCatalog()
    {
        var defaults = new ConnectionInfo(
            "localhost",
            "user",
            new NoneAuthenticationMethod("user"));

        DefaultEncryptions = OrderAlgorithms(defaults.Encryptions.Keys, EncryptionPriority);
        DefaultKeyExchangeAlgorithms = OrderAlgorithms(defaults.KeyExchangeAlgorithms.Keys, KeyExchangePriority);
        DefaultHostKeyAlgorithms = OrderAlgorithms(
            defaults.HostKeyAlgorithms.Keys.Append(MlDsa44Ed25519Key.AlgorithmName),
            HostKeyPriority);
        DefaultHmacAlgorithms = OrderAlgorithms(defaults.HmacAlgorithms.Keys, HmacPriority);

        SecureDefaultEncryptions = DefaultEncryptions.Where(IsDefaultEnabled).ToArray();
        SecureDefaultKeyExchangeAlgorithms = DefaultKeyExchangeAlgorithms.Where(IsDefaultEnabled).ToArray();
        SecureDefaultHostKeyAlgorithms = DefaultHostKeyAlgorithms.Where(IsDefaultEnabled).ToArray();
        SecureDefaultHmacAlgorithms = DefaultHmacAlgorithms.Where(IsDefaultEnabled).ToArray();
    }

    public static string[] DefaultEncryptions { get; }

    public static string[] DefaultKeyExchangeAlgorithms { get; }

    public static string[] DefaultHostKeyAlgorithms { get; }

    public static string[] DefaultHmacAlgorithms { get; }

    public static string[] SecureDefaultEncryptions { get; }

    public static string[] SecureDefaultKeyExchangeAlgorithms { get; }

    public static string[] SecureDefaultHostKeyAlgorithms { get; }

    public static string[] SecureDefaultHmacAlgorithms { get; }

    public static bool IsInsecure(string algorithmName) =>
        !string.IsNullOrWhiteSpace(algorithmName) && InsecureAlgorithms.Contains(algorithmName);

    public static bool IsPostQuantum(string algorithmName) =>
        !string.IsNullOrWhiteSpace(algorithmName) &&
        (PostQuantumAlgorithms.Contains(algorithmName) ||
         algorithmName.StartsWith("mlkem", StringComparison.OrdinalIgnoreCase) ||
         algorithmName.StartsWith("sntrup", StringComparison.OrdinalIgnoreCase) ||
         algorithmName.StartsWith("ssh-mldsa", StringComparison.OrdinalIgnoreCase));

    public static bool IsDefaultEnabled(string algorithmName) => !IsInsecure(algorithmName);

    private static string[] OrderAlgorithms(IEnumerable<string> supported, string[] preferredOrder)
    {
        var supportedSet = new HashSet<string>(supported, StringComparer.Ordinal);
        var added = new HashSet<string>(StringComparer.Ordinal);
        var ordered = new List<string>(supportedSet.Count);

        foreach (var name in preferredOrder)
        {
            if (!IsInsecure(name) && supportedSet.Contains(name) && added.Add(name))
            {
                ordered.Add(name);
            }
        }

        // Preserve any unrecognized SSH.NET algorithms after known secure algorithms and before known insecure ones.
        foreach (var name in supported)
        {
            if (!IsInsecure(name) && !preferredOrder.Contains(name, StringComparer.Ordinal) && added.Add(name))
            {
                ordered.Add(name);
            }
        }

        foreach (var name in preferredOrder)
        {
            if (IsInsecure(name) && supportedSet.Contains(name) && added.Add(name))
            {
                ordered.Add(name);
            }
        }

        return [.. ordered];
    }
}
