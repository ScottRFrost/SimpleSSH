using System.Buffers.Binary;
using System.Formats.Asn1;
using System.Security.Cryptography;
using System.Text;
using Org.BouncyCastle.Crypto;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Utilities;
using Org.BouncyCastle.OpenSsl;
using Org.BouncyCastle.Pkcs;
using Org.BouncyCastle.Security;
using Renci.SshNet;
using Renci.SshNet.Common;
using Renci.SshNet.Security;
using SimpleSSH.Core.Models;

namespace SimpleSSH.Core.Security;

public enum SshKeyType
{
    MlDsa44Ed25519,
    Ed25519,
    Rsa4096,
    Rsa2048,
    EcdsaP256,
    EcdsaP384,
    EcdsaP521
}

/// <summary>
/// Generates, imports (*.pem, *.ppk, *.bpk, OpenSSH, PKCS#1/8), and exports managed SSH keypairs.
/// </summary>
public sealed class SshKeyService
{
    public ManagedSshKey GenerateKey(string name, SshKeyType keyType)
    {
        var safeName = string.IsNullOrWhiteSpace(name) ? $"{keyType}-key" : name.Trim();

        if (keyType == SshKeyType.MlDsa44Ed25519)
        {
            using var mlDsaKey = MlDsa44Ed25519Key.Generate(safeName.Replace(' ', '_'));
            var mlDsaPem = MlDsa44Ed25519OpenSshCodec.EncodePrivateKeyPem(mlDsaKey, mlDsaKey.Comment, exportPassword: null);
            return BuildManagedMlDsaKey(safeName, mlDsaPem, mlDsaKey);
        }

        string privatePem;

        switch (keyType)
        {
            case SshKeyType.Ed25519:
            {
                var gen = new Ed25519KeyPairGenerator();
                gen.Init(new Ed25519KeyGenerationParameters(new SecureRandom()));
                var pair = gen.GenerateKeyPair();
                var openSshBlob = OpenSshPrivateKeyUtilities.EncodePrivateKey(pair.Private);
                privatePem = PemEncoding.WriteString("OPENSSH PRIVATE KEY", openSshBlob) + "\n";
                break;
            }
            case SshKeyType.Rsa4096:
            {
                using var rsa = RSA.Create(4096);
                privatePem = rsa.ExportPkcs8PrivateKeyPem() + "\n";
                break;
            }
            case SshKeyType.Rsa2048:
            {
                using var rsa = RSA.Create(2048);
                privatePem = rsa.ExportPkcs8PrivateKeyPem() + "\n";
                break;
            }
            case SshKeyType.EcdsaP256:
            {
                using var ec = ECDsa.Create(ECCurve.NamedCurves.nistP256);
                privatePem = ec.ExportPkcs8PrivateKeyPem() + "\n";
                break;
            }
            case SshKeyType.EcdsaP384:
            {
                using var ec = ECDsa.Create(ECCurve.NamedCurves.nistP384);
                privatePem = ec.ExportPkcs8PrivateKeyPem() + "\n";
                break;
            }
            case SshKeyType.EcdsaP521:
            {
                using var ec = ECDsa.Create(ECCurve.NamedCurves.nistP521);
                privatePem = ec.ExportPkcs8PrivateKeyPem() + "\n";
                break;
            }
            default:
                throw new ArgumentOutOfRangeException(nameof(keyType), keyType, null);
        }

        using var ms = new MemoryStream(Encoding.UTF8.GetBytes(privatePem));
        using var keyFile = new PrivateKeyFile(ms);
        return BuildManagedKey(safeName, privatePem, keyFile);
    }

