using Avalonia.Platform;
using SimpleSSH.Core.Terminal;
using SkiaSharp;

namespace SimpleSSH.Controls;

/// <summary>
/// Cross-platform SkiaSharp 3 renderer for the terminal cell grid.
/// Draws true-color cell backgrounds, batched ASCII runs, pixel-exact Braille/Block/Box glyphs,
/// cursor bar, drag selection highlight, and scrollback indicator.
/// </summary>
public sealed class TerminalSkiaRenderer : IDisposable
{
    public const float DefaultFontSize = 14f;

    private static readonly string[] MonospaceCandidates =
    [
        "Cascadia Mono",
        "Consolas",
        "Menlo",
        "SF Mono",
        "DejaVu Sans Mono",
        "Liberation Mono",
        "Noto Sans Mono",
        "Droid Sans Mono",
        "Ubuntu Mono",
        "Courier New",
        "monospace"
    ];

    private readonly List<SKTypeface> _ownedTypefaces = [];
    private readonly SKFont _fontRegular;
    private readonly SKFont _fontBold;
    private readonly SKFont _fontItalic;
    private readonly SKFont _fontBoldItalic;
    private readonly SKPaint _fillPaint;
    private readonly SKPaint _strokePaint;
    private readonly SKPaint _textPaint;
    private readonly SKPath _cornerPath = new();
    private readonly SKPath _curlPath = new();
    private readonly SKPathEffect _dottedEffect = SKPathEffect.CreateDash([1.5f, 2.0f], 0f);
    private readonly SKPathEffect _dashedEffect = SKPathEffect.CreateDash([4.0f, 3.0f], 0f);
    private char[] _runChars = new char[256];
    private readonly Dictionary<long, (SKFont? Font, SKTypeface? Typeface)> _fallbackFontCache = new(128);

    private bool _metricsValid;
    private float _baselineOffset;
    private bool _disposed;

    public TerminalSkiaRenderer(float fontSize = DefaultFontSize)
    {
        FontSize = fontSize;

        var family = ResolveMonospaceFamily();
        _fontRegular = CreateFontOrBundled("avares://SimpleSSH/Assets/Fonts/RedHatMono-Regular.ttf", family, SKFontStyleWeight.Normal, SKFontStyleSlant.Upright, fontSize);
        _fontBold = CreateFontOrBundled("avares://SimpleSSH/Assets/Fonts/RedHatMono-Bold.ttf", family, SKFontStyleWeight.Bold, SKFontStyleSlant.Upright, fontSize);
        _fontItalic = CreateFontOrBundled("avares://SimpleSSH/Assets/Fonts/RedHatMono-Italic.ttf", family, SKFontStyleWeight.Normal, SKFontStyleSlant.Italic, fontSize);
        _fontBoldItalic = CreateFontOrBundled("avares://SimpleSSH/Assets/Fonts/RedHatMono-BoldItalic.ttf", family, SKFontStyleWeight.Bold, SKFontStyleSlant.Italic, fontSize);

        _fillPaint = new SKPaint
        {
            Style = SKPaintStyle.Fill,
            IsAntialias = false
        };

        _strokePaint = new SKPaint
        {
            Style = SKPaintStyle.Stroke,
            IsAntialias = true,
            StrokeCap = SKStrokeCap.Butt,
            StrokeJoin = SKStrokeJoin.Round
        };

        _textPaint = new SKPaint
        {
            Style = SKPaintStyle.Fill,
            IsAntialias = true
        };

        EnsureMetrics();
    }

    public float FontSize { get; }
    public float PaddingX { get; } = 12f;
    public float PaddingY { get; } = 8f;
    public float CellWidth { get; private set; } = 7.8f;
    public float CellHeight { get; private set; } = 18f;

    public event Action<float, float>? MetricsMeasured;

    public (int Row, int Col) HitTestCell(float x, float y, int maxRows, int maxCols)
    {
        var cw = MathF.Max(1f, CellWidth);
        var ch = MathF.Max(1f, CellHeight);
        var col = Math.Clamp((int)MathF.Floor((x - PaddingX) / cw), 0, Math.Max(0, maxCols - 1));
        var row = Math.Clamp((int)MathF.Floor((y - PaddingY) / ch), 0, Math.Max(0, maxRows - 1));
        return (row, col);
    }

    public void EnsureMetrics()
    {
        if (_metricsValid)
        {
            return;
        }

        var measuredTen = _fontRegular.MeasureText("MMMMMMMMMM");
        var metrics = _fontRegular.Metrics;
        var ascent = -metrics.Ascent;
        var descent = metrics.Descent;
        var lineHeight = MathF.Max(ascent + descent, FontSize * 1.24f);

        var measuredW = measuredTen > 1f ? measuredTen / 10f : FontSize * 0.56f;
        var measuredH = MathF.Ceiling(lineHeight);
        var changed = MathF.Abs(measuredW - CellWidth) > 0.05f || MathF.Abs(measuredH - CellHeight) > 0.05f;

        CellWidth = measuredW;
        CellHeight = measuredH;
        _baselineOffset = (CellHeight - (ascent + descent)) * 0.5f + ascent;
        _metricsValid = true;

        if (changed)
        {
            MetricsMeasured?.Invoke(CellWidth, CellHeight);
        }
    }

