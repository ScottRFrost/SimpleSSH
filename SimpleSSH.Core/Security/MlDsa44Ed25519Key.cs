using System.Buffers.Binary;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;
using Org.BouncyCastle.Security;
using Renci.SshNet;
using Renci.SshNet.Security;
using Renci.SshNet.Security.Cryptography;

namespace SimpleSSH.Core.Security;

/// <summary>
/// Composite post-quantum + classical SSH key combining ML-DSA-44 and Ed25519
/// (<c>ssh-mldsa44-ed25519</c>) per <c>draft-ietf-sshm-composite-sigs-01</c> / OpenSSH 10.6+.
/// </summary>
public sealed class MlDsa44Ed25519Key : Key, IDisposable
{
    public const string AlgorithmName = "ssh-mldsa44-ed25519";
    public const string CompositePrefix = "CompositeAlgorithmSignatures2025";
    public const string CompositeLabel = "COMPSIG-MLDSA44-Ed25519-SHA512";

    public const int MlDsa44SeedSize = 32;
    public const int MlDsa44PublicKeySize = 1312;
    public const int MlDsa44SignatureSize = 2420;

    public const int Ed25519SeedSize = 32;
    public const int Ed25519PublicKeySize = 32;
    public const int Ed25519SignatureSize = 64;

    public const int CompositePublicKeySize = MlDsa44PublicKeySize + Ed25519PublicKeySize; // 1344
    public const int CompositePrivateKeySize = MlDsa44SeedSize + Ed25519SeedSize;         // 64
    public const int CompositeSignatureSize = MlDsa44SignatureSize + Ed25519SignatureSize; // 2484
    public const int KeyBits = 512;

    private readonly byte[] _publicKey;
    private readonly byte[]? _privateKey;
    private readonly MlDsa44Ed25519DigitalSignature _signature;
    private bool _disposed;

    private MlDsa44Ed25519Key(byte[] publicKey, byte[]? privateKey, string? comment)
    {
        _publicKey = publicKey;
        _privateKey = privateKey;
        Comment = comment ?? string.Empty;
        _signature = new MlDsa44Ed25519DigitalSignature(this);
    }

    public bool HasPrivateKey => !_disposed && _privateKey is not null;

    public override int KeyLength => KeyBits;

    public override BigInteger[] Public => [new BigInteger(_publicKey, isUnsigned: true, isBigEndian: true)];

    protected override DigitalSignature DigitalSignature => _signature;

    internal DigitalSignature CompositeDigitalSignature => _signature;

