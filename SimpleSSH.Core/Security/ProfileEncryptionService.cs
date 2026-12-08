using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SimpleSSH.Core.Models;
using SimpleSSH.Core.Serialization;

namespace SimpleSSH.Core.Security;

/// <summary>
/// Encrypts and decrypts profile/key storage documents using .NET built-in AEAD cryptography:
/// AES-256-GCM with 600,000-iteration PBKDF2-HMAC-SHA512 key derivation and authenticated header AAD.
/// </summary>
public static class ProfileEncryptionService
{
    public const string ExpectedFormat = "SimpleSSH-Encrypted-Profiles";
    public const int CurrentVersion = 1;
    public const int DefaultIterations = 600_000;
    private const int KeySizeBytes = 32;   // AES-256
    private const int SaltSizeBytes = 32;  // 256-bit random salt
    private const int NonceSizeBytes = 12; // 96-bit GCM nonce
    private const int TagSizeBytes = 16;   // 128-bit GCM auth tag

    private static ReadOnlySpan<byte> AssociatedData => "SimpleSSH-Encrypted-Profiles:v1"u8;

    public static bool IsEncryptedJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return false;
        }

        try
        {
            var trimmed = json.AsSpan().TrimStart();
            if (trimmed.IsEmpty || trimmed[0] != '{')
            {
                return false;
            }

            var envelope = JsonSerializer.Deserialize(json, SimpleSshJsonContext.Default.EncryptedProfileEnvelope);
            return envelope is not null &&
                   string.Equals(envelope.Format, ExpectedFormat, StringComparison.Ordinal) &&
                   !string.IsNullOrEmpty(envelope.Salt) &&
                   !string.IsNullOrEmpty(envelope.Nonce) &&
                   !string.IsNullOrEmpty(envelope.Tag) &&
                   !string.IsNullOrEmpty(envelope.Ciphertext);
        }
        catch
        {
            return false;
        }
    }

    public static string Encrypt(string plaintextJson, string password)
    {
        ArgumentException.ThrowIfNullOrEmpty(password);

        var plaintextBytes = Encoding.UTF8.GetBytes(plaintextJson);
        var salt = RandomNumberGenerator.GetBytes(SaltSizeBytes);
        var nonce = RandomNumberGenerator.GetBytes(NonceSizeBytes);
        var tag = new byte[TagSizeBytes];
        var ciphertext = new byte[plaintextBytes.Length];
        var key = Rfc2898DeriveBytes.Pbkdf2(
            Encoding.UTF8.GetBytes(password),
            salt,
            DefaultIterations,
            HashAlgorithmName.SHA512,
            KeySizeBytes);

        try
        {
            using var aes = new AesGcm(key, TagSizeBytes);
            aes.Encrypt(nonce, plaintextBytes, ciphertext, tag, AssociatedData);

            var envelope = new EncryptedProfileEnvelope
            {
                Format = ExpectedFormat,
                Version = CurrentVersion,
                Kdf = "PBKDF2-HMAC-SHA512",
                Iterations = DefaultIterations,
                Cipher = "AES-256-GCM",
                Salt = Convert.ToBase64String(salt),
                Nonce = Convert.ToBase64String(nonce),
                Tag = Convert.ToBase64String(tag),
                Ciphertext = Convert.ToBase64String(ciphertext)
            };

            return JsonSerializer.Serialize(envelope, SimpleSshJsonContext.Default.EncryptedProfileEnvelope);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(plaintextBytes);
        }
    }

    public static bool TryDecrypt(string envelopeJson, string password, out string plaintextJson, out string error)
    {
        plaintextJson = string.Empty;
        error = string.Empty;

        if (string.IsNullOrEmpty(password))
        {
            error = "Password cannot be empty.";
            return false;
        }

        EncryptedProfileEnvelope? envelope;
        try
        {
            envelope = JsonSerializer.Deserialize(envelopeJson, SimpleSshJsonContext.Default.EncryptedProfileEnvelope);
        }
        catch
        {
            error = "Encrypted profile storage file is not valid JSON.";
            return false;
        }

        if (envelope is null || !string.Equals(envelope.Format, ExpectedFormat, StringComparison.Ordinal))
        {
            error = "Unrecognized encrypted profile storage format.";
            return false;
        }

        if (envelope.Version != CurrentVersion ||
            !string.Equals(envelope.Cipher, "AES-256-GCM", StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(envelope.Kdf, "PBKDF2-HMAC-SHA512", StringComparison.OrdinalIgnoreCase) ||
            envelope.Iterations is < 10_000 or > 10_000_000)
        {
            error = "Unsupported encryption version or cipher parameters in profile storage file.";
            return false;
        }

        byte[] salt, nonce, tag, ciphertext;
        try
        {
            salt = Convert.FromBase64String(envelope.Salt);
            nonce = Convert.FromBase64String(envelope.Nonce);
            tag = Convert.FromBase64String(envelope.Tag);
            ciphertext = Convert.FromBase64String(envelope.Ciphertext);
        }
        catch (FormatException)
        {
            error = "Encrypted profile storage file is corrupted (invalid Base64 fields).";
            return false;
        }

        if (nonce.Length != NonceSizeBytes || tag.Length != TagSizeBytes || salt.Length < 16)
        {
            error = "Encrypted profile storage file has invalid cryptographic parameter lengths.";
            return false;
        }

        var plaintext = new byte[ciphertext.Length];
        var key = Rfc2898DeriveBytes.Pbkdf2(
            Encoding.UTF8.GetBytes(password),
            salt,
            envelope.Iterations,
            HashAlgorithmName.SHA512,
            KeySizeBytes);

        try
        {
            using var aes = new AesGcm(key, TagSizeBytes);
            aes.Decrypt(nonce, ciphertext, tag, plaintext, AssociatedData);
            plaintextJson = Encoding.UTF8.GetString(plaintext);
            return true;
        }
        catch (AuthenticationTagMismatchException)
        {
            error = "Incorrect password or corrupted encrypted profile file.";
            return false;
        }
        catch (CryptographicException)
        {
            error = "Incorrect password or corrupted encrypted profile file.";
            return false;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }
}