    public void Draw(
        SKCanvas canvas,
        float width,
        float height,
        TerminalRenderSnapshot? snapshot,
        (int Row, int Col)? selectionStart,
        (int Row, int Col)? selectionEnd,
        IReadOnlyList<TerminalSearchMatch>? searchMatches = null,
        int activeSearchMatchIndex = -1,
        TerminalHyperlinkSpan? hoveredHyperlink = null)
    {
        if (_disposed)
        {
            return;
        }

        EnsureMetrics();

        var defaultBgRgb = TerminalColorPalette.DefaultBackgroundRgb;
        _fillPaint.IsAntialias = false;
        _fillPaint.Color = OpaqueColor(defaultBgRgb);
        canvas.DrawRect(0, 0, width, height, _fillPaint);

        if (snapshot is null || snapshot.Rows <= 0 || snapshot.Columns <= 0)
        {
            return;
        }

        var hasSelection = false;
        int selStartRow = 0, selStartCol = 0, selEndRow = 0, selEndCol = 0;
        if (selectionStart is { } a && selectionEnd is { } b)
        {
            var r0 = Math.Clamp(a.Row, 0, Math.Max(0, snapshot.Rows - 1));
            var c0 = Math.Clamp(a.Col, 0, Math.Max(0, snapshot.Columns - 1));
            var r1 = Math.Clamp(b.Row, 0, Math.Max(0, snapshot.Rows - 1));
            var c1 = Math.Clamp(b.Col, 0, Math.Max(0, snapshot.Columns - 1));

            if (r0 > r1 || (r0 == r1 && c0 > c1))
            {
                (r0, r1) = (r1, r0);
                (c0, c1) = (c1, c0);
            }

            hasSelection = true;
            selStartRow = r0;
            selStartCol = c0;
            selEndRow = r1;
            selEndCol = c1;
        }

        var cw = CellWidth;
        var ch = CellHeight;
        var cols = snapshot.Columns;
        var rows = snapshot.Rows;
        var cells = snapshot.Cells;
        var selectionColor = hasSelection ? new SKColor(TerminalColorPalette.SelectionArgb) : default;

        if (_runChars.Length < cols)
        {
            _runChars = new char[cols];
        }

        // Pass 1: Merged non-default cell background runs + drag selection overlay
        for (var r = 0; r < rows; r++)
        {
            var y = PaddingY + r * ch;
            var rowOffset = r * cols;
            var c = 0;
            while (c < cols)
            {
                var (_, bgRgb) = TerminalColorPalette.ResolveRgb(cells[rowOffset + c].Attributes);
                var startCol = c;
                c++;
                while (c < cols)
                {
                    var (_, nextBg) = TerminalColorPalette.ResolveRgb(cells[rowOffset + c].Attributes);
                    if (nextBg != bgRgb)
                    {
                        break;
                    }
                    c++;
                }

                if (bgRgb != defaultBgRgb)
                {
                    _fillPaint.Color = OpaqueColor(bgRgb);
                    var runW = (c - startCol) * cw;
                    canvas.DrawRect(PaddingX + startCol * cw, y, runW + 0.35f, ch + 0.35f, _fillPaint);
                }
            }

            if (hasSelection && r >= selStartRow && r <= selEndRow)
            {
                var sc0 = r == selStartRow ? selStartCol : 0;
                var sc1 = r == selEndRow ? selEndCol : cols - 1;
                if (sc1 >= sc0)
                {
                    _fillPaint.Color = selectionColor;
                    canvas.DrawRect(PaddingX + sc0 * cw, y, (sc1 - sc0 + 1) * cw, ch, _fillPaint);
                }
            }
        }

        // Pass 1b: Search match highlights across scrollback and live screen
        if (searchMatches is { Count: > 0 })
        {
            var firstVirtualRow = snapshot.IsAlternateScreen ? 0 : snapshot.ScrollbackCount - snapshot.ScrollOffset;
            var lastVirtualRow = firstVirtualRow + rows - 1;
            var normalMatchColor = new SKColor(0xF7, 0xC9, 0x48, 0x60);
            var activeMatchColor = new SKColor(0xFF, 0xA8, 0x26, 0xB8);

            for (var i = 0; i < searchMatches.Count; i++)
            {
                var match = searchMatches[i];
                if (match.VirtualRow < firstVirtualRow || match.VirtualRow > lastVirtualRow)
                {
                    continue;
                }

                var vr = match.VirtualRow - firstVirtualRow;
                var mx = PaddingX + match.StartCol * cw;
                var my = PaddingY + vr * ch;
                var mw = match.Length * cw;
                _fillPaint.Color = i == activeSearchMatchIndex ? activeMatchColor : normalMatchColor;
                canvas.DrawRect(mx, my, mw, ch, _fillPaint);
            }
        }

        // Pass 2: Glyphs (ASCII runs, vector Box Drawing / Block Elements / Braille, fallback Unicode) & decorations
        for (var r = 0; r < rows; r++)
        {
            var y = PaddingY + r * ch;
            var baselineY = y + _baselineOffset;
            var rowOffset = r * cols;
            var isHoveredRow = hoveredHyperlink is { } hl && hl.Row == r;
            var hlStart = isHoveredRow ? hoveredHyperlink!.Value.StartCol : -1;
            var hlEnd = isHoveredRow ? hoveredHyperlink!.Value.EndCol : -1;
            var c = 0;

            while (c < cols)
            {
                ref readonly var cell = ref cells[rowOffset + c];
                if (cell.Width == 0)
                {
                    c++;
                    continue;
                }

                var cp = cell.CodePoint;
                var attr = cell.Attributes;
                var (fgRgb, bgRgb) = TerminalColorPalette.ResolveRgb(attr);
                var isHoveredLink = isHoveredRow && c >= hlStart && c <= hlEnd;
                var ulStyle = isHoveredLink && attr.Underline == UnderlineStyle.None
                    ? UnderlineStyle.Straight
                    : attr.Underline;
                var hasUnderline = ulStyle != UnderlineStyle.None || (attr.Style & CellStyleFlags.Underline) != 0;
                if (hasUnderline && ulStyle == UnderlineStyle.None)
                {
                    ulStyle = UnderlineStyle.Straight;
                }
                var ulRgb = hasUnderline ? TerminalColorPalette.ResolveUnderlineRgb(attr, fgRgb) : fgRgb;
                var hasStrike = (attr.Style & CellStyleFlags.Strikethrough) != 0;

                // Group contiguous ASCII characters (0x21..0x7E) sharing foreground, font style & underline decoration
                if (IsFastAsciiDrawable(cp) && fgRgb != bgRgb)
                {
                    var startCol = c;
                    var fontStyleMask = attr.Style & (CellStyleFlags.Bold | CellStyleFlags.Italic);
                    var runLen = 0;
                    _runChars[runLen++] = (char)cp;
                    c++;

                    while (c < cols)
                    {
                        ref readonly var next = ref cells[rowOffset + c];
                        if (next.Width != 1)
                        {
                            break;
                        }

                        var nextCp = next.CodePoint;
                        if (nextCp != ' ' && !IsFastAsciiDrawable(nextCp))
                        {
                            break;
                        }

                        var (nextFg, nextBg) = TerminalColorPalette.ResolveRgb(next.Attributes);
                        var nextMask = next.Attributes.Style & (CellStyleFlags.Bold | CellStyleFlags.Italic);
                        var nextHovered = isHoveredRow && c >= hlStart && c <= hlEnd;
                        var nextUl = nextHovered && next.Attributes.Underline == UnderlineStyle.None
                            ? UnderlineStyle.Straight
                            : next.Attributes.Underline;
                        var nextHasUl = nextUl != UnderlineStyle.None || (next.Attributes.Style & CellStyleFlags.Underline) != 0;
                        if (nextHasUl && nextUl == UnderlineStyle.None)
                        {
                            nextUl = UnderlineStyle.Straight;
                        }
                        var nextUlRgb = nextHasUl ? TerminalColorPalette.ResolveUnderlineRgb(next.Attributes, nextFg) : nextFg;

                        if (nextFg != fgRgb
                            || nextMask != fontStyleMask
                            || nextUl != ulStyle
                            || nextUlRgb != ulRgb
                            || (next.Attributes.Style & CellStyleFlags.Strikethrough) != (hasStrike ? CellStyleFlags.Strikethrough : 0)
                            || nextFg == nextBg)
                        {
                            break;
                        }

                        _runChars[runLen++] = (char)nextCp;
                        c++;
                    }

                    if (!hasUnderline && !hasStrike)
                    {
                        while (runLen > 0 && _runChars[runLen - 1] == ' ')
                        {
                            runLen--;
                        }
                    }

                    if (runLen > 0)
                    {
                        var runText = new string(_runChars, 0, runLen);
                        var runX = PaddingX + startCol * cw;
                        var fgColor = OpaqueColor(fgRgb);
                        _textPaint.Color = fgColor;
                        canvas.DrawText(runText, runX, baselineY, SelectFont(attr.Style), _textPaint);

                        if (hasUnderline || hasStrike)
                        {
                            DrawTextDecorations(canvas, fgColor, OpaqueColor(ulRgb), runX, y, runLen * cw, ch, ulStyle, hasStrike);
                        }
                    }

                    continue;
                }

                var cellX = PaddingX + c * cw;
                var cellDrawW = cell.Width == 2 ? cw * 2f : cw;

                if (cp != ' ' && cp != 0 && fgRgb != bgRgb)
                {
                    var fgColor = OpaqueColor(fgRgb);
                    if (cp is >= 0x2800 and <= 0x28FF)
                    {
                        DrawBraille(canvas, fgColor, cp, cellX, y, cw, ch);
                    }
                    else if (cp is >= 0x2580 and <= 0x259F)
                    {
                        DrawBlockElement(canvas, fgColor, fgRgb, bgRgb, cp, cellX, y, cw, ch);
                    }
                    else if (cp is >= 0x2500 and <= 0x257F && TryDrawBoxDrawing(canvas, fgColor, cp, cellX, y, cw, ch))
                    {
                        // Pixel-aligned vector strokes
                    }
                    else
                    {
                        var glyph = cp <= 0xFFFF
                            ? ((char)cp).ToString()
                            : char.ConvertFromUtf32(cp);
                        var font = SelectFontForCodePoint(attr.Style, cp);
                        _textPaint.Color = fgColor;
                        canvas.DrawText(glyph, cellX, baselineY, font, _textPaint);
                    }

                    if (hasUnderline || hasStrike)
                    {
                        DrawTextDecorations(canvas, fgColor, OpaqueColor(ulRgb), cellX, y, cellDrawW, ch, ulStyle, hasStrike);
                    }
                }
                else if ((hasUnderline || hasStrike) && fgRgb != bgRgb)
                {
                    DrawTextDecorations(canvas, OpaqueColor(fgRgb), OpaqueColor(ulRgb), cellX, y, cellDrawW, ch, ulStyle, hasStrike);
                }

                c += Math.Max((byte)1, cell.Width);
            }
        }

        // Pass 3: Cursor shape (DECSCUSR)
        if (snapshot.CursorVisible && snapshot.CursorRow < rows && snapshot.CursorCol < cols)
        {
            var cx = PaddingX + snapshot.CursorCol * cw;
            var cy = PaddingY + snapshot.CursorRow * ch;
            var cursorRgb = TerminalColorPalette.CursorRgb;
            _fillPaint.IsAntialias = false;

            switch (snapshot.CursorStyle)
            {
                case CursorStyle.BlinkingBlock:
                case CursorStyle.SteadyBlock:
                {
                    var (cr, cg, cb) = TerminalColorPalette.UnpackRgb(cursorRgb);
                    _fillPaint.Color = new SKColor(cr, cg, cb, 0x70);
                    canvas.DrawRect(cx, cy + 1f, MathF.Max(2f, cw), MathF.Max(2f, ch - 2f), _fillPaint);
                    break;
                }
                case CursorStyle.BlinkingUnderline:
                case CursorStyle.SteadyUnderline:
                    _fillPaint.Color = OpaqueColor(cursorRgb);
                    canvas.DrawRect(cx, cy + ch - 3f, MathF.Max(2f, cw), 2.5f, _fillPaint);
                    break;
                default:
                    _fillPaint.Color = OpaqueColor(cursorRgb);
                    canvas.DrawRect(cx, cy + 1f, MathF.Max(2f, MathF.Ceiling(cw * 0.18f)), MathF.Max(2f, ch - 2f), _fillPaint);
                    break;
            }
        }

        // Pass 4: Scrollback thumb indicator on right edge
        if (!snapshot.IsAlternateScreen && snapshot.ScrollbackCount > 0)
        {
            var totalLines = snapshot.ScrollbackCount + rows;
            var trackHeight = MathF.Max(20f, height - 12f);
            var thumbHeight = MathF.Max(18f, trackHeight * rows / totalLines);
            var scrollFraction = 1f - (float)snapshot.ScrollOffset / snapshot.ScrollbackCount;
            var thumbY = 6f + (trackHeight - thumbHeight) * scrollFraction;

            _fillPaint.IsAntialias = true;
            _fillPaint.Color = snapshot.ScrollOffset > 0
                ? OpaqueColor(TerminalColorPalette.CursorRgb)
                : TerminalColorPalette.IsLightTheme
                    ? new SKColor(0, 0, 0, 55)
                    : new SKColor(255, 255, 255, 55);
            canvas.DrawRoundRect(width - 6f, thumbY, 4f, thumbHeight, 2f, 2f, _fillPaint);
        }
    }