    internal ReadOnlySpan<byte> PublicKeySpan
    {
        get
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return _publicKey;
        }
    }

    internal ReadOnlySpan<byte> PrivateKeySpan
    {
        get
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_privateKey is null)
            {
                throw new InvalidOperationException("This ssh-mldsa44-ed25519 key does not contain private key material.");
            }
            return _privateKey;
        }
    }

    public byte[] GetPublicKeyBytes()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return (byte[])_publicKey.Clone();
    }

    internal byte[] GetPrivateKeyBytesCopy()
    {
        return PrivateKeySpan.ToArray();
    }

    public static MlDsa44Ed25519Key Generate(string? comment = null)
    {
        var mldsaSeed = RandomNumberGenerator.GetBytes(MlDsa44SeedSize);
        var edSeed = RandomNumberGenerator.GetBytes(Ed25519SeedSize);
        try
        {
            return FromSeeds(mldsaSeed, edSeed, comment);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(mldsaSeed);
            CryptographicOperations.ZeroMemory(edSeed);
        }
    }

    public static MlDsa44Ed25519Key FromSeeds(
        ReadOnlySpan<byte> mldsaSeed,
        ReadOnlySpan<byte> ed25519Seed,
        string? comment = null)
    {
        if (mldsaSeed.Length != MlDsa44SeedSize)
        {
            throw new ArgumentException($"ML-DSA-44 seed must be {MlDsa44SeedSize} bytes.", nameof(mldsaSeed));
        }

        if (ed25519Seed.Length != Ed25519SeedSize)
        {
            throw new ArgumentException($"Ed25519 seed must be {Ed25519SeedSize} bytes.", nameof(ed25519Seed));
        }

        var pk = DerivePublicKeyFromSeeds(mldsaSeed, ed25519Seed);
        var sk = new byte[CompositePrivateKeySize];
        mldsaSeed.CopyTo(sk.AsSpan(0, MlDsa44SeedSize));
        ed25519Seed.CopyTo(sk.AsSpan(MlDsa44SeedSize, Ed25519SeedSize));
        return new MlDsa44Ed25519Key(pk, sk, comment);
    }

    public static MlDsa44Ed25519Key FromPublicKeyBlob(ReadOnlySpan<byte> sshWireBlob)
    {
        var offset = 0;
        var alg = ReadSshStringUtf8(sshWireBlob, ref offset);
        if (!string.Equals(alg, AlgorithmName, StringComparison.Ordinal))
        {
            throw new FormatException($"Expected '{AlgorithmName}' public key blob, found '{alg}'.");
        }

        var pk = ReadSshStringBytes(sshWireBlob, ref offset);
        if (pk.Length != CompositePublicKeySize || offset != sshWireBlob.Length)
        {
            throw new FormatException($"Invalid '{AlgorithmName}' public key blob length.");
        }

        return new MlDsa44Ed25519Key(pk.ToArray(), null, null);
    }

    public static MlDsa44Ed25519Key FromRawComponents(
        ReadOnlySpan<byte> publicKey,
        ReadOnlySpan<byte> privateKey,
        string? comment = null)
    {
        if (publicKey.Length != CompositePublicKeySize)
        {
            throw new FormatException($"Invalid '{AlgorithmName}' public key length ({publicKey.Length} bytes, expected {CompositePublicKeySize}).");
        }

        if (privateKey.Length != CompositePrivateKeySize)
        {
            throw new FormatException($"Invalid '{AlgorithmName}' private key length ({privateKey.Length} bytes, expected {CompositePrivateKeySize}).");
        }

        var derivedPk = DerivePublicKeyFromSeeds(
            privateKey[..MlDsa44SeedSize],
            privateKey.Slice(MlDsa44SeedSize, Ed25519SeedSize));

        if (!CryptographicOperations.FixedTimeEquals(derivedPk, publicKey))
        {
            throw new CryptographicException($"Invalid '{AlgorithmName}' keypair: public key does not match private seeds.");
        }

        return new MlDsa44Ed25519Key(publicKey.ToArray(), privateKey.ToArray(), comment);
    }

    public byte[] GetPublicKeyWireBlob()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var algBytes = Encoding.ASCII.GetBytes(AlgorithmName);
        var blob = new byte[4 + algBytes.Length + 4 + _publicKey.Length];
        var span = blob.AsSpan();
        BinaryPrimitives.WriteUInt32BigEndian(span[..4], (uint)algBytes.Length);
        algBytes.CopyTo(span.Slice(4, algBytes.Length));
        var pkLenOffset = 4 + algBytes.Length;
        BinaryPrimitives.WriteUInt32BigEndian(span.Slice(pkLenOffset, 4), (uint)_publicKey.Length);
        _publicKey.CopyTo(span[(pkLenOffset + 4)..]);
        return blob;
    }

    public override string ToString() => AlgorithmName;

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        if (_privateKey is not null)
        {
            CryptographicOperations.ZeroMemory(_privateKey);
        }

        _disposed = true;
    }

    private static byte[] DerivePublicKeyFromSeeds(
        ReadOnlySpan<byte> mldsaSeed,
        ReadOnlySpan<byte> ed25519Seed)
    {
        var mldsaSeedArr = mldsaSeed.ToArray();
        var edSeedArr = ed25519Seed.ToArray();
        try
        {
            var mldsaPriv = MLDsaPrivateKeyParameters.FromSeed(MLDsaParameters.ml_dsa_44, mldsaSeedArr);
            var mldsaPk = mldsaPriv.GetPublicKeyEncoded();
            if (mldsaPk.Length != MlDsa44PublicKeySize)
            {
                throw new CryptographicException($"Unexpected ML-DSA-44 public key size: {mldsaPk.Length}.");
            }

            var edPriv = new Ed25519PrivateKeyParameters(edSeedArr, 0);
            var edPk = edPriv.GeneratePublicKey().GetEncoded();
            if (edPk.Length != Ed25519PublicKeySize)
            {
                throw new CryptographicException($"Unexpected Ed25519 public key size: {edPk.Length}.");
            }

            var compositePk = new byte[CompositePublicKeySize];
            Buffer.BlockCopy(mldsaPk, 0, compositePk, 0, MlDsa44PublicKeySize);
            Buffer.BlockCopy(edPk, 0, compositePk, MlDsa44PublicKeySize, Ed25519PublicKeySize);
            return compositePk;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(mldsaSeedArr);
            CryptographicOperations.ZeroMemory(edSeedArr);
        }
    }

    internal static string ReadSshStringUtf8(ReadOnlySpan<byte> data, ref int offset)
    {
        var bytes = ReadSshStringBytes(data, ref offset);
        return Encoding.UTF8.GetString(bytes);
    }

    internal static ReadOnlySpan<byte> ReadSshStringBytes(ReadOnlySpan<byte> data, ref int offset)
    {
        if (offset + 4 > data.Length)
        {
            throw new FormatException("Unexpected end of SSH binary buffer.");
        }

        var len = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(offset, 4));
        offset += 4;
        if (len > (uint)(data.Length - offset))
        {
            throw new FormatException("SSH string length exceeds buffer bounds.");
        }

        var slice = data.Slice(offset, (int)len);
        offset += (int)len;
        return slice;
    }
}

