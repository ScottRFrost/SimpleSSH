using SimpleSSH.Core.Models;

namespace SimpleSSH.Core.Terminal;

public enum CellColorKind : byte
{
    Default = 0,
    Indexed = 1,
    TrueColor = 2
}

/// <summary>
/// Compact value-type color specification supporting terminal default, 256-color palette, and 24-bit TrueColor.
/// </summary>
public readonly record struct TerminalColorSpec(CellColorKind Kind, byte R, byte G, byte B)
{
    public static readonly TerminalColorSpec Default = new(CellColorKind.Default, 0, 0, 0);

    public byte Index => R;

    public static TerminalColorSpec FromIndexed(int index)
        => new(CellColorKind.Indexed, (byte)Math.Clamp(index, 0, 255), 0, 0);

    public static TerminalColorSpec FromRgb(byte r, byte g, byte b)
        => new(CellColorKind.TrueColor, r, g, b);
}

[Flags]
public enum CellStyleFlags : ushort
{
    None = 0,
    Bold = 1 << 0,
    Dim = 1 << 1,
    Italic = 1 << 2,
    Underline = 1 << 3,
    Blink = 1 << 4,
    Inverse = 1 << 5,
    Hidden = 1 << 6,
    Strikethrough = 1 << 7
}

public enum CursorStyle : byte
{
    Default = 0,
    BlinkingBlock = 1,
    SteadyBlock = 2,
    BlinkingUnderline = 3,
    SteadyUnderline = 4,
    BlinkingBar = 5,
    SteadyBar = 6
}

public enum UnderlineStyle : byte
{
    None = 0,
    Straight = 1,
    Double = 2,
    Curly = 3,
    Dotted = 4,
    Dashed = 5
}

public enum TerminalProgressKind : byte
{
    Hidden = 0,
    Normal = 1,
    Error = 2,
    Indeterminate = 3,
    Paused = 4
}

public readonly record struct TerminalProgressInfo(TerminalProgressKind Kind, int Percent);

public readonly record struct TerminalSearchMatch(int VirtualRow, int StartCol, int Length);

public readonly record struct TerminalHyperlinkSpan(int Row, int StartCol, int EndCol, string Uri);

public sealed record TerminalFeatureOptions(
    bool AllowOsc52Write = true,
    bool AllowOsc52Read = false,
    bool EnableDynamicTitle = true,
    bool EnableSynchronizedOutput = true,
    bool EnableFocusReporting = true,
    bool EnableKittyKeyboard = true,
    bool EnableHyperlinks = true,
    bool EnableBellAndNotifications = true)
{
    public static readonly TerminalFeatureOptions Default = new();
}

/// <summary>
/// Full SGR state assigned to each cell in the terminal grid.
/// </summary>
public readonly record struct CellAttributes(
    TerminalColorSpec Foreground,
    TerminalColorSpec Background,
    CellStyleFlags Style,
    UnderlineStyle Underline = UnderlineStyle.None,
    TerminalColorSpec UnderlineColor = default)
{
    public static readonly CellAttributes Default = new(
        TerminalColorSpec.Default,
        TerminalColorSpec.Default,
        CellStyleFlags.None,
        UnderlineStyle.None,
        TerminalColorSpec.Default);
}

/// <summary>
/// Single character cell inside the terminal buffer.
/// </summary>
public readonly record struct TerminalCell(
    int CodePoint,
    CellAttributes Attributes,
    byte Width,
    ushort HyperlinkId = 0)
{
    public static readonly TerminalCell Empty = new(' ', CellAttributes.Default, 1, 0);

    public static TerminalCell CreateBlank(CellAttributes backgroundErasureAttributes)
    {
        var attrs = new CellAttributes(
            TerminalColorSpec.Default,
            backgroundErasureAttributes.Background,
            CellStyleFlags.None,
            UnderlineStyle.None,
            TerminalColorSpec.Default);
        return new TerminalCell(' ', attrs, 1, 0);
    }

    public static TerminalCell CreateWideContinuation(CellAttributes attributes, ushort hyperlinkId = 0)
        => new(' ', attributes, 0, hyperlinkId);
}