    private SKFont SelectFont(CellStyleFlags style)
    {
        var bold = (style & CellStyleFlags.Bold) != 0;
        var italic = (style & CellStyleFlags.Italic) != 0;
        return (bold, italic) switch
        {
            (true, true) => _fontBoldItalic,
            (true, false) => _fontBold,
            (false, true) => _fontItalic,
            _ => _fontRegular
        };
    }

    private SKFont SelectFontForCodePoint(CellStyleFlags style, int cp)
    {
        var primary = SelectFont(style);
        if (primary.ContainsGlyph(cp))
        {
            return primary;
        }

        var styleMask = style & (CellStyleFlags.Bold | CellStyleFlags.Italic);
        var cacheKey = ((long)styleMask << 32) | (uint)cp;
        if (_fallbackFontCache.TryGetValue(cacheKey, out var cached))
        {
            return cached.Font ?? primary;
        }

        var fontStyle = styleMask switch
        {
            CellStyleFlags.Bold | CellStyleFlags.Italic => SKFontStyle.BoldItalic,
            CellStyleFlags.Bold => SKFontStyle.Bold,
            CellStyleFlags.Italic => SKFontStyle.Italic,
            _ => SKFontStyle.Normal
        };

        var matched = SKFontManager.Default.MatchCharacter(null, fontStyle, null, cp);
        SKFont? fallbackFont = null;
        if (matched is not null)
        {
            fallbackFont = new SKFont(matched, FontSize)
            {
                Subpixel = true,
                Edging = SKFontEdging.SubpixelAntialias
            };
        }

        if (_fallbackFontCache.Count >= 512)
        {
            foreach (var entry in _fallbackFontCache.Values)
            {
                entry.Font?.Dispose();
                entry.Typeface?.Dispose();
            }
            _fallbackFontCache.Clear();
        }

        _fallbackFontCache[cacheKey] = (fallbackFont, matched);
        return fallbackFont ?? primary;
    }

