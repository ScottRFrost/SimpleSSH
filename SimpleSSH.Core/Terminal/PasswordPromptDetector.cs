using System.Text.RegularExpressions;

namespace SimpleSSH.Core.Terminal;

public readonly record struct PasswordPromptMatch(bool IsMatch, bool IsColonPromptCandidate);

/// <summary>
/// Detects interactive terminal password prompts (e.g., su, sudo, doas, ssh, PAM) using
/// language-independent command-context, structural PAM/SSH patterns, and multilingual keywords.
/// </summary>
public static partial class PasswordPromptDetector
{
    private static readonly HashSet<string> AuthCommands = new(StringComparer.OrdinalIgnoreCase)
    {
        "sudo", "su", "doas", "passwd", "pkexec", "pfexec", "dzdo", "runas",
        "ssh", "scp", "sftp", "rsync", "ssh-copy-id", "sshfs",
        "kinit", "gpg", "gpg2", "cryptsetup", "mount.cifs", "smbclient",
        "mysql", "psql", "chsh", "chfn", "login", "ksu"
    };

    private static readonly string[] MultilingualPasswordTerms =
    [
        "password", "passphrase", "passwort", "mot de passe", "contraseña", "contrasena",
        "clave", "senha", "palavrapasse", "palavra-passe", "wachtwoord", "hasło", "haslo",
        "heslo", "jelszó", "parolă", "parola", "adgangskode", "lösenord", "losenord",
        "passord", "salasana", "parola", "šifra", "lozinka", "geslo",
        "пароль", "пароля", "парола", "κωδικός", "кώδικας",
        "パスワード", "パスフレーズ", "暗証番号",
        "密码", "密碼", "口令", "비밀번호", "암호",
        "كلمة المرور", "كلمة السر", "סיסמה", "पासवर्ड"
    ];

    private static readonly string[] TotpExcludeTerms =
    [
        "verification code", "one-time", "totp", "2fa", "mfa",
        "authenticator", "security code", "second factor"
    ];

    [GeneratedRegex(@"^\[sudo\]|^doas\s*\([^)]+\)|^[^@\s:]+@[^:\s]+(?:'s|\s)", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex UniversalPamStructureRegex();

    [GeneratedRegex(@"(?:^|[;&|]\s*)(?<cmd>[a-zA-Z0-9._-]+)(?:\s|$)", RegexOptions.Compiled)]
    private static partial Regex CommandTokenRegex();

    public static PasswordPromptMatch Analyze(TerminalPromptContext ctx)
    {
        if (ctx.IsAlternateScreen || string.IsNullOrWhiteSpace(ctx.CurrentRowText))
        {
            return default;
        }

        var trimmed = ctx.CurrentRowText.TrimEnd();
        if (trimmed.Length == 0 || trimmed.Length > 140)
        {
            return default;
        }

        // Cursor should sit on the prompt line at or near the end of the text
        if (ctx.CursorCol < Math.Max(1, trimmed.Length - 2))
        {
            return default;
        }

        // Exclude normal interactive shell prompts ($ / # / % / >)
        var lastChar = trimmed[^1];
        if (lastChar is '$' or '#' or '%' or '>')
        {
            return default;
        }

        // Never treat OTP/2FA verification prompts as password prompts
        foreach (var otpTerm in TotpExcludeTerms)
        {
            if (trimmed.Contains(otpTerm, StringComparison.OrdinalIgnoreCase))
            {
                return default;
            }
        }

        var endsWithColon = lastChar is ':' or '：';

        // Layer 1: Universal language-independent command-context heuristic
        // If previous non-empty line(s) executed su/sudo/doas/ssh/passwd/... and current line ends with ':' or '：'
        if (endsWithColon && HasRecentAuthCommand(ctx.PreviousNonEmptyRows))
        {
            return new PasswordPromptMatch(IsMatch: true, IsColonPromptCandidate: true);
        }

        // Layer 2: Universal PAM / sudo / doas / SSH structural format regardless of localized word
        if (endsWithColon && UniversalPamStructureRegex().IsMatch(trimmed.TrimStart()))
        {
            return new PasswordPromptMatch(IsMatch: true, IsColonPromptCandidate: true);
        }

        // Also catch short PIN: prompts
        if (trimmed.Equals("PIN:", StringComparison.OrdinalIgnoreCase))
        {
            return new PasswordPromptMatch(IsMatch: true, IsColonPromptCandidate: true);
        }

        // Layer 3: Multilingual keyword fallback when line ends with colon or '(' / '['
        if (endsWithColon || trimmed.EndsWith("] ", StringComparison.Ordinal) || lastChar is '?' or '？')
        {
            foreach (var term in MultilingualPasswordTerms)
            {
                if (trimmed.Contains(term, StringComparison.OrdinalIgnoreCase))
                {
                    return new PasswordPromptMatch(IsMatch: true, IsColonPromptCandidate: endsWithColon);
                }
            }
        }

        return new PasswordPromptMatch(IsMatch: false, IsColonPromptCandidate: endsWithColon);
    }

    private static bool HasRecentAuthCommand(string[] previousRows)
    {
        foreach (var rawLine in previousRows)
        {
            var commandPart = StripShellPromptPrefix(rawLine);
            if (string.IsNullOrWhiteSpace(commandPart))
            {
                continue;
            }

            foreach (Match m in CommandTokenRegex().Matches(commandPart))
            {
                var cmd = m.Groups["cmd"].Value;
                if (AuthCommands.Contains(cmd))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static string StripShellPromptPrefix(string line)
    {
        // Strip common shell prompt terminators like "user@host:~$ su root" or "[root@host ~]# doas -s"
        ReadOnlySpan<string> markers = ["$ ", "# ", "% ", "> "];
        var bestIdx = -1;
        var markerLen = 0;

        foreach (var marker in markers)
        {
            var idx = line.IndexOf(marker, StringComparison.Ordinal);
            if (idx >= 0 && idx < 80 && (bestIdx < 0 || idx < bestIdx))
            {
                bestIdx = idx;
                markerLen = marker.Length;
            }
        }

        return bestIdx >= 0 ? line[(bestIdx + markerLen)..].TrimStart() : line.TrimStart();
    }
}
