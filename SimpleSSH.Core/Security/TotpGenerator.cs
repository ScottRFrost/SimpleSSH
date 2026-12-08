using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;

namespace SimpleSSH.Core.Security;

public enum TotpHashAlgorithm
{
    Sha1,
    Sha256,
    Sha512
}

public readonly record struct TotpConfig(
    byte[] SecretBytes,
    TotpHashAlgorithm Algorithm,
    int Digits,
    int PeriodSeconds);

/// <summary>
/// Pure-.NET RFC 6238 / RFC 4226 TOTP parser and code generator supporting Base32 secrets and otpauth:// URIs.
/// </summary>
public static class TotpGenerator
{
    private const string Base32Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";

    public static bool TryParse(string? secretOrUri, out TotpConfig config, out string error)
    {
        config = default;
        error = string.Empty;

        if (string.IsNullOrWhiteSpace(secretOrUri))
        {
            error = "TOTP secret cannot be empty.";
            return false;
        }

        var trimmed = secretOrUri.Trim();
        var algorithm = TotpHashAlgorithm.Sha1;
        var digits = 6;
        var periodSeconds = 30;
        string rawSecret;

        if (trimmed.StartsWith("otpauth://", StringComparison.OrdinalIgnoreCase))
        {
            if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) ||
                !uri.Scheme.Equals("otpauth", StringComparison.OrdinalIgnoreCase) ||
                !uri.Host.Equals("totp", StringComparison.OrdinalIgnoreCase))
            {
                error = "Invalid otpauth:// TOTP URI. Expected format: otpauth://totp/...?secret=...";
                return false;
            }

            var queryParams = ParseQueryString(uri.Query);
            if (!queryParams.TryGetValue("secret", out var secretParam) || string.IsNullOrWhiteSpace(secretParam))
            {
                error = "The otpauth:// URI does not contain a 'secret' parameter.";
                return false;
            }

            rawSecret = secretParam;

            if (queryParams.TryGetValue("algorithm", out var algParam) && !string.IsNullOrWhiteSpace(algParam))
            {
                switch (algParam.Trim().ToUpperInvariant())
                {
                    case "SHA1":
                        algorithm = TotpHashAlgorithm.Sha1;
                        break;
                    case "SHA256":
                        algorithm = TotpHashAlgorithm.Sha256;
                        break;
                    case "SHA512":
                        algorithm = TotpHashAlgorithm.Sha512;
                        break;
                    default:
                        error = $"Unsupported TOTP algorithm '{algParam}'. Supported: SHA1, SHA256, SHA512.";
                        return false;
                }
            }

            if (queryParams.TryGetValue("digits", out var digitsParam) && !string.IsNullOrWhiteSpace(digitsParam))
            {
                if (!int.TryParse(digitsParam, NumberStyles.Integer, CultureInfo.InvariantCulture, out digits) ||
                    digits is < 6 or > 8)
                {
                    error = "TOTP 'digits' parameter must be between 6 and 8.";
                    return false;
                }
            }

            if (queryParams.TryGetValue("period", out var periodParam) && !string.IsNullOrWhiteSpace(periodParam))
            {
                if (!int.TryParse(periodParam, NumberStyles.Integer, CultureInfo.InvariantCulture, out periodSeconds) ||
                    periodSeconds is < 1 or > 300)
                {
                    error = "TOTP 'period' parameter must be between 1 and 300 seconds.";
                    return false;
                }
            }
        }
        else
        {
            rawSecret = trimmed;
        }

        if (!TryDecodeBase32(rawSecret, out var secretBytes, out error))
        {
            return false;
        }

        config = new TotpConfig(secretBytes, algorithm, digits, periodSeconds);
        return true;
    }

    public static string ComputeCode(string secretOrUri, DateTimeOffset? utcNow = null)
    {
        if (!TryParse(secretOrUri, out var config, out var error))
        {
            throw new FormatException(error);
        }

        return ComputeCode(config, utcNow);
    }

    public static string ComputeCode(TotpConfig config, DateTimeOffset? utcNow = null)
    {
        var period = config.PeriodSeconds > 0 ? config.PeriodSeconds : 30;
        var digits = config.Digits is >= 6 and <= 8 ? config.Digits : 6;
        var unixSeconds = (utcNow ?? DateTimeOffset.UtcNow).ToUnixTimeSeconds();
        var counter = unixSeconds >= 0
            ? unixSeconds / period
            : (unixSeconds - period + 1) / period;

        Span<byte> counterBytes = stackalloc byte[8];
        BinaryPrimitives.WriteInt64BigEndian(counterBytes, counter);

        var hash = config.Algorithm switch
        {
            TotpHashAlgorithm.Sha256 => HMACSHA256.HashData(config.SecretBytes, counterBytes),
            TotpHashAlgorithm.Sha512 => HMACSHA512.HashData(config.SecretBytes, counterBytes),
            _ => HMACSHA1.HashData(config.SecretBytes, counterBytes)
        };

        var offset = hash[^1] & 0x0F;
        var binary = ((hash[offset] & 0x7F) << 24)
            | (hash[offset + 1] << 16)
            | (hash[offset + 2] << 8)
            | hash[offset + 3];

        var mod = 1;
        for (var i = 0; i < digits; i++)
        {
            mod *= 10;
        }

        var otp = binary % mod;
        return otp.ToString($"D{digits}", CultureInfo.InvariantCulture);
    }

    private static Dictionary<string, string> ParseQueryString(string query)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(query))
        {
            return result;
        }

        var trimmed = query.TrimStart('?');
        foreach (var pair in trimmed.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eqIndex = pair.IndexOf('=');
            if (eqIndex <= 0)
            {
                continue;
            }

            var key = Uri.UnescapeDataString(pair[..eqIndex].Replace('+', ' '));
            var value = Uri.UnescapeDataString(pair[(eqIndex + 1)..].Replace('+', ' '));
            result[key] = value;
        }

        return result;
    }

    private static bool TryDecodeBase32(string input, out byte[] bytes, out string error)
    {
        bytes = [];
        error = string.Empty;

        var cleaned = new List<char>(input.Length);
        foreach (var ch in input)
        {
            if (ch is ' ' or '\t' or '\r' or '\n' or '-')
            {
                continue;
            }

            cleaned.Add(ch);
        }

        while (cleaned.Count > 0 && cleaned[^1] == '=')
        {
            cleaned.RemoveAt(cleaned.Count - 1);
        }

        if (cleaned.Count == 0)
        {
            error = "TOTP secret contains no Base32 characters.";
            return false;
        }

        var output = new List<byte>(cleaned.Count * 5 / 8 + 1);
        var buffer = 0;
        var bitsLeft = 0;

        foreach (var rawChar in cleaned)
        {
            var upper = char.ToUpperInvariant(rawChar);
            var val = Base32Alphabet.IndexOf(upper);
            if (val < 0)
            {
                error = $"Invalid Base32 character '{rawChar}' in TOTP secret. Use Base32 (A-Z, 2-7) or an otpauth:// URI.";
                return false;
            }

            buffer = (buffer << 5) | val;
            bitsLeft += 5;

            if (bitsLeft >= 8)
            {
                output.Add((byte)((buffer >> (bitsLeft - 8)) & 0xFF));
                bitsLeft -= 8;
            }
        }

        if (output.Count == 0)
        {
            error = "TOTP secret is too short to decode.";
            return false;
        }

        bytes = [.. output];
        return true;
    }
}