    private static string ResolveMonospaceFamily()
    {
        var manager = SKFontManager.Default;
        foreach (var candidate in MonospaceCandidates)
        {
            using var typeface = manager.MatchFamily(candidate);
            if (typeface is not null && !string.IsNullOrWhiteSpace(typeface.FamilyName))
            {
                return candidate;
            }
        }

        return SKTypeface.Default.FamilyName;
    }

    private SKFont CreateFontOrBundled(
        string assetUri,
        string fallbackFamily,
        SKFontStyleWeight weight,
        SKFontStyleSlant slant,
        float size)
    {
        try
        {
            var uri = new Uri(assetUri);
            if (AssetLoader.Exists(uri))
            {
                using var stream = AssetLoader.Open(uri);
                using var data = SKData.Create(stream);
                if (data is not null)
                {
                    var bundledTypeface = SKTypeface.FromData(data);
                    if (bundledTypeface is not null)
                    {
                        _ownedTypefaces.Add(bundledTypeface);
                        return new SKFont(bundledTypeface, size)
                        {
                            Subpixel = true,
                            Edging = SKFontEdging.SubpixelAntialias
                        };
                    }
                }
            }
        }
        catch
        {
            // Fall back to installed monospace font if bundled asset cannot be loaded.
        }

        return CreateFont(fallbackFamily, weight, slant, size);
    }