/// <summary>
/// Implements composite signing and verification for <see cref="MlDsa44Ed25519Key"/>.
/// </summary>
internal sealed class MlDsa44Ed25519DigitalSignature : DigitalSignature
{
    private static readonly byte[] PrefixBytes = Encoding.ASCII.GetBytes(MlDsa44Ed25519Key.CompositePrefix);
    private static readonly byte[] LabelBytes = Encoding.ASCII.GetBytes(MlDsa44Ed25519Key.CompositeLabel);

    private readonly MlDsa44Ed25519Key _key;

    public MlDsa44Ed25519DigitalSignature(MlDsa44Ed25519Key key)
    {
        _key = key;
    }

    public override byte[] Sign(byte[] input)
    {
        ArgumentNullException.ThrowIfNull(input);

        var sk = _key.PrivateKeySpan;
        var mldsaSeed = sk[..MlDsa44Ed25519Key.MlDsa44SeedSize].ToArray();
        var edSeed = sk.Slice(MlDsa44Ed25519Key.MlDsa44SeedSize, MlDsa44Ed25519Key.Ed25519SeedSize).ToArray();
        var mPrime = BuildMessageRepresentative(input);

        try
        {
            var mldsaPriv = MLDsaPrivateKeyParameters.FromSeed(MLDsaParameters.ml_dsa_44, mldsaSeed);
            var mldsaSigner = new MLDsaSigner(MLDsaParameters.ml_dsa_44, deterministic: false);
            // ParameterUtilities.WithContext MUST wrap ParametersWithRandom because MLDsaSigner.Init unwraps context first.
            var mldsaInitParams = ParameterUtilities.WithContext(
                new ParametersWithRandom(mldsaPriv, new SecureRandom()),
                LabelBytes);
            mldsaSigner.Init(true, mldsaInitParams);
            mldsaSigner.BlockUpdate(mPrime, 0, mPrime.Length);
            var mldsaSig = mldsaSigner.GenerateSignature();
            if (mldsaSig.Length != MlDsa44Ed25519Key.MlDsa44SignatureSize)
            {
                throw new CryptographicException($"Unexpected ML-DSA-44 signature length: {mldsaSig.Length}.");
            }

            var edPriv = new Ed25519PrivateKeyParameters(edSeed, 0);
            var edSigner = new Ed25519Signer();
            edSigner.Init(true, edPriv);
            edSigner.BlockUpdate(mPrime, 0, mPrime.Length);
            var edSig = edSigner.GenerateSignature();
            if (edSig.Length != MlDsa44Ed25519Key.Ed25519SignatureSize)
            {
                throw new CryptographicException($"Unexpected Ed25519 signature length: {edSig.Length}.");
            }

            var compositeSig = new byte[MlDsa44Ed25519Key.CompositeSignatureSize];
            Buffer.BlockCopy(mldsaSig, 0, compositeSig, 0, MlDsa44Ed25519Key.MlDsa44SignatureSize);
            Buffer.BlockCopy(edSig, 0, compositeSig, MlDsa44Ed25519Key.MlDsa44SignatureSize, MlDsa44Ed25519Key.Ed25519SignatureSize);
            return compositeSig;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(mldsaSeed);
            CryptographicOperations.ZeroMemory(edSeed);
        }
    }