    public (ManagedSshKey? Key, bool NeedsPassphrase, string Error) ImportKey(
        byte[] rawBytes,
        string fileName,
        string? passphrase)
    {
        if (rawBytes is null || rawBytes.Length == 0)
        {
            return (null, false, "The selected key file is empty.");
        }

        var suggestedName = Path.GetFileNameWithoutExtension(fileName);
        if (string.IsNullOrWhiteSpace(suggestedName))
        {
            suggestedName = "Imported SSH Key";
        }

        var text = DecodeTextIfPrintable(rawBytes);
        var isEncryptedText = text is not null && LooksEncryptedKeyText(text);

        // Pre-check OpenSSH/PEM/PPK encryption headers when no passphrase was supplied yet
        if (passphrase is null && isEncryptedText)
        {
            return (null, true, "Passphrase required to unlock encrypted private key.");
        }

        // Composite post-quantum OpenSSH keys (ssh-mldsa44-ed25519)
        if (text is not null && MlDsa44Ed25519OpenSshCodec.IsMlDsa44Ed25519OpenSshPem(text))
        {
            if (MlDsa44Ed25519OpenSshCodec.TryDecodePrivateKeyPem(text, passphrase, out var mlDsaKey, out var mlNeedsPass, out var mlErr) &&
                mlDsaKey is not null)
            {
                using (mlDsaKey)
                {
                    var normalizedMlPem = MlDsa44Ed25519OpenSshCodec.EncodePrivateKeyPem(mlDsaKey, mlDsaKey.Comment, exportPassword: null);
                    return (BuildManagedMlDsaKey(suggestedName, normalizedMlPem, mlDsaKey), false, string.Empty);
                }
            }

            if (mlNeedsPass || (isEncryptedText && !string.IsNullOrEmpty(passphrase)))
            {
                return (null, true, string.IsNullOrEmpty(mlErr)
                    ? "Incorrect passphrase or unable to decrypt key file."
                    : mlErr);
            }

            return (null, false, $"Could not import key '{fileName}': {mlErr}");
        }

        // For PKCS#8 PEMs (including external Ed25519 / ECDSA keys with [0] parameters),
        // decode via BouncyCastle + .NET first to avoid SSH.NET PKCS#8 parsing quirks.
        var isPkcs8Pem = text is not null &&
                         (text.Contains("BEGIN PRIVATE KEY", StringComparison.Ordinal) ||
                          text.Contains("BEGIN ENCRYPTED PRIVATE KEY", StringComparison.Ordinal));
        if (isPkcs8Pem)
        {
            if (TryParseDerOrPemViaDotNetAndBouncyCastle(rawBytes, text, passphrase, out var pkcs8Pem, out var pkcs8NeedsPass, out var pkcs8Err))
            {
                try
                {
                    using var ms = new MemoryStream(Encoding.UTF8.GetBytes(pkcs8Pem));
                    using var keyFile = new PrivateKeyFile(ms);
                    return (BuildManagedKey(suggestedName, pkcs8Pem, keyFile), false, string.Empty);
                }
                catch (Exception loadEx)
                {
                    return (null, false, $"Could not import key '{fileName}': {loadEx.Message}");
                }
            }

            if (pkcs8NeedsPass || (isEncryptedText && !string.IsNullOrEmpty(passphrase)))
            {
                return (null, true, string.IsNullOrEmpty(pkcs8Err)
                    ? "Incorrect passphrase or unable to decrypt key file."
                    : pkcs8Err);
            }
        }

        // 1. Primary path: SSH.NET PrivateKeyFile (OpenSSH, PKCS#1, SEC1 EC, PuTTY PPK v2/v3, SSH.COM)
        try
        {
            using var ms = new MemoryStream(rawBytes, writable: false);
            using var keyFile = string.IsNullOrEmpty(passphrase)
                ? new PrivateKeyFile(ms)
                : new PrivateKeyFile(ms, passphrase);

            var normalizedPem = NormalizeToUnencryptedPem(keyFile);
            return (BuildManagedKey(suggestedName, normalizedPem, keyFile), false, string.Empty);
        }
        catch (SshPassPhraseNullOrEmptyException)
        {
            return (null, true, "Passphrase required to unlock encrypted private key.");
        }
        catch (InvalidCipherTextException)
        {
            return (null, true, "Incorrect passphrase or unable to decrypt key file.");
        }
        catch (SshException ex) when (LooksLikeWrongPassphraseError(ex.Message))
        {
            return (null, true, "Incorrect passphrase or unable to decrypt key file.");
        }
        catch (Exception primaryEx)
        {
            // 2. Fallback: raw DER PKCS#8 or PEM exports with non-standard extensions
            if (TryParseDerOrPemViaDotNetAndBouncyCastle(rawBytes, text, passphrase, out var normalizedPem, out var needsPass, out var fallbackErr))
            {
                try
                {
                    using var ms = new MemoryStream(Encoding.UTF8.GetBytes(normalizedPem));
                    using var keyFile = new PrivateKeyFile(ms);
                    return (BuildManagedKey(suggestedName, normalizedPem, keyFile), false, string.Empty);
                }
                catch (Exception loadEx)
                {
                    return (null, false, $"Could not import key '{fileName}': {loadEx.Message}");
                }
            }

            if (needsPass || LooksLikeWrongPassphraseError(primaryEx.Message) || (isEncryptedText && !string.IsNullOrEmpty(passphrase)))
            {
                return (null, true, string.IsNullOrEmpty(fallbackErr)
                    ? "Incorrect passphrase or unable to decrypt key file."
                    : fallbackErr);
            }

            // 3. Honest error for proprietary binary Bitvise .bpk containers
            if (fileName.EndsWith(".bpk", StringComparison.OrdinalIgnoreCase) && text is null)
            {
                return (null, false,
                    "This .bpk file uses Bitvise's proprietary binary keypair container format, which cannot be decoded directly. " +
                    "In Bitvise Client Key Manager, export the keypair as OpenSSH/PEM or PuTTY .ppk and import that file.");
            }

            return (null, false, $"Could not import key '{fileName}': {primaryEx.Message}");
        }
    }