    private static SKFont CreateFont(string family, SKFontStyleWeight weight, SKFontStyleSlant slant, float size)
    {
        var typeface = SKTypeface.FromFamilyName(family, weight, SKFontStyleWidth.Normal, slant)
            ?? SKTypeface.Default;
        return new SKFont(typeface, size)
        {
            Subpixel = true,
            Edging = SKFontEdging.SubpixelAntialias
        };
    }

    private static SKColor OpaqueColor(uint rgb) => new(0xFF000000u | (rgb & 0x00FFFFFFu));

    private static bool IsFastAsciiDrawable(int cp) => cp is >= 0x21 and <= 0x7E;

    private void DrawTextDecorations(
        SKCanvas canvas,
        SKColor fgColor,
        SKColor ulColor,
        float x,
        float y,
        float w,
        float h,
        UnderlineStyle underlineStyle,
        bool strikethrough)
    {
        if (underlineStyle != UnderlineStyle.None)
        {
            _strokePaint.Color = ulColor;
            _strokePaint.StrokeWidth = 1f;
            var uy = y + h - 2f;

            switch (underlineStyle)
            {
                case UnderlineStyle.Double:
                    canvas.DrawLine(x, uy - 1.5f, x + w, uy - 1.5f, _strokePaint);
                    canvas.DrawLine(x, uy + 0.5f, x + w, uy + 0.5f, _strokePaint);
                    break;

                case UnderlineStyle.Curly:
                {
                    _curlPath.Reset();
                    const float step = 4f;
                    const float amp = 1.6f;
                    var cy = uy - 0.5f;
                    _curlPath.MoveTo(x, cy);
                    var cx = x;
                    var up = true;
                    while (cx < x + w)
                    {
                        var nextX = MathF.Min(cx + step, x + w);
                        var midX = (cx + nextX) * 0.5f;
                        _curlPath.QuadTo(midX, up ? cy - amp : cy + amp, nextX, cy);
                        cx = nextX;
                        up = !up;
                    }
                    canvas.DrawPath(_curlPath, _strokePaint);
                    break;
                }

                case UnderlineStyle.Dotted:
                    _strokePaint.PathEffect = _dottedEffect;
                    canvas.DrawLine(x, uy, x + w, uy, _strokePaint);
                    _strokePaint.PathEffect = null;
                    break;

                case UnderlineStyle.Dashed:
                    _strokePaint.PathEffect = _dashedEffect;
                    canvas.DrawLine(x, uy, x + w, uy, _strokePaint);
                    _strokePaint.PathEffect = null;
                    break;

                default:
                    canvas.DrawLine(x, uy, x + w, uy, _strokePaint);
                    break;
            }
        }

        if (strikethrough)
        {
            _strokePaint.Color = fgColor;
            _strokePaint.StrokeWidth = 1f;
            _strokePaint.PathEffect = null;
            var sy = y + h * 0.52f;
            canvas.DrawLine(x, sy, x + w, sy, _strokePaint);
        }
    }