    public override bool Verify(byte[] input, byte[] signature)
    {
        if (input is null || signature is null || signature.Length != MlDsa44Ed25519Key.CompositeSignatureSize)
        {
            return false;
        }

        try
        {
            var pk = _key.PublicKeySpan;
            var mldsaPkBytes = pk[..MlDsa44Ed25519Key.MlDsa44PublicKeySize].ToArray();
            var edPkBytes = pk.Slice(MlDsa44Ed25519Key.MlDsa44PublicKeySize, MlDsa44Ed25519Key.Ed25519PublicKeySize).ToArray();

            var mPrime = BuildMessageRepresentative(input);

            var mldsaPub = MLDsaPublicKeyParameters.FromEncoding(MLDsaParameters.ml_dsa_44, mldsaPkBytes);
            var mldsaVerifier = new MLDsaSigner(MLDsaParameters.ml_dsa_44, deterministic: false);
            mldsaVerifier.Init(false, ParameterUtilities.WithContext(mldsaPub, LabelBytes));
            mldsaVerifier.BlockUpdate(mPrime, 0, mPrime.Length);
            var mldsaSig = signature.AsSpan(0, MlDsa44Ed25519Key.MlDsa44SignatureSize).ToArray();
            if (!mldsaVerifier.VerifySignature(mldsaSig))
            {
                return false;
            }

            var edPub = new Ed25519PublicKeyParameters(edPkBytes, 0);
            var edVerifier = new Ed25519Signer();
            edVerifier.Init(false, edPub);
            edVerifier.BlockUpdate(mPrime, 0, mPrime.Length);
            var edSig = signature.AsSpan(MlDsa44Ed25519Key.MlDsa44SignatureSize, MlDsa44Ed25519Key.Ed25519SignatureSize).ToArray();
            return edVerifier.VerifySignature(edSig);
        }
        catch
        {
            return false;
        }
    }

    internal static byte[] BuildMessageRepresentative(ReadOnlySpan<byte> message)
    {
        Span<byte> sha512 = stackalloc byte[64];
        SHA512.HashData(message, sha512);

        // M' = Prefix(32) || Label(30) || len(ctx)=0(1) || SHA-512(message)(64) = 127 bytes
        var mPrime = new byte[PrefixBytes.Length + LabelBytes.Length + 1 + sha512.Length];
        var offset = 0;
        PrefixBytes.CopyTo(mPrime.AsSpan(offset));
        offset += PrefixBytes.Length;
        LabelBytes.CopyTo(mPrime.AsSpan(offset));
        offset += LabelBytes.Length;
        mPrime[offset++] = 0;
        sha512.CopyTo(mPrime.AsSpan(offset));
        return mPrime;
    }
}

/// <summary>
/// SSH.NET <see cref="KeyHostAlgorithm"/> implementation for <c>ssh-mldsa44-ed25519</c>
/// that preserves exact 1344-byte public key blobs and strict composite signature framing.
/// </summary>
public sealed class MlDsa44Ed25519HostAlgorithm : KeyHostAlgorithm
{
    private readonly MlDsa44Ed25519Key _mlDsaKey;

    public MlDsa44Ed25519HostAlgorithm(MlDsa44Ed25519Key key)
        : base(MlDsa44Ed25519Key.AlgorithmName, key, key.CompositeDigitalSignature)
    {
        _mlDsaKey = key;
    }

    public override byte[] Data => _mlDsaKey.GetPublicKeyWireBlob();

    public override byte[] Sign(byte[] data)
    {
        var rawSig = DigitalSignature.Sign(data);
        var algBytes = Encoding.ASCII.GetBytes(MlDsa44Ed25519Key.AlgorithmName);
        var result = new byte[4 + algBytes.Length + 4 + rawSig.Length];
        var span = result.AsSpan();
        BinaryPrimitives.WriteUInt32BigEndian(span[..4], (uint)algBytes.Length);
        algBytes.CopyTo(span.Slice(4, algBytes.Length));
        var sigLenOffset = 4 + algBytes.Length;
        BinaryPrimitives.WriteUInt32BigEndian(span.Slice(sigLenOffset, 4), (uint)rawSig.Length);
        rawSig.CopyTo(span[(sigLenOffset + 4)..]);
        return result;
    }