/// <summary>
/// Resolves terminal color indices and 24-bit TrueColor values using the active theme palette.
/// Thread-safe via atomic immutable snapshot swap so background/render threads stay lock-free.
/// </summary>
public static class TerminalColorPalette
{
    private sealed class PaletteSnapshot
    {
        public PaletteSnapshot(AppThemeDefinition theme)
        {
            DefaultForegroundRgb = theme.TerminalForeground;
            DefaultBoldForegroundRgb = theme.TerminalBoldForeground;
            DefaultBackgroundRgb = theme.TerminalBackground;
            CursorRgb = theme.TerminalCursor;
            SelectionArgb = theme.TerminalSelectionArgb;
            SuccessRgb = ParseHexRgb(theme.Success, 0x006CCB5F);
            SuccessContainerRgb = ParseHexRgb(theme.SuccessContainer, 0x00182C1B);
            ErrorRgb = string.Equals(theme.Id, AppThemeCatalog.DefaultThemeId, StringComparison.OrdinalIgnoreCase)
                ? 0x00E74856u
                : ParseHexRgb(theme.Error, 0x00E74856u);
            IsLight = theme.IsLight;
            Palette256Rgb = BuildPalette256(theme.Ansi16);
        }

        public uint DefaultForegroundRgb { get; }
        public uint DefaultBoldForegroundRgb { get; }
        public uint DefaultBackgroundRgb { get; }
        public uint CursorRgb { get; }
        public uint SelectionArgb { get; }
        public uint SuccessRgb { get; }
        public uint SuccessContainerRgb { get; }
        public uint ErrorRgb { get; }
        public bool IsLight { get; }
        public uint[] Palette256Rgb { get; }

        private static uint ParseHexRgb(string? hex, uint fallback)
        {
            if (string.IsNullOrWhiteSpace(hex))
            {
                return fallback;
            }

            var span = hex.AsSpan().Trim();
            if (span.StartsWith('#'))
            {
                span = span[1..];
            }

            if (span.Length == 6 && uint.TryParse(span, System.Globalization.NumberStyles.HexNumber, null, out var rgb))
            {
                return rgb & 0x00FFFFFFu;
            }

            return fallback;
        }
    }

    private static volatile PaletteSnapshot _current = new(AppThemeCatalog.Default);

    public static event EventHandler? PaletteChanged;

    public static uint DefaultForegroundRgb => _current.DefaultForegroundRgb;
    public static uint DefaultBoldForegroundRgb => _current.DefaultBoldForegroundRgb;
    public static uint DefaultBackgroundRgb => _current.DefaultBackgroundRgb;
    public static uint CursorRgb => _current.CursorRgb;
    public static uint SelectionArgb => _current.SelectionArgb;
    public static uint SuccessRgb => _current.SuccessRgb;
    public static uint SuccessContainerRgb => _current.SuccessContainerRgb;
    public static uint ErrorRgb => _current.ErrorRgb;
    public static bool IsLightTheme => _current.IsLight;

    public static void ApplyTheme(AppThemeDefinition theme)
    {
        _current = new PaletteSnapshot(theme);
        PaletteChanged?.Invoke(null, EventArgs.Empty);
    }

    private static uint[] BuildPalette256(uint[] ansi16)
    {
        var table = new uint[256];

        var copyLen = Math.Min(16, ansi16.Length);
        Array.Copy(ansi16, table, copyLen);

        // 16..231: 6x6x6 xterm color cube
        for (var i = 16; i < 232; i++)
        {
            var idx = i - 16;
            var rStep = idx / 36;
            var gStep = (idx % 36) / 6;
            var bStep = idx % 6;

            var r = (byte)(rStep == 0 ? 0 : 55 + rStep * 40);
            var g = (byte)(gStep == 0 ? 0 : 55 + gStep * 40);
            var b = (byte)(bStep == 0 ? 0 : 55 + bStep * 40);

            table[i] = ((uint)r << 16) | ((uint)g << 8) | b;
        }

        // 232..255: 24-step grayscale ramp
        for (var i = 232; i < 256; i++)
        {
            var gray = (byte)(8 + (i - 232) * 10);
            table[i] = ((uint)gray << 16) | ((uint)gray << 8) | gray;
        }

        return table;
    }

