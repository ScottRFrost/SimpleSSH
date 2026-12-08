using System.Text;
using System.Text.RegularExpressions;

namespace SimpleSSH.Core.Terminal;

/// <summary>
/// Normalizes SSH ShellStream ANSI/VT escape sequences into clean plain text when needed.
/// </summary>
public static partial class AnsiStripper
{
    [GeneratedRegex(@"\x1B\][^\x07\x1B]*(?:\x07|\x1B\\)", RegexOptions.Compiled)]
    private static partial Regex OscSequenceRegex();

    [GeneratedRegex(@"\x1B\[[0-9;?]*[ -/]*[@-~]", RegexOptions.Compiled)]
    private static partial Regex CsiSequenceRegex();

    [GeneratedRegex(@"\x1B[\(\)\*\+\-\.\/][0-9A-Za-z]", RegexOptions.Compiled)]
    private static partial Regex CharsetSequenceRegex();

    [GeneratedRegex(@"\x1B[@-Z\\-_]", RegexOptions.Compiled)]
    private static partial Regex TwoByteEscapeRegex();

    /// <summary>
    /// Strips ANSI CSI/OSC escape sequences and normalizes carriage returns while preserving line breaks.
    /// </summary>
    public static string Clean(string? raw)
    {
        if (string.IsNullOrEmpty(raw))
        {
            return string.Empty;
        }

        var cleaned = OscSequenceRegex().Replace(raw, string.Empty);
        cleaned = CsiSequenceRegex().Replace(cleaned, string.Empty);
        cleaned = CharsetSequenceRegex().Replace(cleaned, string.Empty);
        cleaned = TwoByteEscapeRegex().Replace(cleaned, string.Empty);

        // Normalize CRLF -> LF, then strip stray CR and BEL characters.
        cleaned = cleaned
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace("\r", string.Empty, StringComparison.Ordinal)
            .Replace("\a", string.Empty, StringComparison.Ordinal);

        if (!cleaned.Contains('\b'))
        {
            return cleaned;
        }

        var sb = new StringBuilder(cleaned.Length);
        foreach (var ch in cleaned)
        {
            if (ch == '\b')
            {
                if (sb.Length > 0 && sb[^1] != '\n')
                {
                    sb.Length--;
                }
            }
            else
            {
                sb.Append(ch);
            }
        }

        return sb.ToString();
    }
}