    public override bool VerifySignature(byte[] data, byte[] signature)
    {
        if (data is null || signature is null || signature.Length == 0)
        {
            return false;
        }

        try
        {
            var span = signature.AsSpan();
            var offset = 0;
            var algName = MlDsa44Ed25519Key.ReadSshStringUtf8(span, ref offset);
            if (!string.Equals(algName, MlDsa44Ed25519Key.AlgorithmName, StringComparison.Ordinal))
            {
                return false;
            }

            var sigBlob = MlDsa44Ed25519Key.ReadSshStringBytes(span, ref offset);
            if (offset != span.Length || sigBlob.Length != MlDsa44Ed25519Key.CompositeSignatureSize)
            {
                return false;
            }

            return DigitalSignature.Verify(data, sigBlob.ToArray());
        }
        catch
        {
            return false;
        }
    }
}

/// <summary>
/// <see cref="IPrivateKeySource"/> wrapper for <see cref="MlDsa44Ed25519Key"/>.
/// </summary>
public sealed class MlDsa44Ed25519PrivateKeySource : IPrivateKeySource, IDisposable
{
    private readonly MlDsa44Ed25519Key _key;
    private readonly IReadOnlyCollection<HostAlgorithm> _hostAlgorithms;

    public MlDsa44Ed25519PrivateKeySource(MlDsa44Ed25519Key key)
    {
        _key = key ?? throw new ArgumentNullException(nameof(key));
        _hostAlgorithms = [new MlDsa44Ed25519HostAlgorithm(key)];
    }

    public IReadOnlyCollection<HostAlgorithm> HostKeyAlgorithms => _hostAlgorithms;

    public void Dispose() => _key.Dispose();
}

/// <summary>
/// Reads and writes <c>openssh-key-v1</c> PEM files for <c>ssh-mldsa44-ed25519</c> keys.
/// </summary>
internal static class MlDsa44Ed25519OpenSshCodec
{
    private static ReadOnlySpan<byte> OpenSshKeyMagic => "openssh-key-v1\0"u8;

    public static bool IsMlDsa44Ed25519OpenSshPem(string? text)
    {
        if (string.IsNullOrWhiteSpace(text) || !text.Contains("BEGIN OPENSSH PRIVATE KEY", StringComparison.Ordinal))
        {
            return false;
        }

        try
        {
            if (!PemEncoding.TryFind(text, out var fields))
            {
                return false;
            }

            var label = text.AsSpan(fields.Label);
            if (!label.SequenceEqual("OPENSSH PRIVATE KEY"))
            {
                return false;
            }

            var blob = Convert.FromBase64String(text[fields.Base64Data]);
            var span = blob.AsSpan();
            if (!span.StartsWith(OpenSshKeyMagic))
            {
                return false;
            }

            var offset = OpenSshKeyMagic.Length;
            _ = MlDsa44Ed25519Key.ReadSshStringUtf8(span, ref offset); // cipher
            _ = MlDsa44Ed25519Key.ReadSshStringUtf8(span, ref offset); // kdf
            _ = MlDsa44Ed25519Key.ReadSshStringBytes(span, ref offset); // kdfOptions

            var numKeys = ReadUInt32BigEndian(span, ref offset);
            if (numKeys == 0)
            {
                return false;
            }

            var firstPubBlob = MlDsa44Ed25519Key.ReadSshStringBytes(span, ref offset);
            var pubOffset = 0;
            var algName = MlDsa44Ed25519Key.ReadSshStringUtf8(firstPubBlob, ref pubOffset);
            return string.Equals(algName, MlDsa44Ed25519Key.AlgorithmName, StringComparison.Ordinal);
        }
        catch
        {
            return false;
        }
    }