    public static uint GetPaletteRgb(int index)
        => _current.Palette256Rgb[Math.Clamp(index, 0, 255)];

    public static (uint FgRgb, uint BgRgb) ResolveRgb(CellAttributes attributes)
    {
        var snap = _current;
        var table = snap.Palette256Rgb;
        var style = attributes.Style;
        var isBold = (style & CellStyleFlags.Bold) != 0;

        var fgRgb = attributes.Foreground.Kind switch
        {
            CellColorKind.Indexed => table[
                isBold && attributes.Foreground.Index < 8
                    ? attributes.Foreground.Index + 8
                    : attributes.Foreground.Index],
            CellColorKind.TrueColor => ((uint)attributes.Foreground.R << 16)
                                     | ((uint)attributes.Foreground.G << 8)
                                     | attributes.Foreground.B,
            _ => isBold ? snap.DefaultBoldForegroundRgb : snap.DefaultForegroundRgb
        };

        var bgRgb = attributes.Background.Kind switch
        {
            CellColorKind.Indexed => table[attributes.Background.Index],
            CellColorKind.TrueColor => ((uint)attributes.Background.R << 16)
                                     | ((uint)attributes.Background.G << 8)
                                     | attributes.Background.B,
            _ => snap.DefaultBackgroundRgb
        };

        if ((style & CellStyleFlags.Inverse) != 0)
        {
            (fgRgb, bgRgb) = (bgRgb, fgRgb);
        }

        if ((style & CellStyleFlags.Dim) != 0)
        {
            fgRgb = BlendRgb(fgRgb, bgRgb, 0.62f);
        }

        if ((style & CellStyleFlags.Hidden) != 0)
        {
            fgRgb = bgRgb;
        }

        return (fgRgb, bgRgb);
    }

    public static uint ResolveUnderlineRgb(CellAttributes attributes, uint fallbackFgRgb)
    {
        var snap = _current;
        return attributes.UnderlineColor.Kind switch
        {
            CellColorKind.Indexed => snap.Palette256Rgb[attributes.UnderlineColor.Index],
            CellColorKind.TrueColor => ((uint)attributes.UnderlineColor.R << 16)
                                     | ((uint)attributes.UnderlineColor.G << 8)
                                     | attributes.UnderlineColor.B,
            _ => fallbackFgRgb
        };
    }

    public static uint BlendRgb(uint fgRgb, uint bgRgb, float fgWeight)
    {
        var fr = (byte)((fgRgb >> 16) & 0xFF);
        var fg = (byte)((fgRgb >> 8) & 0xFF);
        var fb = (byte)(fgRgb & 0xFF);

        var br = (byte)((bgRgb >> 16) & 0xFF);
        var bg = (byte)((bgRgb >> 8) & 0xFF);
        var bb = (byte)(bgRgb & 0xFF);

        var r = (byte)Math.Clamp((int)(br + (fr - br) * fgWeight), 0, 255);
        var g = (byte)Math.Clamp((int)(bg + (fg - bg) * fgWeight), 0, 255);
        var b = (byte)Math.Clamp((int)(bb + (fb - bb) * fgWeight), 0, 255);

        return ((uint)r << 16) | ((uint)g << 8) | b;
    }

    public static (byte R, byte G, byte B) UnpackRgb(uint rgb) =>
        ((byte)((rgb >> 16) & 0xFF), (byte)((rgb >> 8) & 0xFF), (byte)(rgb & 0xFF));
}