    private void DrawBraille(SKCanvas canvas, SKColor color, int cp, float x, float y, float w, float h)
    {
        var mask = cp - 0x2800;
        if (mask == 0)
        {
            return;
        }

        _fillPaint.IsAntialias = true;
        _fillPaint.Color = color;
        var dotRadius = MathF.Max(0.95f, MathF.Min(w * 0.14f, h * 0.08f));
        var xLeft = x + w * 0.28f;
        var xRight = x + w * 0.72f;

        ReadOnlySpan<int> leftBits = [0x01, 0x02, 0x04, 0x40];
        ReadOnlySpan<int> rightBits = [0x08, 0x10, 0x20, 0x80];

        for (var r = 0; r < 4; r++)
        {
            var cy = y + h * (0.14f + r * 0.24f);
            if ((mask & leftBits[r]) != 0)
            {
                canvas.DrawCircle(xLeft, cy, dotRadius, _fillPaint);
            }

            if ((mask & rightBits[r]) != 0)
            {
                canvas.DrawCircle(xRight, cy, dotRadius, _fillPaint);
            }
        }
    }

    private void DrawBlockElement(
        SKCanvas canvas,
        SKColor fgColor,
        uint fgRgb,
        uint bgRgb,
        int cp,
        float x,
        float y,
        float w,
        float h)
    {
        _fillPaint.IsAntialias = false;
        _fillPaint.Color = fgColor;

        switch (cp)
        {
            case 0x2580: // ▀ upper half
                canvas.DrawRect(x, y, w + 0.25f, h * 0.5f, _fillPaint);
                return;

            case >= 0x2581 and <= 0x2588: // ▁▂▃▄▅▆▇█ lower 1/8 .. 8/8
            {
                var frac = (cp - 0x2580) / 8f;
                var bh = h * frac;
                canvas.DrawRect(x, y + h - bh, w + 0.25f, bh + 0.25f, _fillPaint);
                return;
            }

            case >= 0x2589 and <= 0x258F: // ▉▊▋▌▍▎▏ left 7/8 .. 1/8
            {
                var frac = (0x2590 - cp) / 8f;
                canvas.DrawRect(x, y, w * frac, h + 0.25f, _fillPaint);
                return;
            }

            case 0x2590: // ▐ right half
                canvas.DrawRect(x + w * 0.5f, y, w * 0.5f + 0.25f, h + 0.25f, _fillPaint);
                return;

            case 0x2591: // ░ light shade 25%
                _fillPaint.Color = OpaqueColor(TerminalColorPalette.BlendRgb(fgRgb, bgRgb, 0.25f));
                canvas.DrawRect(x, y, w + 0.25f, h + 0.25f, _fillPaint);
                return;

            case 0x2592: // ▒ medium shade 50%
                _fillPaint.Color = OpaqueColor(TerminalColorPalette.BlendRgb(fgRgb, bgRgb, 0.50f));
                canvas.DrawRect(x, y, w + 0.25f, h + 0.25f, _fillPaint);
                return;

            case 0x2593: // ▓ dark shade 75%
                _fillPaint.Color = OpaqueColor(TerminalColorPalette.BlendRgb(fgRgb, bgRgb, 0.75f));
                canvas.DrawRect(x, y, w + 0.25f, h + 0.25f, _fillPaint);
                return;

            case 0x2594: // ▔ upper 1/8
                canvas.DrawRect(x, y, w + 0.25f, h / 8f, _fillPaint);
                return;

            case 0x2595: // ▕ right 1/8
                canvas.DrawRect(x + w * 0.875f, y, w * 0.125f + 0.25f, h + 0.25f, _fillPaint);
                return;
        }

        var quadMask = cp switch
        {
            0x2596 => 0b0100,
            0x2597 => 0b1000,
            0x2598 => 0b0001,
            0x2599 => 0b1101,
            0x259A => 0b1001,
            0x259B => 0b0111,
            0x259C => 0b1011,
            0x259D => 0b0010,
            0x259E => 0b0110,
            0x259F => 0b1110,
            _ => 0
        };

        var hw = w * 0.5f;
        var hh = h * 0.5f;
        if ((quadMask & 0b0001) != 0) canvas.DrawRect(x, y, hw, hh, _fillPaint);
        if ((quadMask & 0b0010) != 0) canvas.DrawRect(x + hw, y, hw + 0.25f, hh, _fillPaint);
        if ((quadMask & 0b0100) != 0) canvas.DrawRect(x, y + hh, hw, hh + 0.25f, _fillPaint);
        if ((quadMask & 0b1000) != 0) canvas.DrawRect(x + hw, y + hh, hw + 0.25f, hh + 0.25f, _fillPaint);
    }