    public static string EncodePrivateKeyPem(MlDsa44Ed25519Key key, string? comment, string? exportPassword)
    {
        ArgumentNullException.ThrowIfNull(key);

        var isEncrypted = !string.IsNullOrEmpty(exportPassword);
        var blockSize = isEncrypted ? 16 : 8;
        var publicBlob = key.GetPublicKeyWireBlob();
        var pkBytes = key.GetPublicKeyBytes();
        var skBytes = key.GetPrivateKeyBytesCopy();
        var commentBytes = Encoding.UTF8.GetBytes(comment ?? key.Comment ?? string.Empty);

        byte[]? privatePlain = null;
        byte[]? derived = null;
        byte[]? aesKey = null;
        byte[]? counter = null;
        byte[]? encryptedPrivate = null;

        try
        {
            using (var privMs = new MemoryStream())
            {
                var checkInt = (uint)RandomNumberGenerator.GetInt32(int.MinValue, int.MaxValue);
                WriteUInt32BigEndian(privMs, checkInt);
                WriteUInt32BigEndian(privMs, checkInt);
                WriteSshString(privMs, Encoding.ASCII.GetBytes(MlDsa44Ed25519Key.AlgorithmName));
                WriteSshString(privMs, pkBytes);
                WriteSshString(privMs, skBytes);
                WriteSshString(privMs, commentBytes);

                byte pad = 1;
                while (privMs.Length % blockSize != 0)
                {
                    privMs.WriteByte(pad++);
                }

                privatePlain = privMs.ToArray();
            }

            using var outerMs = new MemoryStream();
            outerMs.Write(OpenSshKeyMagic);

            if (!isEncrypted)
            {
                WriteSshString(outerMs, "none"u8);
                WriteSshString(outerMs, "none"u8);
                WriteSshString(outerMs, ReadOnlySpan<byte>.Empty);
                WriteUInt32BigEndian(outerMs, 1);
                WriteSshString(outerMs, publicBlob);
                WriteSshString(outerMs, privatePlain);
            }
            else
            {
                const int rounds = 16;
                var salt = RandomNumberGenerator.GetBytes(16);
                derived = OpenSshBcryptPbkdf.DeriveKey(Encoding.UTF8.GetBytes(exportPassword!), salt, rounds, 48);
                aesKey = derived.AsSpan(0, 32).ToArray();
                counter = derived.AsSpan(32, 16).ToArray();
                encryptedPrivate = new byte[privatePlain.Length];

                ApplyAesCtr(aesKey, counter, privatePlain, encryptedPrivate);

                byte[] kdfOptions;
                using (var kdfMs = new MemoryStream())
                {
                    WriteSshString(kdfMs, salt);
                    WriteUInt32BigEndian(kdfMs, rounds);
                    kdfOptions = kdfMs.ToArray();
                }

                WriteSshString(outerMs, "aes256-ctr"u8);
                WriteSshString(outerMs, "bcrypt"u8);
                WriteSshString(outerMs, kdfOptions);
                WriteUInt32BigEndian(outerMs, 1);
                WriteSshString(outerMs, publicBlob);
                WriteSshString(outerMs, encryptedPrivate);
            }

            return PemEncoding.WriteString("OPENSSH PRIVATE KEY", outerMs.ToArray()) + "\n";
        }
        finally
        {
            CryptographicOperations.ZeroMemory(skBytes);
            if (privatePlain is not null) CryptographicOperations.ZeroMemory(privatePlain);
            if (derived is not null) CryptographicOperations.ZeroMemory(derived);
            if (aesKey is not null) CryptographicOperations.ZeroMemory(aesKey);
            if (counter is not null) CryptographicOperations.ZeroMemory(counter);
            if (encryptedPrivate is not null) CryptographicOperations.ZeroMemory(encryptedPrivate);
        }
    }