    public string ExportPublicKey(ManagedSshKey key) =>
        key.PublicKeyOpenSsh.TrimEnd() + "\n";

    public string ExportPrivateKeyPem(ManagedSshKey key, string? exportPassword)
    {
        if (string.IsNullOrEmpty(exportPassword))
        {
            return key.PrivateKeyPem.TrimEnd() + "\n";
        }

        if (string.Equals(key.Algorithm, MlDsa44Ed25519Key.AlgorithmName, StringComparison.Ordinal) ||
            MlDsa44Ed25519OpenSshCodec.IsMlDsa44Ed25519OpenSshPem(key.PrivateKeyPem))
        {
            if (!MlDsa44Ed25519OpenSshCodec.TryDecodePrivateKeyPem(key.PrivateKeyPem, passphrase: null, out var mlDsaKey, out _, out var err) ||
                mlDsaKey is null)
            {
                throw new InvalidOperationException(string.IsNullOrWhiteSpace(err)
                    ? "Unable to decode managed ssh-mldsa44-ed25519 private key for export."
                    : err);
            }

            using (mlDsaKey)
            {
                var comment = string.IsNullOrWhiteSpace(mlDsaKey.Comment) ? key.Name : mlDsaKey.Comment;
                return MlDsa44Ed25519OpenSshCodec.EncodePrivateKeyPem(mlDsaKey, comment, exportPassword);
            }
        }

        using var ms = new MemoryStream(Encoding.UTF8.GetBytes(key.PrivateKeyPem));
        using var keyFile = new PrivateKeyFile(ms);

        if (keyFile.Key is RsaKey rsaKey)
        {
            using var rsa = RSA.Create(new RSAParameters
            {
                Modulus = TrimLeadingZero(rsaKey.Modulus.ToByteArray(isUnsigned: true, isBigEndian: true)),
                Exponent = rsaKey.Exponent.ToByteArray(isUnsigned: true, isBigEndian: true),
                D = PadOrTrim(rsaKey.D.ToByteArray(isUnsigned: true, isBigEndian: true), rsaKey.KeyLength / 8),
                P = PadOrTrim(rsaKey.P.ToByteArray(isUnsigned: true, isBigEndian: true), rsaKey.KeyLength / 16),
                Q = PadOrTrim(rsaKey.Q.ToByteArray(isUnsigned: true, isBigEndian: true), rsaKey.KeyLength / 16),
                DP = PadOrTrim(rsaKey.DP.ToByteArray(isUnsigned: true, isBigEndian: true), rsaKey.KeyLength / 16),
                DQ = PadOrTrim(rsaKey.DQ.ToByteArray(isUnsigned: true, isBigEndian: true), rsaKey.KeyLength / 16),
                InverseQ = PadOrTrim(rsaKey.InverseQ.ToByteArray(isUnsigned: true, isBigEndian: true), rsaKey.KeyLength / 16)
            });

            var plainDer = rsa.ExportPkcs8PrivateKey();
            try
            {
                return EncryptPkcs8PrivateKeyInfoPem(plainDer, exportPassword);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plainDer);
            }
        }