    private bool TryDrawBoxDrawing(
        SKCanvas canvas,
        SKColor color,
        int cp,
        float x,
        float y,
        float w,
        float h)
    {
        var cx = x + w * 0.5f;
        var cy = y + h * 0.5f;
        var rx = x + w;
        var by = y + h;
        var lightStroke = MathF.Max(1.0f, MathF.Round(w * 0.13f));
        var heavyStroke = MathF.Max(2.0f, lightStroke * 2.0f);

        _strokePaint.Color = color;

        if (cp is >= 0x256D and <= 0x2570)
        {
            var r = MathF.Min(w, h) * 0.44f;
            _cornerPath.Reset();
            switch (cp)
            {
                case 0x256D: // ╭
                    _cornerPath.MoveTo(rx, cy);
                    _cornerPath.LineTo(cx + r, cy);
                    _cornerPath.QuadTo(cx, cy, cx, cy + r);
                    _cornerPath.LineTo(cx, by);
                    break;
                case 0x256E: // ╮
                    _cornerPath.MoveTo(x, cy);
                    _cornerPath.LineTo(cx - r, cy);
                    _cornerPath.QuadTo(cx, cy, cx, cy + r);
                    _cornerPath.LineTo(cx, by);
                    break;
                case 0x256F: // ╯
                    _cornerPath.MoveTo(x, cy);
                    _cornerPath.LineTo(cx - r, cy);
                    _cornerPath.QuadTo(cx, cy, cx, cy - r);
                    _cornerPath.LineTo(cx, y);
                    break;
                case 0x2570: // ╰
                    _cornerPath.MoveTo(rx, cy);
                    _cornerPath.LineTo(cx + r, cy);
                    _cornerPath.QuadTo(cx, cy, cx, cy - r);
                    _cornerPath.LineTo(cx, y);
                    break;
            }

            _strokePaint.StrokeWidth = lightStroke;
            canvas.DrawPath(_cornerPath, _strokePaint);
            return true;
        }

        if (cp is 0x2571 or 0x2572 or 0x2573)
        {
            _strokePaint.StrokeWidth = lightStroke;
            if (cp is 0x2571 or 0x2573)
            {
                canvas.DrawLine(rx, y, x, by, _strokePaint);
            }
            if (cp is 0x2572 or 0x2573)
            {
                canvas.DrawLine(x, y, rx, by, _strokePaint);
            }
            return true;
        }

        var (left, right, up, down) = GetBoxArms(cp);
        if (left == 0 && right == 0 && up == 0 && down == 0)
        {
            return false;
        }

        var dGap = MathF.Max(1.4f, MathF.Round(w * 0.16f));

        void DrawHoriz(byte kind, float x1, float x2)
        {
            if (kind == 0) return;
            if (kind == 3)
            {
                _strokePaint.StrokeWidth = lightStroke;
                canvas.DrawLine(x1, cy - dGap, x2, cy - dGap, _strokePaint);
                canvas.DrawLine(x1, cy + dGap, x2, cy + dGap, _strokePaint);
            }
            else
            {
                _strokePaint.StrokeWidth = kind == 2 ? heavyStroke : lightStroke;
                canvas.DrawLine(x1, cy, x2, cy, _strokePaint);
            }
        }

        void DrawVert(byte kind, float y1, float y2)
        {
            if (kind == 0) return;
            if (kind == 3)
            {
                _strokePaint.StrokeWidth = lightStroke;
                canvas.DrawLine(cx - dGap, y1, cx - dGap, y2, _strokePaint);
                canvas.DrawLine(cx + dGap, y1, cx + dGap, y2, _strokePaint);
            }
            else
            {
                _strokePaint.StrokeWidth = kind == 2 ? heavyStroke : lightStroke;
                canvas.DrawLine(cx, y1, cx, y2, _strokePaint);
            }
        }

        if (left == right && left != 0)
        {
            DrawHoriz(left, x, rx);
        }
        else
        {
            var leftEnd = up == 3 || down == 3 ? cx + (left == 3 ? dGap : 0f) : cx + (up != 0 || down != 0 ? lightStroke * 0.5f : 0f);
            var rightStart = up == 3 || down == 3 ? cx - (right == 3 ? dGap : 0f) : cx - (up != 0 || down != 0 ? lightStroke * 0.5f : 0f);
            DrawHoriz(left, x, leftEnd);
            DrawHoriz(right, rightStart, rx);
        }

        if (up == down && up != 0)
        {
            DrawVert(up, y, by);
        }
        else
        {
            var upEnd = left == 3 || right == 3 ? cy + (up == 3 ? dGap : 0f) : cy + (left != 0 || right != 0 ? lightStroke * 0.5f : 0f);
            var downStart = left == 3 || right == 3 ? cy - (down == 3 ? dGap : 0f) : cy - (left != 0 || right != 0 ? lightStroke * 0.5f : 0f);
            DrawVert(up, y, upEnd);
            DrawVert(down, downStart, by);
        }

        return true;
    }