    public static bool TryDecodePrivateKeyPem(
        string pemText,
        string? passphrase,
        out MlDsa44Ed25519Key? key,
        out bool needsPassphrase,
        out string error)
    {
        key = null;
        needsPassphrase = false;
        error = string.Empty;

        byte[]? derived = null;
        byte[]? privatePlain = null;
        byte[]? skCopy = null;

        try
        {
            if (!PemEncoding.TryFind(pemText, out var fields) ||
                !pemText.AsSpan(fields.Label).SequenceEqual("OPENSSH PRIVATE KEY"))
            {
                error = "Not a valid OpenSSH private key PEM file.";
                return false;
            }

            var blob = Convert.FromBase64String(pemText[fields.Base64Data]);
            var span = blob.AsSpan();
            if (!span.StartsWith(OpenSshKeyMagic))
            {
                error = "Invalid OpenSSH key magic header.";
                return false;
            }

            var offset = OpenSshKeyMagic.Length;
            var cipherName = MlDsa44Ed25519Key.ReadSshStringUtf8(span, ref offset);
            var kdfName = MlDsa44Ed25519Key.ReadSshStringUtf8(span, ref offset);
            var kdfOptions = MlDsa44Ed25519Key.ReadSshStringBytes(span, ref offset);
            var numKeys = ReadUInt32BigEndian(span, ref offset);
            if (numKeys == 0)
            {
                error = "OpenSSH private key contains no keys.";
                return false;
            }

            byte[]? firstPublicBlob = null;
            for (uint i = 0; i < numKeys; i++)
            {
                var pubBlob = MlDsa44Ed25519Key.ReadSshStringBytes(span, ref offset);
                if (i == 0)
                {
                    firstPublicBlob = pubBlob.ToArray();
                }
            }

            if (firstPublicBlob is null)
            {
                error = "OpenSSH private key is missing a public key section.";
                return false;
            }

            var pubOffset = 0;
            var pubAlg = MlDsa44Ed25519Key.ReadSshStringUtf8(firstPublicBlob, ref pubOffset);
            if (!string.Equals(pubAlg, MlDsa44Ed25519Key.AlgorithmName, StringComparison.Ordinal))
            {
                error = $"Expected '{MlDsa44Ed25519Key.AlgorithmName}' key, found '{pubAlg}'.";
                return false;
            }

            var expectedPubPk = MlDsa44Ed25519Key.ReadSshStringBytes(firstPublicBlob, ref pubOffset);
            if (pubOffset != firstPublicBlob.Length || expectedPubPk.Length != MlDsa44Ed25519Key.CompositePublicKeySize)
            {
                error = $"Invalid '{MlDsa44Ed25519Key.AlgorithmName}' public key section.";
                return false;
            }

            var privateBlob = MlDsa44Ed25519Key.ReadSshStringBytes(span, ref offset);
            var isEncrypted = !string.Equals(cipherName, "none", StringComparison.Ordinal);

            if (!isEncrypted)
            {
                privatePlain = privateBlob.ToArray();
            }
            else
            {
                if (string.IsNullOrEmpty(passphrase))
                {
                    needsPassphrase = true;
                    error = "Passphrase required to unlock encrypted private key.";
                    return false;
                }

                if (!string.Equals(kdfName, "bcrypt", StringComparison.Ordinal))
                {
                    error = $"Unsupported OpenSSH KDF '{kdfName}'.";
                    return false;
                }

                var kdfOffset = 0;
                var salt = MlDsa44Ed25519Key.ReadSshStringBytes(kdfOptions, ref kdfOffset);
                var rounds = ReadUInt32BigEndian(kdfOptions, ref kdfOffset);
                if (kdfOffset != kdfOptions.Length || rounds == 0 || rounds > (1u << 20))
                {
                    error = "Invalid bcrypt KDF options in OpenSSH private key.";
                    return false;
                }

                var (keyLen, ivLen, isCtr) = cipherName switch
                {
                    "aes256-ctr" => (32, 16, true),
                    "aes192-ctr" => (24, 16, true),
                    "aes128-ctr" => (16, 16, true),
                    "aes256-cbc" => (32, 16, false),
                    "aes192-cbc" => (24, 16, false),
                    "aes128-cbc" => (16, 16, false),
                    _ => (0, 0, false)
                };

                if (keyLen == 0)
                {
                    error = $"Unsupported OpenSSH key cipher '{cipherName}'.";
                    return false;
                }

                if (privateBlob.Length == 0 || privateBlob.Length % 16 != 0)
                {
                    error = "Invalid encrypted private key payload length.";
                    return false;
                }

                derived = OpenSshBcryptPbkdf.DeriveKey(Encoding.UTF8.GetBytes(passphrase), salt, (int)rounds, keyLen + ivLen);
                var aesKey = derived.AsSpan(0, keyLen).ToArray();
                var ivOrCounter = derived.AsSpan(keyLen, ivLen).ToArray();
                privatePlain = new byte[privateBlob.Length];

                try
                {
                    if (isCtr)
                    {
                        ApplyAesCtr(aesKey, ivOrCounter, privateBlob, privatePlain);
                    }
                    else
                    {
                        using var aes = Aes.Create();
                        aes.Key = aesKey;
                        aes.DecryptCbc(privateBlob, ivOrCounter, privatePlain, PaddingMode.None);
                    }
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(aesKey);
                    CryptographicOperations.ZeroMemory(ivOrCounter);
                }
            }

            var privSpan = privatePlain.AsSpan();
            var privOffset = 0;
            var checkInt1 = ReadUInt32BigEndian(privSpan, ref privOffset);
            var checkInt2 = ReadUInt32BigEndian(privSpan, ref privOffset);
            if (checkInt1 != checkInt2)
            {
                if (isEncrypted)
                {
                    needsPassphrase = true;
                    error = "Incorrect passphrase or unable to decrypt key file.";
                }
                else
                {
                    error = "OpenSSH private key checkint mismatch.";
                }
                return false;
            }

            var privAlg = MlDsa44Ed25519Key.ReadSshStringUtf8(privSpan, ref privOffset);
            if (!string.Equals(privAlg, MlDsa44Ed25519Key.AlgorithmName, StringComparison.Ordinal))
            {
                error = $"Private key algorithm mismatch ('{privAlg}').";
                return false;
            }

            var privPk = MlDsa44Ed25519Key.ReadSshStringBytes(privSpan, ref privOffset);
            var privSk = MlDsa44Ed25519Key.ReadSshStringBytes(privSpan, ref privOffset);
            var comment = MlDsa44Ed25519Key.ReadSshStringUtf8(privSpan, ref privOffset);

            // Validate deterministic OpenSSH padding: 1, 2, 3, ...
            var remaining = privSpan.Length - privOffset;
            for (var i = 0; i < remaining; i++)
            {
                if (privSpan[privOffset + i] != (byte)(i + 1))
                {
                    if (isEncrypted)
                    {
                        needsPassphrase = true;
                        error = "Incorrect passphrase or unable to decrypt key file.";
                    }
                    else
                    {
                        error = "Invalid padding in OpenSSH private key.";
                    }
                    return false;
                }
            }

            if (!CryptographicOperations.FixedTimeEquals(privPk, expectedPubPk))
            {
                error = "OpenSSH public and private key sections do not match.";
                return false;
            }

            skCopy = privSk.ToArray();
            key = MlDsa44Ed25519Key.FromRawComponents(privPk, skCopy, comment);
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
        finally
        {
            if (derived is not null) CryptographicOperations.ZeroMemory(derived);
            if (privatePlain is not null) CryptographicOperations.ZeroMemory(privatePlain);
            if (skCopy is not null) CryptographicOperations.ZeroMemory(skCopy);
        }
    }

    private static void ApplyAesCtr(byte[] aesKey, byte[] counter, ReadOnlySpan<byte> input, Span<byte> output)
    {
        using var aes = Aes.Create();
        aes.Key = aesKey;
        aes.Mode = CipherMode.ECB;
        aes.Padding = PaddingMode.None;

        Span<byte> keystream = stackalloc byte[16];
        Span<byte> counterBlock = stackalloc byte[16];
        counter.CopyTo(counterBlock);

        for (var offset = 0; offset < input.Length; offset += 16)
        {
            aes.EncryptEcb(counterBlock, keystream, PaddingMode.None);
            var blockLen = Math.Min(16, input.Length - offset);
            for (var i = 0; i < blockLen; i++)
            {
                output[offset + i] = (byte)(input[offset + i] ^ keystream[i]);
            }

            for (var b = 15; b >= 0; b--)
            {
                if (++counterBlock[b] != 0)
                {
                    break;
                }
            }
        }
    }

    private static uint ReadUInt32BigEndian(ReadOnlySpan<byte> data, ref int offset)
    {
        if (offset + 4 > data.Length)
        {
            throw new FormatException("Unexpected end of SSH binary buffer.");
        }

        var value = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(offset, 4));
        offset += 4;
        return value;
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
}