        if (keyFile.Key is EcdsaKey ecdsaKey)
        {
            var plainDer = ecdsaKey.Ecdsa.ExportPkcs8PrivateKey();
            try
            {
                return EncryptPkcs8PrivateKeyInfoPem(plainDer, exportPassword);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plainDer);
            }
        }

        if (keyFile.Key is ED25519Key edKey)
        {
            return ExportEncryptedOpenSshEd25519Pem(edKey, key.Name, exportPassword);
        }

        // Other asymmetric key: encode standard PrivateKeyInfo DER
        // and wrap in RFC 8018 PBES2 (PBKDF2-HMAC-SHA256 + AES-256-CBC) EncryptedPrivateKeyInfo PEM.
        var bcKey = ConvertToBouncyCastlePrivateKey(keyFile);
        var otherDer = PrivateKeyInfoFactory.CreatePrivateKeyInfo(bcKey).GetDerEncoded();
        try
        {
            return EncryptPkcs8PrivateKeyInfoPem(otherDer, exportPassword);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(otherDer);
        }
    }

    private static string ExportEncryptedOpenSshEd25519Pem(ED25519Key edKey, string comment, string exportPassword)
    {
        const int rounds = 16;
        var seed = new byte[32];
        Buffer.BlockCopy(edKey.PrivateKey, 0, seed, 0, Math.Min(32, edKey.PrivateKey.Length));
        var pub = new Ed25519PrivateKeyParameters(seed, 0).GeneratePublicKey().GetEncoded();

        var keyTypeBytes = "ssh-ed25519"u8.ToArray();
        var commentBytes = Encoding.UTF8.GetBytes(comment ?? string.Empty);

        // Build OpenSSH public key blob: string "ssh-ed25519" || string pub[32]
        byte[] publicBlob;
        using (var pubMs = new MemoryStream())
        {
            WriteSshString(pubMs, keyTypeBytes);
            WriteSshString(pubMs, pub);
            publicBlob = pubMs.ToArray();
        }

        // Build unencrypted OpenSSH private section + deterministic padding to 16-byte AES block boundary
        var seedPlusPub = new byte[64];
        Buffer.BlockCopy(seed, 0, seedPlusPub, 0, 32);
        Buffer.BlockCopy(pub, 0, seedPlusPub, 32, 32);

        byte[] privatePlain;
        using (var privMs = new MemoryStream())
        {
            var checkInt = (uint)RandomNumberGenerator.GetInt32(int.MinValue, int.MaxValue);
            WriteUInt32BigEndian(privMs, checkInt);
            WriteUInt32BigEndian(privMs, checkInt);
            WriteSshString(privMs, keyTypeBytes);
            WriteSshString(privMs, pub);
            WriteSshString(privMs, seedPlusPub);
            WriteSshString(privMs, commentBytes);

            byte pad = 1;
            while (privMs.Length % 16 != 0)
            {
                privMs.WriteByte(pad++);
            }

            privatePlain = privMs.ToArray();
        }

        var salt = RandomNumberGenerator.GetBytes(16);
        var derived = OpenSshBcryptPbkdf.DeriveKey(Encoding.UTF8.GetBytes(exportPassword), salt, rounds, 48);
        var aesKey = derived.AsSpan(0, 32).ToArray();
        var counter = derived.AsSpan(32, 16).ToArray();
        var encryptedPrivate = new byte[privatePlain.Length];

        try
        {
            using var aes = Aes.Create();
            aes.Key = aesKey;
            aes.Mode = CipherMode.ECB;
            aes.Padding = PaddingMode.None;

            var keystreamBlock = new byte[16];
            for (var offset = 0; offset < privatePlain.Length; offset += 16)
            {
                aes.EncryptEcb(counter, keystreamBlock, PaddingMode.None);
                for (var i = 0; i < 16; i++)
                {
                    encryptedPrivate[offset + i] = (byte)(privatePlain[offset + i] ^ keystreamBlock[i]);
                }

                // Increment 128-bit big-endian CTR block
                for (var b = 15; b >= 0; b--)
                {
                    if (++counter[b] != 0)
                    {
                        break;
                    }
                }
            }

            byte[] kdfOptions;
            using (var kdfMs = new MemoryStream())
            {
                WriteSshString(kdfMs, salt);
                WriteUInt32BigEndian(kdfMs, rounds);
                kdfOptions = kdfMs.ToArray();
            }

            using var outerMs = new MemoryStream();
            outerMs.Write("openssh-key-v1\0"u8);
            WriteSshString(outerMs, "aes256-ctr"u8);
            WriteSshString(outerMs, "bcrypt"u8);
            WriteSshString(outerMs, kdfOptions);
            WriteUInt32BigEndian(outerMs, 1);
            WriteSshString(outerMs, publicBlob);
            WriteSshString(outerMs, encryptedPrivate);

            return PemEncoding.WriteString("OPENSSH PRIVATE KEY", outerMs.ToArray()) + "\n";
        }
        finally
        {
            CryptographicOperations.ZeroMemory(seed);
            CryptographicOperations.ZeroMemory(seedPlusPub);
            CryptographicOperations.ZeroMemory(privatePlain);
            CryptographicOperations.ZeroMemory(derived);
            CryptographicOperations.ZeroMemory(aesKey);
            CryptographicOperations.ZeroMemory(counter);
        }
    }

    private static void WriteUInt32BigEndian(Stream stream, uint value)
    {
        Span<byte> buf = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(buf, value);
        stream.Write(buf);
    }

    private static void WriteSshString(Stream stream, ReadOnlySpan<byte> data)
    {
        WriteUInt32BigEndian(stream, (uint)data.Length);
        stream.Write(data);
    }

    private static string EncryptPkcs8PrivateKeyInfoPem(byte[] plainPrivateKeyInfoDer, string password)
    {
        const int iterations = 600_000;
        var salt = RandomNumberGenerator.GetBytes(16);
        var iv = RandomNumberGenerator.GetBytes(16);
        var key = Rfc2898DeriveBytes.Pbkdf2(
            Encoding.UTF8.GetBytes(password),
            salt,
            iterations,
            HashAlgorithmName.SHA256,
            32);

        byte[] ciphertext;
        try
        {
            using var aes = Aes.Create();
            aes.Key = key;
            ciphertext = aes.EncryptCbc(plainPrivateKeyInfoDer, iv, PaddingMode.PKCS7);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }

        // RFC 5958 EncryptedPrivateKeyInfo + RFC 8018 PBES2 (PBKDF2-HMAC-SHA256 + AES-256-CBC)
        var writer = new AsnWriter(AsnEncodingRules.DER);
        using (writer.PushSequence())
        {
            using (writer.PushSequence()) // encryptionAlgorithm
            {
                writer.WriteObjectIdentifier("1.2.840.113549.1.5.13"); // id-PBES2
                using (writer.PushSequence()) // PBES2-params
                {
                    using (writer.PushSequence()) // keyDerivationFunc
                    {
                        writer.WriteObjectIdentifier("1.2.840.113549.1.5.12"); // id-PBKDF2
                        using (writer.PushSequence()) // PBKDF2-params
                        {
                            writer.WriteOctetString(salt);
                            writer.WriteInteger(iterations);
                            using (writer.PushSequence()) // prf
                            {
                                writer.WriteObjectIdentifier("1.2.840.113549.2.9"); // id-hmacWithSHA256
                                writer.WriteNull();
                            }
                        }
                    }

                    using (writer.PushSequence()) // encryptionScheme
                    {
                        writer.WriteObjectIdentifier("2.16.840.1.101.3.4.1.42"); // id-aes256-CBC
                        writer.WriteOctetString(iv);
                    }
                }
            }

            writer.WriteOctetString(ciphertext); // encryptedData
        }

        return PemEncoding.WriteString("ENCRYPTED PRIVATE KEY", writer.Encode()) + "\n";
    }

    public PrivateKeyFile CreatePrivateKeyFile(ManagedSshKey key)
    {
        var bytes = Encoding.UTF8.GetBytes(key.PrivateKeyPem);
        var ms = new MemoryStream(bytes, writable: false);
        return new PrivateKeyFile(ms);
    }

    public IPrivateKeySource CreatePrivateKeySource(ManagedSshKey key)
    {
        if (string.Equals(key.Algorithm, MlDsa44Ed25519Key.AlgorithmName, StringComparison.Ordinal) ||
            MlDsa44Ed25519OpenSshCodec.IsMlDsa44Ed25519OpenSshPem(key.PrivateKeyPem))
        {
            if (!MlDsa44Ed25519OpenSshCodec.TryDecodePrivateKeyPem(key.PrivateKeyPem, passphrase: null, out var mlDsaKey, out _, out var err) ||
                mlDsaKey is null)
            {
                throw new InvalidOperationException(string.IsNullOrWhiteSpace(err)
                    ? "Unable to decode managed ssh-mldsa44-ed25519 private key."
                    : err);
            }

            return new MlDsa44Ed25519PrivateKeySource(mlDsaKey);
        }

        return CreatePrivateKeyFile(key);
    }

    public IPrivateKeySource CreatePrivateKeySourceFromFile(string path, string? passphrase)
    {
        var rawBytes = File.ReadAllBytes(path);
        var text = DecodeTextIfPrintable(rawBytes);
        if (text is not null && MlDsa44Ed25519OpenSshCodec.IsMlDsa44Ed25519OpenSshPem(text))
        {
            if (MlDsa44Ed25519OpenSshCodec.TryDecodePrivateKeyPem(text, passphrase, out var mlDsaKey, out var needsPass, out var err) &&
                mlDsaKey is not null)
            {
                return new MlDsa44Ed25519PrivateKeySource(mlDsaKey);
            }

            if (needsPass)
            {
                throw new SshPassPhraseNullOrEmptyException(string.IsNullOrWhiteSpace(err)
                    ? "Passphrase required or incorrect for private key."
                    : err);
            }

            throw new SshException(string.IsNullOrWhiteSpace(err)
                ? "Unable to parse ssh-mldsa44-ed25519 private key."
                : err);
        }

        return string.IsNullOrEmpty(passphrase)
            ? new PrivateKeyFile(path)
            : new PrivateKeyFile(path, passphrase);
    }

    private static ManagedSshKey BuildManagedMlDsaKey(string name, string normalizedPem, MlDsa44Ed25519Key key) =>
        BuildManagedKeyCore(
            name,
            MlDsa44Ed25519Key.AlgorithmName,
            key.GetPublicKeyWireBlob(),
            key.KeyLength,
            key.Comment,
            normalizedPem);

    private static ManagedSshKey BuildManagedKey(string name, string normalizedPem, PrivateKeyFile keyFile)
    {
        var hostAlg = keyFile.HostKeyAlgorithms.FirstOrDefault()
            ?? throw new InvalidOperationException("Imported key does not expose a supported SSH host key algorithm.");

        return BuildManagedKeyCore(
            name,
            hostAlg.Name,
            hostAlg.Data,
            keyFile.Key.KeyLength,
            keyFile.Key.Comment,
            normalizedPem);
    }

    private static ManagedSshKey BuildManagedKeyCore(
        string name,
        string algorithmName,
        byte[] wireBlob,
        int keyBits,
        string? rawComment,
        string normalizedPem)
    {
        var hash = SHA256.HashData(wireBlob);
        var fingerprint = "SHA256:" + Convert.ToBase64String(hash).TrimEnd('=');
        var comment = string.IsNullOrWhiteSpace(rawComment)
            ? name.Replace(' ', '_')
            : rawComment.Trim();
        var publicLine = $"{algorithmName} {Convert.ToBase64String(wireBlob)} {comment}";

        return new ManagedSshKey
        {
            Id = Guid.NewGuid(),
            Name = name,
            Algorithm = algorithmName,
            KeyBits = keyBits,
            Fingerprint = fingerprint,
            PublicKeyOpenSsh = publicLine,
            PrivateKeyPem = normalizedPem,
            CreatedAt = DateTimeOffset.UtcNow
        };
    }

    private static string NormalizeToUnencryptedPem(PrivateKeyFile keyFile)
    {
        if (keyFile.Key is ED25519Key edKey)
        {
            var seed = new byte[32];
            Buffer.BlockCopy(edKey.PrivateKey, 0, seed, 0, Math.Min(32, edKey.PrivateKey.Length));
            var privParam = new Ed25519PrivateKeyParameters(seed, 0);
            var openSshBlob = OpenSshPrivateKeyUtilities.EncodePrivateKey(privParam);
            return PemEncoding.WriteString("OPENSSH PRIVATE KEY", openSshBlob) + "\n";
        }

        if (keyFile.Key is EcdsaKey ecKey)
        {
            return ecKey.Ecdsa.ExportPkcs8PrivateKeyPem() + "\n";
        }

        if (keyFile.Key is RsaKey rsaKey)
        {
            using var rsa = RSA.Create(new RSAParameters
            {
                Modulus = TrimLeadingZero(rsaKey.Modulus.ToByteArray(isUnsigned: true, isBigEndian: true)),
                Exponent = rsaKey.Exponent.ToByteArray(isUnsigned: true, isBigEndian: true),
                D = PadOrTrim(rsaKey.D.ToByteArray(isUnsigned: true, isBigEndian: true), rsaKey.KeyLength / 8),
                P = PadOrTrim(rsaKey.P.ToByteArray(isUnsigned: true, isBigEndian: true), rsaKey.KeyLength / 16),
                Q = PadOrTrim(rsaKey.Q.ToByteArray(isUnsigned: true, isBigEndian: true), rsaKey.KeyLength / 16),
                DP = PadOrTrim(rsaKey.DP.ToByteArray(isUnsigned: true, isBigEndian: true), rsaKey.KeyLength / 16),
                DQ = PadOrTrim(rsaKey.DQ.ToByteArray(isUnsigned: true, isBigEndian: true), rsaKey.KeyLength / 16),
                InverseQ = PadOrTrim(rsaKey.InverseQ.ToByteArray(isUnsigned: true, isBigEndian: true), rsaKey.KeyLength / 16)
            });
            return rsa.ExportPkcs8PrivateKeyPem() + "\n";
        }

        var bcParam = ConvertToBouncyCastlePrivateKey(keyFile);
        var gen = new Pkcs8Generator(bcParam);
        using var sw = new StringWriter();
        var writer = new PemWriter(sw);
        writer.WriteObject(gen);
        writer.Writer.Flush();
        return sw.ToString();
    }

    private static AsymmetricKeyParameter ConvertToBouncyCastlePrivateKey(PrivateKeyFile keyFile)
    {
        if (keyFile.Key is ED25519Key edKey)
        {
            var seed = new byte[32];
            Buffer.BlockCopy(edKey.PrivateKey, 0, seed, 0, Math.Min(32, edKey.PrivateKey.Length));
            return new Ed25519PrivateKeyParameters(seed, 0);
        }

        if (keyFile.Key is EcdsaKey ecKey)
        {
            return PrivateKeyFactory.CreateKey(ecKey.Ecdsa.ExportPkcs8PrivateKey());
        }

        if (keyFile.Key is RsaKey rsaKey)
        {
            using var rsa = RSA.Create(new RSAParameters
            {
                Modulus = TrimLeadingZero(rsaKey.Modulus.ToByteArray(isUnsigned: true, isBigEndian: true)),
                Exponent = rsaKey.Exponent.ToByteArray(isUnsigned: true, isBigEndian: true),
                D = PadOrTrim(rsaKey.D.ToByteArray(isUnsigned: true, isBigEndian: true), rsaKey.KeyLength / 8),
                P = PadOrTrim(rsaKey.P.ToByteArray(isUnsigned: true, isBigEndian: true), rsaKey.KeyLength / 16),
                Q = PadOrTrim(rsaKey.Q.ToByteArray(isUnsigned: true, isBigEndian: true), rsaKey.KeyLength / 16),
                DP = PadOrTrim(rsaKey.DP.ToByteArray(isUnsigned: true, isBigEndian: true), rsaKey.KeyLength / 16),
                DQ = PadOrTrim(rsaKey.DQ.ToByteArray(isUnsigned: true, isBigEndian: true), rsaKey.KeyLength / 16),
                InverseQ = PadOrTrim(rsaKey.InverseQ.ToByteArray(isUnsigned: true, isBigEndian: true), rsaKey.KeyLength / 16)
            });
            return PrivateKeyFactory.CreateKey(rsa.ExportPkcs8PrivateKey());
        }

        throw new NotSupportedException($"Unsupported key type '{keyFile.Key.GetType().Name}'.");
    }

    private static bool TryParseDerOrPemViaDotNetAndBouncyCastle(
        byte[] rawBytes,
        string? text,
        string? passphrase,
        out string normalizedPem,
        out bool needsPassphrase,
        out string error)
    {
        normalizedPem = string.Empty;
        needsPassphrase = false;
        error = string.Empty;

        try
        {
            AsymmetricKeyParameter? keyParam = null;

            if (text is not null && text.Contains("BEGIN ", StringComparison.Ordinal))
            {
                using var sr = new StringReader(text);
                var finder = passphrase is null ? null : new StaticPasswordFinder(passphrase);
                var pemReader = new PemReader(sr, finder);
                var obj = pemReader.ReadObject();
                keyParam = obj switch
                {
                    AsymmetricCipherKeyPair kp => kp.Private,
                    AsymmetricKeyParameter akp => akp,
                    _ => null
                };
            }
            else if (rawBytes.Length > 2 && rawBytes[0] == 0x30)
            {
                keyParam = string.IsNullOrEmpty(passphrase)
                    ? PrivateKeyFactory.CreateKey(rawBytes)
                    : PrivateKeyFactory.DecryptKey(passphrase.ToCharArray(), rawBytes);
            }

            if (keyParam is null)
            {
                return false;
            }

            if (keyParam is Ed25519PrivateKeyParameters ed)
            {
                var blob = OpenSshPrivateKeyUtilities.EncodePrivateKey(ed);
                normalizedPem = PemEncoding.WriteString("OPENSSH PRIVATE KEY", blob) + "\n";
                return true;
            }

            if (keyParam is ECPrivateKeyParameters ecParam)
            {
                // Normalize via .NET ECDsa so inner ECPrivateKey omits [0] parameters, matching SSH.NET PKCS#8 expectations.
                var ecDer = PrivateKeyInfoFactory.CreatePrivateKeyInfo(ecParam).GetDerEncoded();
                using var ecdsa = ECDsa.Create();
                ecdsa.ImportPkcs8PrivateKey(ecDer, out _);
                normalizedPem = ecdsa.ExportPkcs8PrivateKeyPem() + "\n";
                return true;
            }

            var gen = new Pkcs8Generator(keyParam);
            using var sw = new StringWriter();
            var pemWriter = new PemWriter(sw);
            pemWriter.WriteObject(gen);
            pemWriter.Writer.Flush();
            normalizedPem = sw.ToString();
            return true;
        }
        catch (Org.BouncyCastle.OpenSsl.PasswordException)
        {
            needsPassphrase = true;
            error = "Passphrase required or incorrect.";
            return false;
        }
        catch (InvalidCipherTextException)
        {
            needsPassphrase = true;
            error = "Incorrect passphrase or unable to decrypt key file.";
            return false;
        }
        catch (SecurityUtilityException ex) when (LooksLikeWrongPassphraseError(ex.Message))
        {
            needsPassphrase = true;
            error = "Incorrect passphrase or unable to decrypt key file.";
            return false;
        }
        catch
        {
            return false;
        }
    }

    private static string? DecodeTextIfPrintable(byte[] bytes)
    {
        try
        {
            var s = Encoding.UTF8.GetString(bytes);
            if (s.Contains('\0'))
            {
                return null;
            }
            return s;
        }
        catch
        {
            return null;
        }
    }

    private static bool LooksEncryptedKeyText(string text)
    {
        if (text.Contains("BEGIN ENCRYPTED PRIVATE KEY", StringComparison.Ordinal) ||
            text.Contains("Proc-Type: 4,ENCRYPTED", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("BEGIN SSH2 ENCRYPTED PRIVATE KEY", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (text.StartsWith("PuTTY-User-Key-File-", StringComparison.Ordinal))
        {
            foreach (var line in text.Split('\n'))
            {
                if (line.StartsWith("Encryption:", StringComparison.OrdinalIgnoreCase))
                {
                    var enc = line["Encryption:".Length..].Trim();
                    return !enc.Equals("none", StringComparison.OrdinalIgnoreCase);
                }
            }
        }

        if (text.Contains("BEGIN OPENSSH PRIVATE KEY", StringComparison.Ordinal))
        {
            try
            {
                var fields = PemEncoding.Find(text);
                var blob = Convert.FromBase64String(text[fields.Base64Data]);
                // OpenSSH header: "openssh-key-v1\0" + string ciphername
                var marker = "openssh-key-v1\0"u8;
                var idx = blob.AsSpan().IndexOf(marker);
                if (idx >= 0)
                {
                    var pos = idx + marker.Length;
                    if (pos + 4 <= blob.Length)
                    {
                        var cipherLen = (blob[pos] << 24) | (blob[pos + 1] << 16) | (blob[pos + 2] << 8) | blob[pos + 3];
                        pos += 4;
                        if (cipherLen > 0 && pos + cipherLen <= blob.Length)
                        {
                            var cipherName = Encoding.ASCII.GetString(blob, pos, cipherLen);
                            return !cipherName.Equals("none", StringComparison.Ordinal);
                        }
                    }
                }
            }
            catch
            {
                // Let SSH.NET handle malformed OpenSSH PEM.
            }
        }

        return false;
    }

    private static bool LooksLikeWrongPassphraseError(string? message)
    {
        if (string.IsNullOrWhiteSpace(message)) return false;
        return message.Contains("passphrase", StringComparison.OrdinalIgnoreCase)
            || message.Contains("cipher", StringComparison.OrdinalIgnoreCase)
            || message.Contains("padding", StringComparison.OrdinalIgnoreCase)
            || message.Contains("pad block", StringComparison.OrdinalIgnoreCase)
            || message.Contains("bad decrypt", StringComparison.OrdinalIgnoreCase)
            || message.Contains("checkint", StringComparison.OrdinalIgnoreCase)
            || message.Contains("incorrect", StringComparison.OrdinalIgnoreCase)
            || message.Contains("wrong", StringComparison.OrdinalIgnoreCase)
            || message.Contains("decrypt", StringComparison.OrdinalIgnoreCase)
            || message.Contains("MAC", StringComparison.OrdinalIgnoreCase);
    }

    private static byte[] TrimLeadingZero(byte[] bytes)
    {
        var i = 0;
        while (i < bytes.Length - 1 && bytes[i] == 0)
        {
            i++;
        }
        return i == 0 ? bytes : bytes[i..];
    }

    private static byte[] PadOrTrim(byte[] bytes, int targetLength)
    {
        bytes = TrimLeadingZero(bytes);
        if (bytes.Length == targetLength) return bytes;
        if (bytes.Length > targetLength) return bytes[^targetLength..];
        var padded = new byte[targetLength];
        Buffer.BlockCopy(bytes, 0, padded, targetLength - bytes.Length, bytes.Length);
        return padded;
    }

    private sealed class StaticPasswordFinder(string password) : IPasswordFinder
    {
        public char[] GetPassword() => password.ToCharArray();
    }
}
