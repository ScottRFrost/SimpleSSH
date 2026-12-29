namespace SimpleSSH.Core.Terminal;

public enum TerminalKey
{
    None = 0,
    Enter,
    Back,
    Tab,
    Escape,
    Space,
    Up,
    Down,
    Right,
    Left,
    Home,
    End,
    Insert,
    Delete,
    PageUp,
    PageDown,
    F1,
    F2,
    F3,
    F4,
    F5,
    F6,
    F7,
    F8,
    F9,
    F10,
    F11,
    F12
}

/// <summary>
/// Pure VT/xterm keyboard, Ctrl/Alt modifier, SGR/X10 mouse, and bracketed paste encoder.
/// </summary>
public static class TerminalInputEncoder
{
    public static string? EncodeSpecialKey(
        TerminalKey key,
        bool appCursor,
        bool shift,
        bool alt,
        bool ctrl,
        int kittyFlags = 0)
    {
        var mod = 1 + (shift ? 1 : 0) + (alt ? 2 : 0) + (ctrl ? 4 : 0);

        if ((kittyFlags & 1) != 0)
        {
            switch (key)
            {
                case TerminalKey.Escape:
                    return mod > 1 ? $"\x1b[27;{mod}u" : "\x1b[27u";
                case TerminalKey.Enter when mod > 1:
                    return $"\x1b[13;{mod}u";
                case TerminalKey.Tab when mod > 1:
                    return $"\x1b[9;{mod}u";
                case TerminalKey.Back when mod > 1:
                    return $"\x1b[127;{mod}u";
            }
        }

        return key switch
        {
            TerminalKey.Enter => "\r",
            TerminalKey.Back => ctrl ? "\b" : "\x7f",
            TerminalKey.Tab => shift ? "\x1b[Z" : "\t",
            TerminalKey.Escape => "\x1b",
            TerminalKey.Space when !alt && !ctrl => " ",

            TerminalKey.Up => mod > 1 ? $"\x1b[1;{mod}A" : (appCursor ? "\x1bOA" : "\x1b[A"),
            TerminalKey.Down => mod > 1 ? $"\x1b[1;{mod}B" : (appCursor ? "\x1bOB" : "\x1b[B"),
            TerminalKey.Right => mod > 1 ? $"\x1b[1;{mod}C" : (appCursor ? "\x1bOC" : "\x1b[C"),
            TerminalKey.Left => mod > 1 ? $"\x1b[1;{mod}D" : (appCursor ? "\x1bOD" : "\x1b[D"),

            TerminalKey.Home => mod > 1 ? $"\x1b[1;{mod}H" : (appCursor ? "\x1bOH" : "\x1b[H"),
            TerminalKey.End => mod > 1 ? $"\x1b[1;{mod}F" : (appCursor ? "\x1bOF" : "\x1b[F"),

            TerminalKey.Insert => mod > 1 ? $"\x1b[2;{mod}~" : "\x1b[2~",
            TerminalKey.Delete => mod > 1 ? $"\x1b[3;{mod}~" : "\x1b[3~",
            TerminalKey.PageUp => mod > 1 ? $"\x1b[5;{mod}~" : "\x1b[5~",
            TerminalKey.PageDown => mod > 1 ? $"\x1b[6;{mod}~" : "\x1b[6~",

            TerminalKey.F1 => mod > 1 ? $"\x1b[1;{mod}P" : "\x1bOP",
            TerminalKey.F2 => mod > 1 ? $"\x1b[1;{mod}Q" : "\x1bOQ",
            TerminalKey.F3 => mod > 1 ? $"\x1b[1;{mod}R" : "\x1bOR",
            TerminalKey.F4 => mod > 1 ? $"\x1b[1;{mod}S" : "\x1bOS",
            TerminalKey.F5 => mod > 1 ? $"\x1b[15;{mod}~" : "\x1b[15~",
            TerminalKey.F6 => mod > 1 ? $"\x1b[17;{mod}~" : "\x1b[17~",
            TerminalKey.F7 => mod > 1 ? $"\x1b[18;{mod}~" : "\x1b[18~",
            TerminalKey.F8 => mod > 1 ? $"\x1b[19;{mod}~" : "\x1b[19~",
            TerminalKey.F9 => mod > 1 ? $"\x1b[20;{mod}~" : "\x1b[20~",
            TerminalKey.F10 => mod > 1 ? $"\x1b[21;{mod}~" : "\x1b[21~",
            TerminalKey.F11 => mod > 1 ? $"\x1b[23;{mod}~" : "\x1b[23~",
            TerminalKey.F12 => mod > 1 ? $"\x1b[24;{mod}~" : "\x1b[24~",
            _ => null
        };
    }

    public static string EncodeCtrlLetter(char letter)
    {
        var upper = char.ToUpperInvariant(letter);
        var controlChar = (char)(1 + (upper - 'A'));
        return controlChar.ToString();
    }

    public static string? EncodeCtrlSpecial(TerminalKey key) => key switch
    {
        TerminalKey.Space => "\0",
        _ => null
    };

    public static string EncodeAltChar(char ch) => $"\x1b{ch}";

    public static string? EncodeAltSpecial(TerminalKey key) => key switch
    {
        TerminalKey.Back => "\x1b\x7f",
        TerminalKey.Enter => "\x1b\r",
        TerminalKey.Escape => "\x1b\x1b",
        _ => null
    };

    public static string EncodeMouseSequence(int buttonCode, int col, int row, bool pressed, bool sgrMouseMode)
    {
        var cx = Math.Max(1, col + 1);
        var cy = Math.Max(1, row + 1);

        if (sgrMouseMode)
        {
            var suffix = pressed ? 'M' : 'm';
            return $"\x1b[<{buttonCode};{cx};{cy}{suffix}";
        }

        var cb = (char)(32 + (pressed ? buttonCode : 3));
        var x = (char)(32 + Math.Clamp(cx, 1, 223));
        var y = (char)(32 + Math.Clamp(cy, 1, 223));
        return $"\x1b[M{cb}{x}{y}";
    }

    public static string EncodeKittyCodePoint(int codePoint, bool shift, bool alt, bool ctrl)
    {
        var mod = 1 + (shift ? 1 : 0) + (alt ? 2 : 0) + (ctrl ? 4 : 0);
        return mod > 1 ? $"\x1b[{codePoint};{mod}u" : $"\x1b[{codePoint}u";
    }

    public static string EncodeOsc52ClipboardResponse(string selection, string text)
    {
        var sel = string.IsNullOrEmpty(selection) ? "c" : selection;
        var b64 = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(text ?? string.Empty));
        return $"\x1b]52;{sel};{b64}\x1b\\";
    }

    public static string EncodePaste(string text, bool bracketedPasteMode)
    {
        var normalized = text.Replace("\r\n", "\r").Replace('\n', '\r');
        return bracketedPasteMode
            ? $"\x1b[200~{normalized}\x1b[201~"
            : normalized;
    }
}