    private static (byte Left, byte Right, byte Up, byte Down) GetBoxArms(int cp) => cp switch
    {
        0x2500 or 0x2504 or 0x2508 or 0x254C => (1, 1, 0, 0),
        0x2501 or 0x2505 or 0x2509 or 0x254D => (2, 2, 0, 0),
        0x2502 or 0x2506 or 0x250A or 0x254E => (0, 0, 1, 1),
        0x2503 or 0x2507 or 0x250B or 0x254F => (0, 0, 2, 2),

        0x250C => (0, 1, 0, 1),
        0x250D => (0, 2, 0, 1),
        0x250E => (0, 1, 0, 2),
        0x250F => (0, 2, 0, 2),
        0x2510 => (1, 0, 0, 1),
        0x2511 => (2, 0, 0, 1),
        0x2512 => (1, 0, 0, 2),
        0x2513 => (2, 0, 0, 2),
        0x2514 => (0, 1, 1, 0),
        0x2515 => (0, 2, 1, 0),
        0x2516 => (0, 1, 2, 0),
        0x2517 => (0, 2, 2, 0),
        0x2518 => (1, 0, 1, 0),
        0x2519 => (2, 0, 1, 0),
        0x251A => (1, 0, 2, 0),
        0x251B => (2, 0, 2, 0),

        0x251C => (0, 1, 1, 1),
        0x251D => (0, 2, 1, 1),
        0x251E => (0, 1, 2, 1),
        0x251F => (0, 1, 1, 2),
        0x2520 => (0, 1, 2, 2),
        0x2521 => (0, 2, 2, 1),
        0x2522 => (0, 2, 1, 2),
        0x2523 => (0, 2, 2, 2),
        0x2524 => (1, 0, 1, 1),
        0x2525 => (2, 0, 1, 1),
        0x2526 => (1, 0, 2, 1),
        0x2527 => (1, 0, 1, 2),
        0x2528 => (1, 0, 2, 2),
        0x2529 => (2, 0, 2, 1),
        0x252A => (2, 0, 1, 2),
        0x252B => (2, 0, 2, 2),
        0x252C => (1, 1, 0, 1),
        0x252D => (2, 1, 0, 1),
        0x252E => (1, 2, 0, 1),
        0x252F => (2, 2, 0, 1),
        0x2530 => (1, 1, 0, 2),
        0x2531 => (2, 1, 0, 2),
        0x2532 => (1, 2, 0, 2),
        0x2533 => (2, 2, 0, 2),
        0x2534 => (1, 1, 1, 0),
        0x2535 => (2, 1, 1, 0),
        0x2536 => (1, 2, 1, 0),
        0x2537 => (2, 2, 1, 0),
        0x2538 => (1, 1, 2, 0),
        0x2539 => (2, 1, 2, 0),
        0x253A => (1, 2, 2, 0),
        0x253B => (2, 2, 2, 0),

        0x253C => (1, 1, 1, 1),
        0x253D => (2, 1, 1, 1),
        0x253E => (1, 2, 1, 1),
        0x253F => (2, 2, 1, 1),
        0x2540 => (1, 1, 2, 1),
        0x2541 => (1, 1, 1, 2),
        0x2542 => (1, 1, 2, 2),
        0x254B => (2, 2, 2, 2),

        0x2550 => (3, 3, 0, 0),
        0x2551 => (0, 0, 3, 3),
        0x2552 => (0, 3, 0, 1),
        0x2553 => (0, 1, 0, 3),
        0x2554 => (0, 3, 0, 3),
        0x2555 => (3, 0, 0, 1),
        0x2556 => (1, 0, 0, 3),
        0x2557 => (3, 0, 0, 3),
        0x2558 => (0, 3, 1, 0),
        0x2559 => (0, 1, 3, 0),
        0x255A => (0, 3, 3, 0),
        0x255B => (3, 0, 1, 0),
        0x255C => (1, 0, 3, 0),
        0x255D => (3, 0, 3, 0),
        0x255E => (0, 3, 1, 1),
        0x255F => (0, 1, 3, 3),
        0x2560 => (0, 3, 3, 3),
        0x2561 => (3, 0, 1, 1),
        0x2562 => (1, 0, 3, 3),
        0x2563 => (3, 0, 3, 3),
        0x2564 => (3, 3, 0, 1),
        0x2565 => (1, 1, 0, 3),
        0x2566 => (3, 3, 0, 3),
        0x2567 => (3, 3, 1, 0),
        0x2568 => (1, 1, 3, 0),
        0x2569 => (3, 3, 3, 0),
        0x256A => (3, 3, 1, 1),
        0x256B => (1, 1, 3, 3),
        0x256C => (3, 3, 3, 3),

        0x2574 => (1, 0, 0, 0),
        0x2575 => (0, 0, 1, 0),
        0x2576 => (0, 1, 0, 0),
        0x2577 => (0, 0, 0, 1),
        0x2578 => (2, 0, 0, 0),
        0x2579 => (0, 0, 2, 0),
        0x257A => (0, 2, 0, 0),
        0x257B => (0, 0, 0, 2),
        0x257C => (1, 2, 0, 0),
        0x257D => (0, 0, 1, 2),
        0x257E => (2, 1, 0, 0),
        0x257F => (0, 0, 2, 1),
        _ => (0, 0, 0, 0)
    };

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _fontRegular.Dispose();
        _fontBold.Dispose();
        _fontItalic.Dispose();
        _fontBoldItalic.Dispose();
        _fillPaint.Dispose();
        _strokePaint.Dispose();
        _textPaint.Dispose();
        _cornerPath.Dispose();
        _curlPath.Dispose();
        _dottedEffect.Dispose();
        _dashedEffect.Dispose();
        foreach (var entry in _fallbackFontCache.Values)
        {
            entry.Font?.Dispose();
            entry.Typeface?.Dispose();
        }
        _fallbackFontCache.Clear();
        foreach (var tf in _ownedTypefaces)
        {
            tf.Dispose();
        }
        _ownedTypefaces.Clear();
    }
}
