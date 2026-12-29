using System.Globalization;
using System.Text;

namespace SimpleSSH.Core.Terminal;

/// <summary>
/// Thread-safe immutable snapshot of the visible terminal grid for hardware-accelerated rendering.
/// </summary>
public sealed record TerminalRenderSnapshot(
    int Columns,
    int Rows,
    TerminalCell[] Cells,
    int CursorRow,
    int CursorCol,
    bool CursorVisible,
    bool IsAlternateScreen,
    int ScrollbackCount,
    int ScrollOffset,
    CursorStyle CursorStyle = CursorStyle.Default);

public sealed record TerminalPromptContext(
    bool IsAlternateScreen,
    int CursorRow,
    int CursorCol,
    string CurrentRowText,
    string[] PreviousNonEmptyRows);

/// <summary>
/// Stateful VT100 / xterm-256color / 24-bit TrueColor terminal emulator with scrollback and alternate screen support.
/// </summary>
public sealed class TerminalBuffer
{
    public const int MaxScrollbackLines = 2000;

    private static readonly TerminalPromptContext AltScreenPromptContext = new(true, 0, 0, string.Empty, []);

    private readonly Lock _sync = new();
    private readonly TerminalCell[]?[] _scrollbackRing = new TerminalCell[MaxScrollbackLines][];
    private int _scrollbackHead;
    private int _scrollbackCount;

    // Small per-buffer scratch array used under _sync to recycle scrolled-off or evicted rows without allocating.
    private readonly TerminalCell[]?[] _recycledRowScratch = new TerminalCell[64][];

    private TerminalCell[][] _mainScreen;
    private TerminalCell[][] _altScreen;
    private bool _inAltScreen;

    private int _columns = 120;
    private int _rows = 30;
    private int _cursorRow;
    private int _cursorCol;
    private bool _pendingWrap;

    private int _scrollTop;
    private int _scrollBottom = 29;

    private CellAttributes _currentAttr = CellAttributes.Default;

    // Saved cursor state for main and alternate screens (ESC 7/8, CSI s/u, ?1048)
    private int _savedMainRow;
    private int _savedMainCol;
    private CellAttributes _savedMainAttr = CellAttributes.Default;
    private int _savedAltRow;
    private int _savedAltCol;
    private CellAttributes _savedAltAttr = CellAttributes.Default;

    // Terminal modes
    private TerminalFeatureOptions _options = TerminalFeatureOptions.Default;
    private bool _cursorVisible = true;
    private CursorStyle _cursorStyle = CursorStyle.Default;
    private bool _autoWrap = true;
    private bool _originMode;
    private bool _applicationCursorKeys;
    private bool _bracketedPasteMode;
    private bool _focusReporting;
    private bool _synchronizedOutput;
    private long _synchronizedOutputStartedTick;
    private const long SynchronizedOutputTimeoutMs = 200;
    private bool _mouse1000;
    private bool _mouse1002;
    private bool _mouse1003;
    private bool _sgrMouseMode;

    // Pixel metrics for window size queries (CSI 14t / 16t / 18t)
    private int _viewportWidthPx;
    private int _viewportHeightPx;
    private int _cellWidthPx = 8;
    private int _cellHeightPx = 16;

    // Kitty keyboard protocol stacks (separate for main and alt screens)
    private const int MaxKittyStackDepth = 16;
    private readonly List<int> _mainKittyStack = [];
    private readonly List<int> _altKittyStack = [];
    private int _mainKittyFlags;
    private int _altKittyFlags;

    // OSC 8 hyperlink intern table
    private const int MaxHyperlinkCount = 4096;
    private const int DefaultOscMaxLength = 4096;
    private const int Osc52MaxLength = 4 * 1024 * 1024;
    private readonly Dictionary<string, ushort> _hyperlinkToId = new(StringComparer.Ordinal);
    private readonly List<string> _idToHyperlink = [string.Empty];
    private ushort _currentHyperlinkId;

    // GL/GR DEC line-drawing character sets
    private char _g0Charset = 'B';
    private char _g1Charset = 'B';
    private bool _useG1;

    // Parser state machine
    private enum ParseState
    {
        Ground,
        Escape,
        EscapeIntermediate,
        CsiEntry,
        OscString,
        DcsString
    }

    private struct PendingEvents
    {
        public List<string>? Responses;
        public List<(string Selection, string Text)>? ClipboardWrites;
        public List<string>? ClipboardReads;
        public List<string>? Titles;
        public List<TerminalProgressInfo>? ProgressUpdates;
        public List<(string Title, string Body)>? Notifications;
        public bool Bell;
        public bool SyncOutputEnded;
    }

    private ParseState _state = ParseState.Ground;
    private readonly char[] _csiBuffer = new char[512];
    private int _csiLength;
    private readonly StringBuilder _seqBuffer = new(256);
    private char _escapeIntermediate;
    private bool _stringSawEsc;
    private char? _pendingHighSurrogate;
    private int _lastGraphicCodePoint = ' ';

    public event Action<string>? ResponseGenerated;
    public event Action<string, string>? ClipboardWriteRequested;
    public event Action<string>? ClipboardReadRequested;
    public event Action<string>? TitleChanged;
    public event Action? BellTriggered;
    public event Action<TerminalProgressInfo>? ProgressChanged;
    public event Action<string, string>? NotificationReceived;
    public event Action? SynchronizedOutputEnded;

    public TerminalBuffer()
    {
        _mainScreen = AllocateGrid(_rows, _columns);
        _altScreen = AllocateGrid(_rows, _columns);
    }

    public void UpdateOptions(TerminalFeatureOptions options)
    {
        lock (_sync)
        {
            _options = options ?? TerminalFeatureOptions.Default;
            if (!_options.EnableSynchronizedOutput)
            {
                _synchronizedOutput = false;
            }
            if (!_options.EnableHyperlinks)
            {
                _currentHyperlinkId = 0;
            }
        }
    }

    public void SetPixelMetrics(int viewportWidthPx, int viewportHeightPx, int cellWidthPx, int cellHeightPx)
    {
        lock (_sync)
        {
            _viewportWidthPx = Math.Max(0, viewportWidthPx);
            _viewportHeightPx = Math.Max(0, viewportHeightPx);
            _cellWidthPx = Math.Max(1, cellWidthPx);
            _cellHeightPx = Math.Max(1, cellHeightPx);
        }
    }

    public CursorStyle CursorStyle
    {
        get { lock (_sync) return _cursorStyle; }
    }

    public bool FocusReportingEnabled
    {
        get { lock (_sync) return _options.EnableFocusReporting && _focusReporting; }
    }

    public bool IsSynchronizedOutputActive
    {
        get
        {
            lock (_sync)
            {
                if (!_synchronizedOutput || !_options.EnableSynchronizedOutput)
                {
                    return false;
                }

                if (Environment.TickCount64 - _synchronizedOutputStartedTick >= SynchronizedOutputTimeoutMs)
                {
                    _synchronizedOutput = false;
                    return false;
                }

                return true;
            }
        }
    }

    public int KittyKeyboardFlags
    {
        get
        {
            lock (_sync)
            {
                if (!_options.EnableKittyKeyboard)
                {
                    return 0;
                }
                return _inAltScreen ? _altKittyFlags : _mainKittyFlags;
            }
        }
    }

    public bool IsAlternateScreen
    {
        get { lock (_sync) return _inAltScreen; }
    }

    public bool ApplicationCursorKeys
    {
        get { lock (_sync) return _applicationCursorKeys; }
    }

    public bool BracketedPasteMode
    {
        get { lock (_sync) return _bracketedPasteMode; }
    }

    public int MouseTrackingMode
    {
        get { lock (_sync) return _mouse1003 ? 1003 : _mouse1002 ? 1002 : _mouse1000 ? 1000 : 0; }
    }

    public bool SgrMouseMode
    {
        get { lock (_sync) return _sgrMouseMode; }
    }

    public int Columns
    {
        get { lock (_sync) return _columns; }
    }

    public int Rows
    {
        get { lock (_sync) return _rows; }
    }

    public int ScrollbackCount
    {
        get { lock (_sync) return _inAltScreen ? 0 : _scrollbackCount; }
    }

    public void Resize(int columns, int rows)
    {
        lock (_sync)
        {
            var newCols = Math.Clamp(columns, 1, 500);
            var newRows = Math.Clamp(rows, 1, 200);
            if (newCols == _columns && newRows == _rows)
            {
                return;
            }

            _mainScreen = ResizeGrid(_mainScreen, _columns, _rows, newCols, newRows, isMainScreen: true);
            _altScreen = ResizeGrid(_altScreen, _columns, _rows, newCols, newRows, isMainScreen: false);

            _columns = newCols;
            _rows = newRows;
            _scrollTop = 0;
            _scrollBottom = _rows - 1;
            _cursorRow = Math.Clamp(_cursorRow, 0, _rows - 1);
            _cursorCol = Math.Clamp(_cursorCol, 0, _columns - 1);
            _savedMainRow = Math.Clamp(_savedMainRow, 0, _rows - 1);
            _savedMainCol = Math.Clamp(_savedMainCol, 0, _columns - 1);
            _savedAltRow = Math.Clamp(_savedAltRow, 0, _rows - 1);
            _savedAltCol = Math.Clamp(_savedAltCol, 0, _columns - 1);
            _pendingWrap = false;
        }
    }

    public void Clear()
    {
        lock (_sync)
        {
            ResetInternalState();
        }
    }

    public void AppendLine(string line)
    {
        var normalized = line.Replace("\r\n", "\n").Replace("\n", "\r\n");
        Append(normalized + "\r\n");
    }

    public void Append(string chunk)
    {
        if (!string.IsNullOrEmpty(chunk))
        {
            Append(chunk.AsSpan());
        }
    }

    /// <summary>
    /// Decodes and applies a span of terminal characters directly without intermediate string allocations.
    /// </summary>
    public void Append(ReadOnlySpan<char> chunk)
    {
        if (chunk.IsEmpty)
        {
            return;
        }

        PendingEvents pending = default;

        lock (_sync)
        {
            var i = 0;
            if (_pendingHighSurrogate is char high)
            {
                _pendingHighSurrogate = null;
                if (char.IsLowSurrogate(chunk[0]))
                {
                    var cp = char.ConvertToUtf32(high, chunk[0]);
                    ProcessCodePoint(cp, ref pending);
                    i = 1;
                }
            }

            while (i < chunk.Length)
            {
                var c = chunk[i];
                if (char.IsHighSurrogate(c))
                {
                    if (i + 1 < chunk.Length && char.IsLowSurrogate(chunk[i + 1]))
                    {
                        var cp = char.ConvertToUtf32(c, chunk[i + 1]);
                        ProcessCodePoint(cp, ref pending);
                        i += 2;
                        continue;
                    }

                    if (i == chunk.Length - 1)
                    {
                        _pendingHighSurrogate = c;
                        break;
                    }
                }

                ProcessCodePoint(c, ref pending);
                i++;
            }
        }

        if (pending.Responses is { Count: > 0 } && ResponseGenerated is { } respHandler)
        {
            foreach (var resp in pending.Responses)
            {
                respHandler.Invoke(resp);
            }
        }

        if (pending.ClipboardWrites is { Count: > 0 } && ClipboardWriteRequested is { } clipWriteHandler)
        {
            foreach (var (sel, text) in pending.ClipboardWrites)
            {
                clipWriteHandler.Invoke(sel, text);
            }
        }

        if (pending.ClipboardReads is { Count: > 0 } && ClipboardReadRequested is { } clipReadHandler)
        {
            foreach (var sel in pending.ClipboardReads)
            {
                clipReadHandler.Invoke(sel);
            }
        }

        if (pending.Titles is { Count: > 0 } && TitleChanged is { } titleHandler)
        {
            foreach (var title in pending.Titles)
            {
                titleHandler.Invoke(title);
            }
        }

        if (pending.ProgressUpdates is { Count: > 0 } && ProgressChanged is { } progressHandler)
        {
            foreach (var info in pending.ProgressUpdates)
            {
                progressHandler.Invoke(info);
            }
        }

        if (pending.Notifications is { Count: > 0 } && NotificationReceived is { } notifyHandler)
        {
            foreach (var (title, body) in pending.Notifications)
            {
                notifyHandler.Invoke(title, body);
            }
        }

        if (pending.Bell)
        {
            BellTriggered?.Invoke();
        }

        if (pending.SyncOutputEnded)
        {
            SynchronizedOutputEnded?.Invoke();
        }
    }

    public TerminalRenderSnapshot CaptureRenderSnapshot(int requestedScrollOffset)
    {
        lock (_sync)
        {
            var maxScroll = _inAltScreen ? 0 : _scrollbackCount;
            var effectiveOffset = Math.Clamp(requestedScrollOffset, 0, maxScroll);
            var grid = ActiveScreen;
            var flat = new TerminalCell[_rows * _columns];

            if (effectiveOffset == 0 || _inAltScreen)
            {
                for (var r = 0; r < _rows; r++)
                {
                    Array.Copy(grid[r], 0, flat, r * _columns, _columns);
                }
            }
            else
            {
                // Visual row 0 begins at (_scrollbackCount - effectiveOffset) inside virtual history
                var firstVirtualRow = _scrollbackCount - effectiveOffset;
                for (var r = 0; r < _rows; r++)
                {
                    var virtualIdx = firstVirtualRow + r;
                    var destOffset = r * _columns;
                    if (virtualIdx < _scrollbackCount)
                    {
                        var histRow = GetScrollbackRow(virtualIdx);
                        var copyLen = Math.Min(histRow.Length, _columns);
                        Array.Copy(histRow, 0, flat, destOffset, copyLen);
                        if (copyLen < _columns)
                        {
                            Array.Fill(flat, TerminalCell.Empty, destOffset + copyLen, _columns - copyLen);
                        }
                    }
                    else
                    {
                        var screenRow = virtualIdx - _scrollbackCount;
                        if (screenRow < _rows)
                        {
                            Array.Copy(grid[screenRow], 0, flat, destOffset, _columns);
                        }
                    }
                }
            }

            var cursorVisible = _cursorVisible && effectiveOffset == 0;
            return new TerminalRenderSnapshot(
                _columns,
                _rows,
                flat,
                _cursorRow,
                _cursorCol,
                cursorVisible,
                _inAltScreen,
                maxScroll,
                effectiveOffset,
                _cursorStyle);
        }
    }

    public TerminalPromptContext CapturePromptContext()
    {
        lock (_sync)
        {
            if (_inAltScreen)
            {
                return AltScreenPromptContext;
            }

            var grid = ActiveScreen;
            var sb = new StringBuilder(128);
            var rowIdx = Math.Clamp(_cursorRow, 0, _rows - 1);
            AppendRowText(sb, grid[rowIdx], _columns);
            var currentRowText = sb.ToString();

            var prev = new List<string>(3);
            for (var r = rowIdx - 1; r >= 0 && prev.Count < 3; r--)
            {
                sb.Clear();
                AppendRowText(sb, grid[r], _columns);
                var line = sb.ToString().Trim();
                if (!string.IsNullOrEmpty(line))
                {
                    prev.Add(line);
                }
            }

            for (var h = _scrollbackCount - 1; h >= 0 && prev.Count < 3; h--)
            {
                sb.Clear();
                var histRow = GetScrollbackRow(h);
                AppendRowText(sb, histRow, histRow.Length);
                var line = sb.ToString().Trim();
                if (!string.IsNullOrEmpty(line))
                {
                    prev.Add(line);
                }
            }

            return new TerminalPromptContext(false, _cursorRow, _cursorCol, currentRowText, [.. prev]);
        }
    }

    public string GetPlainText()
    {
        lock (_sync)
        {
            var sb = new StringBuilder();
            var grid = ActiveScreen;

            if (!_inAltScreen)
            {
                for (var h = 0; h < _scrollbackCount; h++)
                {
                    var row = GetScrollbackRow(h);
                    AppendRowText(sb, row, row.Length);
                    sb.AppendLine();
                }
            }

            var lastNonEmpty = -1;
            for (var r = _rows - 1; r >= 0; r--)
            {
                if (!IsRowBlank(grid[r]))
                {
                    lastNonEmpty = r;
                    break;
                }
            }

            for (var r = 0; r <= lastNonEmpty; r++)
            {
                AppendRowText(sb, grid[r], _columns);
                if (r < lastNonEmpty)
                {
                    sb.AppendLine();
                }
            }

            return sb.ToString();
        }
    }

    /// <summary>
    /// Extracts plain text across an inclusive viewport selection range given the currently displayed scroll offset.
    /// </summary>
    public string GetSelectedText(int startRow, int startCol, int endRow, int endCol, int scrollOffset)
    {
        var snapshot = CaptureRenderSnapshot(scrollOffset);
        var cols = snapshot.Columns;
        var rows = snapshot.Rows;

        var r0 = Math.Clamp(startRow, 0, rows - 1);
        var c0 = Math.Clamp(startCol, 0, cols - 1);
        var r1 = Math.Clamp(endRow, 0, rows - 1);
        var c1 = Math.Clamp(endCol, 0, cols - 1);

        if (r0 > r1 || (r0 == r1 && c0 > c1))
        {
            (r0, r1) = (r1, r0);
            (c0, c1) = (c1, c0);
        }

        var sb = new StringBuilder();
        for (var r = r0; r <= r1; r++)
        {
            var colStart = r == r0 ? c0 : 0;
            var colEnd = r == r1 ? c1 : cols - 1;

            var lineBuilder = new StringBuilder(colEnd - colStart + 1);
            for (var c = colStart; c <= colEnd; c++)
            {
                var cell = snapshot.Cells[r * cols + c];
                if (cell.Width == 0)
                {
                    continue;
                }

                AppendCodePoint(lineBuilder, cell.CodePoint);
            }

            // Trim trailing spaces inside each selected line unless selecting to middle of filled text
            var trimmed = lineBuilder.ToString().TrimEnd(' ');
            sb.Append(trimmed);
            if (r < r1)
            {
                sb.AppendLine();
            }
        }

        return sb.ToString();
    }

    private TerminalCell[][] ActiveScreen => _inAltScreen ? _altScreen : _mainScreen;

    private void ResetInternalState()
    {
        ClearScrollback();
        _inAltScreen = false;
        _mainScreen = AllocateGrid(_rows, _columns);
        _altScreen = AllocateGrid(_rows, _columns);
        _cursorRow = 0;
        _cursorCol = 0;
        _pendingWrap = false;
        _scrollTop = 0;
        _scrollBottom = _rows - 1;
        _currentAttr = CellAttributes.Default;
        _savedMainRow = 0;
        _savedMainCol = 0;
        _savedMainAttr = CellAttributes.Default;
        _savedAltRow = 0;
        _savedAltCol = 0;
        _savedAltAttr = CellAttributes.Default;
        _cursorVisible = true;
        _cursorStyle = CursorStyle.Default;
        _autoWrap = true;
        _originMode = false;
        _applicationCursorKeys = false;
        _bracketedPasteMode = false;
        _focusReporting = false;
        _synchronizedOutput = false;
        _mouse1000 = false;
        _mouse1002 = false;
        _mouse1003 = false;
        _sgrMouseMode = false;
        _mainKittyStack.Clear();
        _altKittyStack.Clear();
        _mainKittyFlags = 0;
        _altKittyFlags = 0;
        _hyperlinkToId.Clear();
        _idToHyperlink.Clear();
        _idToHyperlink.Add(string.Empty);
        _currentHyperlinkId = 0;
        _g0Charset = 'B';
        _g1Charset = 'B';
        _useG1 = false;
        _state = ParseState.Ground;
        _csiLength = 0;
        _seqBuffer.Clear();
        if (_seqBuffer.Capacity > DefaultOscMaxLength)
        {
            _seqBuffer.Capacity = 256;
        }
        _escapeIntermediate = '\0';
        _stringSawEsc = false;
        _pendingHighSurrogate = null;
        _lastGraphicCodePoint = ' ';
    }

    private void ProcessCodePoint(int cp, ref PendingEvents pending)
    {
        switch (_state)
        {
            case ParseState.Ground:
                HandleGround(cp, ref pending);
                break;

            case ParseState.Escape:
                HandleEscape(cp);
                break;

            case ParseState.EscapeIntermediate:
                HandleEscapeIntermediate(cp, ref pending);
                break;

            case ParseState.CsiEntry:
                HandleCsiByte(cp, ref pending);
                break;

            case ParseState.OscString:
                HandleOscByte(cp, ref pending);
                break;

            case ParseState.DcsString:
                HandleDcsByte(cp);
                break;
        }
    }

    private void HandleGround(int cp, ref PendingEvents pending)
    {
        switch (cp)
        {
            case 0x1B: // ESC
                _state = ParseState.Escape;
                _escapeIntermediate = '\0';
                return;

            case '\r':
                _cursorCol = 0;
                _pendingWrap = false;
                return;

            case '\n':
            case '\v':
            case '\f':
                _pendingWrap = false;
                LineFeed();
                return;

            case '\b':
                _pendingWrap = false;
                if (_cursorCol > 0)
                {
                    _cursorCol--;
                }
                return;

            case '\t':
                _pendingWrap = false;
                var nextTab = ((_cursorCol / 8) + 1) * 8;
                _cursorCol = Math.Min(nextTab, _columns - 1);
                return;

            case 0x0E: // SO -> G1
                _useG1 = true;
                return;

            case 0x0F: // SI -> G0
                _useG1 = false;
                return;

            case '\a':
                if (_options.EnableBellAndNotifications)
                {
                    pending.Bell = true;
                }
                return;

            case '\0':
            case 0x7F:
                return;
        }

        if (cp < 0x20 || (cp >= 0x80 && cp <= 0x9F))
        {
            if (cp == 0x9B) // C1 CSI
            {
                _csiLength = 0;
                _state = ParseState.CsiEntry;
            }
            else if (cp == 0x9D) // C1 OSC
            {
                _seqBuffer.Clear();
                _stringSawEsc = false;
                _state = ParseState.OscString;
            }
            return;
        }

        if (IsZeroWidth(cp))
        {
            return;
        }

        var mapped = MapActiveCharset(cp);
        _lastGraphicCodePoint = mapped;
        WritePrintableGlyph(mapped);
    }

    private void HandleEscape(int cp)
    {
        switch (cp)
        {
            case '[':
                _csiLength = 0;
                _state = ParseState.CsiEntry;
                return;

            case ']':
                _seqBuffer.Clear();
                _stringSawEsc = false;
                _state = ParseState.OscString;
                return;

            case 'P': // DCS
            case '_': // APC
            case '^': // PM
            case 'X': // SOS
                _seqBuffer.Clear();
                _stringSawEsc = false;
                _state = ParseState.DcsString;
                return;

            case '(':
            case ')':
            case '*':
            case '+':
            case ' ':
            case '#':
                _escapeIntermediate = (char)cp;
                _state = ParseState.EscapeIntermediate;
                return;

            case '7': // DECSC
                SaveCursor();
                _state = ParseState.Ground;
                return;

            case '8': // DECRC
                RestoreCursor();
                _state = ParseState.Ground;
                return;

            case 'D': // IND
                _pendingWrap = false;
                LineFeed();
                _state = ParseState.Ground;
                return;

            case 'E': // NEL
                _pendingWrap = false;
                _cursorCol = 0;
                LineFeed();
                _state = ParseState.Ground;
                return;

            case 'M': // RI (Reverse Index)
                _pendingWrap = false;
                ReverseIndex();
                _state = ParseState.Ground;
                return;

            case 'c': // RIS (Full Reset)
                ResetInternalState();
                return;

            case '=': // DECKPAM
            case '>': // DECKPNM
            case '\\': // ST
                _state = ParseState.Ground;
                return;

            case 0x1B:
                _escapeIntermediate = '\0';
                return;

            default:
                _state = ParseState.Ground;
                return;
        }
    }

    private void HandleEscapeIntermediate(int cp, ref PendingEvents pending)
    {
        if (cp == 0x1B)
        {
            _escapeIntermediate = '\0';
            _state = ParseState.Escape;
            return;
        }

        if (cp < 0x20)
        {
            HandleGround(cp, ref pending);
            return;
        }

        if (cp is >= 0x20 and <= 0x2F)
        {
            return;
        }

        if (cp is >= 0x30 and <= 0x7E)
        {
            if (_escapeIntermediate == '(')
            {
                _g0Charset = (char)cp;
            }
            else if (_escapeIntermediate == ')')
            {
                _g1Charset = (char)cp;
            }
            else if (_escapeIntermediate == '#' && cp == '8')
            {
                // DECALN screen alignment test
                var grid = ActiveScreen;
                var testCell = new TerminalCell('E', CellAttributes.Default, 1);
                for (var r = 0; r < _rows; r++)
                {
                    Array.Fill(grid[r], testCell);
                }
                _cursorRow = 0;
                _cursorCol = 0;
                _pendingWrap = false;
            }
        }

        _state = ParseState.Ground;
    }

    private void HandleCsiByte(int cp, ref PendingEvents pending)
    {
        if (cp == 0x1B)
        {
            _state = ParseState.Escape;
            _escapeIntermediate = '\0';
            return;
        }

        if (cp is 0x18 or 0x1A) // CAN / SUB cancels CSI
        {
            _state = ParseState.Ground;
            return;
        }

        // Execute C0 controls embedded inside CSI (real VT100 quirk)
        if (cp < 0x20)
        {
            HandleGround(cp, ref pending);
            return;
        }

        if (cp is >= 0x40 and <= 0x7E)
        {
            var seqLen = _csiLength;
            _csiLength = 0;
            _state = ParseState.Ground;
            ExecuteCsi(_csiBuffer.AsSpan(0, seqLen), (char)cp, ref pending);
            return;
        }

        if (_csiLength < _csiBuffer.Length && cp <= 0x7F)
        {
            _csiBuffer[_csiLength++] = (char)cp;
        }
    }

    private void HandleOscByte(int cp, ref PendingEvents pending)
    {
        if (cp == '\a' || cp == 0x9C)
        {
            var payload = ExtractAndResetOscBuffer();
            ProcessOscPayload(payload, ref pending);
            _state = ParseState.Ground;
            return;
        }

        if (_stringSawEsc)
        {
            _stringSawEsc = false;
            if (cp == '\\')
            {
                var payload = ExtractAndResetOscBuffer();
                ProcessOscPayload(payload, ref pending);
                _state = ParseState.Ground;
                return;
            }

            ExtractAndResetOscBuffer();
            // Unexpected ESC <other> cancels OSC and transitions to Escape
            _state = ParseState.Escape;
            HandleEscape(cp);
            return;
        }

        if (cp == 0x1B)
        {
            _stringSawEsc = true;
            return;
        }

        if (cp >= 0x20 && cp <= 0x10FFFF)
        {
            var isOsc52 = _seqBuffer.Length >= 3 &&
                          _seqBuffer[0] == '5' &&
                          _seqBuffer[1] == '2' &&
                          _seqBuffer[2] == ';';
            var limit = isOsc52 ? Osc52MaxLength : DefaultOscMaxLength;
            if (_seqBuffer.Length < limit)
            {
                AppendCodePoint(_seqBuffer, cp);
            }
        }
    }

    private string ExtractAndResetOscBuffer()
    {
        var payload = _seqBuffer.ToString();
        _seqBuffer.Clear();
        if (_seqBuffer.Capacity > DefaultOscMaxLength)
        {
            _seqBuffer.Capacity = 256;
        }
        return payload;
    }

    private void HandleDcsByte(int cp)
    {
        if (cp == '\a' || cp == 0x9C)
        {
            _state = ParseState.Ground;
            return;
        }

        if (_stringSawEsc)
        {
            _stringSawEsc = false;
            if (cp == '\\')
            {
                _state = ParseState.Ground;
                return;
            }

            _state = ParseState.Escape;
            HandleEscape(cp);
            return;
        }

        if (cp == 0x1B)
        {
            _stringSawEsc = true;
        }
    }

    private void ProcessOscPayload(string payload, ref PendingEvents pending)
    {
        var semi = payload.IndexOf(';');
        if (semi < 0)
        {
            return;
        }

        var cmd = payload[..semi];
        var arg = payload[(semi + 1)..];

        switch (cmd)
        {
            case "0":
            case "2":
                if (_options.EnableDynamicTitle)
                {
                    pending.Titles ??= [];
                    pending.Titles.Add(arg);
                }
                break;

            case "10":
                if (arg == "?")
                {
                    var (r, g, b) = TerminalColorPalette.UnpackRgb(TerminalColorPalette.DefaultForegroundRgb);
                    pending.Responses ??= [];
                    pending.Responses.Add($"\x1b]10;rgb:{r:x2}{r:x2}/{g:x2}{g:x2}/{b:x2}{b:x2}\x1b\\");
                }
                break;

            case "11":
                if (arg == "?")
                {
                    var (r, g, b) = TerminalColorPalette.UnpackRgb(TerminalColorPalette.DefaultBackgroundRgb);
                    pending.Responses ??= [];
                    pending.Responses.Add($"\x1b]11;rgb:{r:x2}{r:x2}/{g:x2}{g:x2}/{b:x2}{b:x2}\x1b\\");
                }
                break;

            case "52":
                HandleOsc52(arg, ref pending);
                break;

            case "8":
                HandleOsc8(arg);
                break;

            case "9":
                HandleOsc9(arg, ref pending);
                break;

            case "777":
                HandleOsc777(arg, ref pending);
                break;
        }
    }

    private void HandleOsc52(string arg, ref PendingEvents pending)
    {
        var semi = arg.IndexOf(';');
        if (semi < 0)
        {
            return;
        }

        var selection = arg[..semi];
        var data = arg[(semi + 1)..];

        if (data == "?")
        {
            if (_options.AllowOsc52Read)
            {
                pending.ClipboardReads ??= [];
                pending.ClipboardReads.Add(selection);
            }
            return;
        }

        if (!_options.AllowOsc52Write)
        {
            return;
        }

        try
        {
            var bytes = data.Length == 0 ? [] : Convert.FromBase64String(data);
            var text = Encoding.UTF8.GetString(bytes);
            pending.ClipboardWrites ??= [];
            pending.ClipboardWrites.Add((selection, text));
        }
        catch (FormatException)
        {
            // Ignore malformed OSC 52 base64 payload
        }
    }

    private void HandleOsc8(string arg)
    {
        var semi = arg.IndexOf(';');
        if (semi < 0)
        {
            return;
        }

        var uri = arg[(semi + 1)..].Trim();
        if (!_options.EnableHyperlinks || string.IsNullOrEmpty(uri) || !IsAllowedHyperlinkUri(uri))
        {
            _currentHyperlinkId = 0;
            return;
        }

        if (_hyperlinkToId.TryGetValue(uri, out var existingId))
        {
            _currentHyperlinkId = existingId;
            return;
        }

        if (_idToHyperlink.Count >= MaxHyperlinkCount)
        {
            _currentHyperlinkId = 0;
            return;
        }

        var newId = (ushort)_idToHyperlink.Count;
        _idToHyperlink.Add(uri);
        _hyperlinkToId[uri] = newId;
        _currentHyperlinkId = newId;
    }

    private static bool IsAllowedHyperlinkUri(string uri)
        => uri.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
           || uri.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
           || uri.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase);

    private void HandleOsc9(string arg, ref PendingEvents pending)
    {
        if (!_options.EnableBellAndNotifications)
        {
            return;
        }

        if (arg.StartsWith("4;", StringComparison.Ordinal))
        {
            var rest = arg.AsSpan(2);
            var hasMore = true;
            var stateTok = ReadNextToken(ref rest, ';', out hasMore);
            if (!int.TryParse(stateTok, NumberStyles.None, CultureInfo.InvariantCulture, out var stateVal))
            {
                return;
            }

            var kind = stateVal switch
            {
                0 => TerminalProgressKind.Hidden,
                1 => TerminalProgressKind.Normal,
                2 => TerminalProgressKind.Error,
                3 => TerminalProgressKind.Indeterminate,
                4 => TerminalProgressKind.Paused,
                _ => TerminalProgressKind.Hidden
            };

            var pct = 0;
            if (hasMore)
            {
                var pctTok = ReadNextToken(ref rest, ';', out _);
                if (int.TryParse(pctTok, NumberStyles.None, CultureInfo.InvariantCulture, out var parsedPct))
                {
                    pct = Math.Clamp(parsedPct, 0, 100);
                }
            }

            pending.ProgressUpdates ??= [];
            pending.ProgressUpdates.Add(new TerminalProgressInfo(kind, pct));
            return;
        }

        if (!string.IsNullOrWhiteSpace(arg))
        {
            pending.Notifications ??= [];
            pending.Notifications.Add((string.Empty, arg));
        }
    }

    private void HandleOsc777(string arg, ref PendingEvents pending)
    {
        if (!_options.EnableBellAndNotifications)
        {
            return;
        }

        if (!arg.StartsWith("notify;", StringComparison.Ordinal))
        {
            return;
        }

        var rest = arg[7..];
        var semi = rest.IndexOf(';');
        var title = semi >= 0 ? rest[..semi] : rest;
        var body = semi >= 0 ? rest[(semi + 1)..] : string.Empty;

        if (!string.IsNullOrWhiteSpace(title) || !string.IsNullOrWhiteSpace(body))
        {
            pending.Notifications ??= [];
            pending.Notifications.Add((title, body));
        }
    }

    private int MapActiveCharset(int cp)
    {
        var active = _useG1 ? _g1Charset : _g0Charset;
        if (active != '0' || cp is < 0x5F or > 0x7E)
        {
            return cp;
        }

        return cp switch
        {
            0x5F => ' ',
            0x60 => '\u25C6', // ◆
            0x61 => '\u2592', // ▒
            0x66 => '\u00B0', // °
            0x67 => '\u00B1', // ±
            0x6A => '\u2518', // ┘
            0x6B => '\u2510', // ┐
            0x6C => '\u250C', // ┌
            0x6D => '\u2514', // └
            0x6E => '\u253C', // ┼
            0x6F => '\u23BA', // ⎺
            0x70 => '\u23BB', // ⎻
            0x71 => '\u2500', // ─
            0x72 => '\u23BC', // ⎼
            0x73 => '\u23BD', // ⎽
            0x74 => '\u251C', // ├
            0x75 => '\u2524', // ┤
            0x76 => '\u2534', // ┴
            0x77 => '\u252C', // ┬
            0x78 => '\u2502', // │
            0x79 => '\u2264', // ≤
            0x7A => '\u2265', // ≥
            0x7B => '\u03C0', // π
            0x7C => '\u2260', // ≠
            0x7D => '\u00A3', // £
            0x7E => '\u00B7', // ·
            _ => cp
        };
    }

    private void WritePrintableGlyph(int cp)
    {
        var glyphWidth = (byte)GetCharWidth(cp);
        if (glyphWidth == 2 && _columns == 1)
        {
            glyphWidth = 1;
        }

        if (_pendingWrap || (glyphWidth == 2 && _cursorCol >= _columns - 1))
        {
            if (_autoWrap)
            {
                _cursorCol = 0;
                LineFeed();
            }
            else if (_pendingWrap)
            {
                _cursorCol = _columns - 1;
            }
            else
            {
                _cursorCol = Math.Max(0, _columns - 2);
            }

            _pendingWrap = false;
        }

        var row = ActiveScreen[_cursorRow];

        // Clear broken halves if overwriting part of an existing wide glyph
        if (row[_cursorCol].Width == 0 && _cursorCol > 0)
        {
            row[_cursorCol - 1] = TerminalCell.CreateBlank(_currentAttr);
        }
        else if (row[_cursorCol].Width == 2 && _cursorCol + 1 < _columns)
        {
            row[_cursorCol + 1] = TerminalCell.CreateBlank(_currentAttr);
        }

        row[_cursorCol] = new TerminalCell(cp, _currentAttr, glyphWidth, _currentHyperlinkId);

        if (glyphWidth == 2 && _cursorCol + 1 < _columns)
        {
            if (row[_cursorCol + 1].Width == 2 && _cursorCol + 2 < _columns)
            {
                row[_cursorCol + 2] = TerminalCell.CreateBlank(_currentAttr);
            }
            row[_cursorCol + 1] = TerminalCell.CreateWideContinuation(_currentAttr, _currentHyperlinkId);
        }

        if (_cursorCol + glyphWidth < _columns)
        {
            _cursorCol += glyphWidth;
        }
        else
        {
            _cursorCol = _columns - 1;
            _pendingWrap = true;
        }
    }

    private void ExecuteCsi(ReadOnlySpan<char> rawParams, char finalChar, ref PendingEvents pending)
    {
        char prefix = '\0';
        var paramStart = 0;
        if (rawParams.Length > 0 && rawParams[0] is '?' or '>' or '<' or '=')
        {
            prefix = rawParams[0];
            paramStart = 1;
        }

        // Strip trailing intermediate bytes (0x20..0x2F, e.g. DECSCUSR ' ' before 'q')
        var paramEnd = rawParams.Length;
        char intermediate = '\0';
        while (paramEnd > paramStart && rawParams[paramEnd - 1] is >= '\x20' and <= '\x2F')
        {
            intermediate = rawParams[--paramEnd];
        }

        var body = rawParams[paramStart..paramEnd];

        if (finalChar == 'm' && prefix == '\0' && intermediate == '\0')
        {
            ApplySgr(body);
            return;
        }

        // DECSCUSR: CSI Ps SP q
        if (finalChar == 'q' && prefix == '\0' && intermediate == ' ')
        {
            var styleVal = GetCsiParam(body, 0, 0);
            _cursorStyle = styleVal is >= 0 and <= 6 ? (CursorStyle)styleVal : CursorStyle.Default;
            return;
        }

        if (prefix == '?')
        {
            // DECRQM: CSI ? Ps $ p
            if (finalChar == 'p' && intermediate == '$')
            {
                var mode = GetCsiParam(body, 0, 0);
                var status = QueryPrivateMode(mode);
                pending.Responses ??= [];
                pending.Responses.Add($"\x1b[?{mode};{status}$y");
                return;
            }

            // Kitty keyboard query: CSI ? u
            if (finalChar == 'u' && intermediate == '\0')
            {
                if (_options.EnableKittyKeyboard)
                {
                    var flags = _inAltScreen ? _altKittyFlags : _mainKittyFlags;
                    pending.Responses ??= [];
                    pending.Responses.Add($"\x1b[?{flags}u");
                }
                return;
            }

            if (finalChar is 'h' or 'l' && intermediate == '\0' && !body.IsEmpty)
            {
                var set = finalChar == 'h';
                var rem = body;
                var hasMore = true;
                while (hasMore)
                {
                    var part = ReadNextToken(ref rem, ';', out hasMore);
                    if (int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out var mode))
                    {
                        SetPrivateMode(mode, set, ref pending);
                    }
                }
            }
            return;
        }

        if (prefix == '>')
        {
            if (finalChar == 'c' && intermediate == '\0') // Secondary DA
            {
                pending.Responses ??= [];
                pending.Responses.Add("\x1b[>0;115;0c");
            }
            else if (finalChar == 'u' && intermediate == '\0' && _options.EnableKittyKeyboard) // Kitty push
            {
                var stack = _inAltScreen ? _altKittyStack : _mainKittyStack;
                var current = _inAltScreen ? _altKittyFlags : _mainKittyFlags;
                if (stack.Count >= MaxKittyStackDepth)
                {
                    stack.RemoveAt(0);
                }
                stack.Add(current);
                var nextFlags = GetCsiParam(body, 0, 0);
                if (_inAltScreen) _altKittyFlags = nextFlags;
                else _mainKittyFlags = nextFlags;
            }
            return;
        }

        if (prefix == '<')
        {
            if (finalChar == 'u' && intermediate == '\0' && _options.EnableKittyKeyboard) // Kitty pop
            {
                var count = Math.Max(1, GetCsiParam(body, 0, 1));
                var stack = _inAltScreen ? _altKittyStack : _mainKittyStack;
                var popped = 0;
                for (var i = 0; i < count; i++)
                {
                    if (stack.Count > 0)
                    {
                        popped = stack[^1];
                        stack.RemoveAt(stack.Count - 1);
                    }
                    else
                    {
                        popped = 0;
                        break;
                    }
                }
                if (_inAltScreen) _altKittyFlags = popped;
                else _mainKittyFlags = popped;
            }
            return;
        }

        if (prefix == '=')
        {
            if (finalChar == 'u' && intermediate == '\0' && _options.EnableKittyKeyboard) // Kitty set
            {
                var flags = GetCsiParam(body, 0, 0);
                var mode = GetCsiParam(body, 1, 1);
                var current = _inAltScreen ? _altKittyFlags : _mainKittyFlags;
                var updated = mode switch
                {
                    1 => flags,
                    2 => current | flags,
                    3 => current & ~flags,
                    _ => current
                };
                if (_inAltScreen) _altKittyFlags = updated;
                else _mainKittyFlags = updated;
            }
            return;
        }

        if (prefix != '\0' || intermediate != '\0')
        {
            return;
        }

        switch (finalChar)
        {
            case '@': // ICH
                InsertCharacters(Math.Max(1, GetCsiParam(body, 0, 1)));
                break;

            case 'A': // CUU
                _pendingWrap = false;
                var minRow = _cursorRow >= _scrollTop ? _scrollTop : 0;
                _cursorRow = Math.Max(minRow, _cursorRow - Math.Max(1, GetCsiParam(body, 0, 1)));
                break;

            case 'B': // CUD
                _pendingWrap = false;
                var maxRow = _cursorRow <= _scrollBottom ? _scrollBottom : _rows - 1;
                _cursorRow = Math.Min(maxRow, _cursorRow + Math.Max(1, GetCsiParam(body, 0, 1)));
                break;

            case 'C': // CUF
                _pendingWrap = false;
                _cursorCol = Math.Min(_columns - 1, _cursorCol + Math.Max(1, GetCsiParam(body, 0, 1)));
                break;

            case 'D': // CUB
                _pendingWrap = false;
                _cursorCol = Math.Max(0, _cursorCol - Math.Max(1, GetCsiParam(body, 0, 1)));
                break;

            case 'E': // CNL
                _pendingWrap = false;
                _cursorCol = 0;
                _cursorRow = Math.Min(_rows - 1, _cursorRow + Math.Max(1, GetCsiParam(body, 0, 1)));
                break;

            case 'F': // CPL
                _pendingWrap = false;
                _cursorCol = 0;
                _cursorRow = Math.Max(0, _cursorRow - Math.Max(1, GetCsiParam(body, 0, 1)));
                break;

            case 'G': // CHA
            case '`': // HPA
                _pendingWrap = false;
                _cursorCol = Math.Clamp(GetCsiParam(body, 0, 1) - 1, 0, _columns - 1);
                break;

            case 'H': // CUP
            case 'f': // HVP
                _pendingWrap = false;
                var targetRow = GetCsiParam(body, 0, 1) - 1;
                var targetCol = GetCsiParam(body, 1, 1) - 1;
                if (_originMode)
                {
                    _cursorRow = Math.Clamp(_scrollTop + targetRow, _scrollTop, _scrollBottom);
                }
                else
                {
                    _cursorRow = Math.Clamp(targetRow, 0, _rows - 1);
                }
                _cursorCol = Math.Clamp(targetCol, 0, _columns - 1);
                break;

            case 'J': // ED
                _pendingWrap = false;
                EraseInDisplay(GetCsiParam(body, 0, 0));
                break;

            case 'K': // EL
                _pendingWrap = false;
                EraseInLine(GetCsiParam(body, 0, 0));
                break;

            case 'L': // IL
                _pendingWrap = false;
                InsertLines(Math.Max(1, GetCsiParam(body, 0, 1)));
                break;

            case 'M': // DL
                _pendingWrap = false;
                DeleteLines(Math.Max(1, GetCsiParam(body, 0, 1)));
                break;

            case 'P': // DCH
                _pendingWrap = false;
                DeleteCharacters(Math.Max(1, GetCsiParam(body, 0, 1)));
                break;

            case 'S': // SU
                _pendingWrap = false;
                ScrollUpRegion(_scrollTop, _scrollBottom, Math.Max(1, GetCsiParam(body, 0, 1)));
                break;

            case 'T': // SD
                _pendingWrap = false;
                ScrollDownRegion(_scrollTop, _scrollBottom, Math.Max(1, GetCsiParam(body, 0, 1)));
                break;

            case 'X': // ECH
                _pendingWrap = false;
                EraseCharacters(Math.Max(1, GetCsiParam(body, 0, 1)));
                break;

            case 'b': // REP
                var repeatCount = Math.Min(Math.Max(1, GetCsiParam(body, 0, 1)), _columns * _rows);
                for (var i = 0; i < repeatCount; i++)
                {
                    WritePrintableGlyph(_lastGraphicCodePoint);
                }
                break;

            case 'c': // Primary DA
                if (GetCsiParam(body, 0, 0) == 0)
                {
                    pending.Responses ??= [];
                    pending.Responses.Add("\x1b[?62;1;2;6;22c");
                }
                break;

            case 'd': // VPA
                _pendingWrap = false;
                var vRow = GetCsiParam(body, 0, 1) - 1;
                _cursorRow = _originMode
                    ? Math.Clamp(_scrollTop + vRow, _scrollTop, _scrollBottom)
                    : Math.Clamp(vRow, 0, _rows - 1);
                break;

            case 'n': // DSR
                var dsrCode = GetCsiParam(body, 0, 0);
                if (dsrCode == 5)
                {
                    pending.Responses ??= [];
                    pending.Responses.Add("\x1b[0n");
                }
                else if (dsrCode == 6)
                {
                    pending.Responses ??= [];
                    var reportRow = (_originMode ? _cursorRow - _scrollTop : _cursorRow) + 1;
                    pending.Responses.Add($"\x1b[{reportRow};{_cursorCol + 1}R");
                }
                break;

            case 't': // Window size queries (CSI 14t / 16t / 18t)
                var winQuery = GetCsiParam(body, 0, 0);
                if (winQuery == 14)
                {
                    var wp = _viewportWidthPx > 0 ? _viewportWidthPx : _columns * _cellWidthPx;
                    var hp = _viewportHeightPx > 0 ? _viewportHeightPx : _rows * _cellHeightPx;
                    pending.Responses ??= [];
                    pending.Responses.Add($"\x1b[4;{hp};{wp}t");
                }
                else if (winQuery == 16)
                {
                    pending.Responses ??= [];
                    pending.Responses.Add($"\x1b[6;{_cellHeightPx};{_cellWidthPx}t");
                }
                else if (winQuery == 18)
                {
                    pending.Responses ??= [];
                    pending.Responses.Add($"\x1b[8;{_rows};{_columns}t");
                }
                break;

            case 'r': // DECSTBM
                _pendingWrap = false;
                var top = Math.Clamp(GetCsiParam(body, 0, 1) - 1, 0, _rows - 1);
                var bottom = Math.Clamp(GetCsiParam(body, 1, _rows) - 1, 0, _rows - 1);
                if (top < bottom)
                {
                    _scrollTop = top;
                    _scrollBottom = bottom;
                }
                else
                {
                    _scrollTop = 0;
                    _scrollBottom = _rows - 1;
                }
                _cursorRow = _originMode ? _scrollTop : 0;
                _cursorCol = 0;
                break;

            case 's': // SCOSC
                if (body.IsEmpty)
                {
                    SaveCursor();
                }
                break;

            case 'u': // SCORC
                RestoreCursor();
                break;
        }
    }

    private static int GetCsiParam(ReadOnlySpan<char> body, int targetIndex, int defaultVal)
    {
        if (body.IsEmpty)
        {
            return defaultVal;
        }

        var idx = 0;
        var pos = 0;
        while (pos <= body.Length)
        {
            var semi = body[pos..].IndexOf(';');
            var part = semi < 0 ? body[pos..] : body.Slice(pos, semi);
            if (idx == targetIndex)
            {
                if (part.IsEmpty)
                {
                    return defaultVal;
                }

                var colonIdx = part.IndexOf(':');
                var token = colonIdx >= 0 ? part[..colonIdx] : part;
                return int.TryParse(token, NumberStyles.None, CultureInfo.InvariantCulture, out var v)
                    ? v
                    : defaultVal;
            }

            if (semi < 0)
            {
                break;
            }

            idx++;
            pos += semi + 1;
        }

        return defaultVal;
    }

    private static ReadOnlySpan<char> ReadNextToken(ref ReadOnlySpan<char> remaining, char separator, out bool hasMore)
    {
        var idx = remaining.IndexOf(separator);
        if (idx >= 0)
        {
            var token = remaining[..idx];
            remaining = remaining[(idx + 1)..];
            hasMore = true;
            return token;
        }

        var last = remaining;
        remaining = default;
        hasMore = false;
        return last;
    }

    private int QueryPrivateMode(int mode) => mode switch
    {
        1 => _applicationCursorKeys ? 1 : 2,
        6 => _originMode ? 1 : 2,
        7 => _autoWrap ? 1 : 2,
        25 => _cursorVisible ? 1 : 2,
        47 or 1047 or 1049 => _inAltScreen ? 1 : 2,
        1048 => 2,
        1000 => _mouse1000 ? 1 : 2,
        1002 => _mouse1002 ? 1 : 2,
        1003 => _mouse1003 ? 1 : 2,
        1004 => !_options.EnableFocusReporting ? 0 : (_focusReporting ? 1 : 2),
        1006 => _sgrMouseMode ? 1 : 2,
        2004 => _bracketedPasteMode ? 1 : 2,
        2026 => !_options.EnableSynchronizedOutput ? 0 : (IsSynchronizedOutputActive ? 1 : 2),
        _ => 0
    };

    private void SetPrivateMode(int mode, bool enable, ref PendingEvents pending)
    {
        switch (mode)
        {
            case 1:
                _applicationCursorKeys = enable;
                break;

            case 6:
                _originMode = enable;
                _cursorRow = _originMode ? _scrollTop : 0;
                _cursorCol = 0;
                _pendingWrap = false;
                break;

            case 7:
                _autoWrap = enable;
                break;

            case 25:
                _cursorVisible = enable;
                break;

            case 47:
            case 1047:
                if (enable)
                {
                    EnterAlternateScreen(saveCursor: false, clearAlt: false);
                }
                else
                {
                    LeaveAlternateScreen(restoreCursor: false);
                }
                break;

            case 1048:
                if (enable)
                {
                    SaveCursor();
                }
                else
                {
                    RestoreCursor();
                }
                break;

            case 1049:
                if (enable)
                {
                    EnterAlternateScreen(saveCursor: true, clearAlt: true);
                }
                else
                {
                    LeaveAlternateScreen(restoreCursor: true);
                }
                break;

            case 1000:
                _mouse1000 = enable;
                break;

            case 1002:
                _mouse1002 = enable;
                break;

            case 1003:
                _mouse1003 = enable;
                break;

            case 1004:
                _focusReporting = enable;
                break;

            case 1006:
                _sgrMouseMode = enable;
                break;

            case 2004:
                _bracketedPasteMode = enable;
                break;

            case 2026:
                if (enable)
                {
                    if (_options.EnableSynchronizedOutput)
                    {
                        _synchronizedOutput = true;
                        _synchronizedOutputStartedTick = Environment.TickCount64;
                    }
                }
                else if (_synchronizedOutput)
                {
                    _synchronizedOutput = false;
                    pending.SyncOutputEnded = true;
                }
                break;
        }
    }

    private void EnterAlternateScreen(bool saveCursor, bool clearAlt)
    {
        if (saveCursor)
        {
            _savedMainRow = _cursorRow;
            _savedMainCol = _cursorCol;
            _savedMainAttr = _currentAttr;
        }

        if (clearAlt || !_inAltScreen)
        {
            ClearGrid(_altScreen, CellAttributes.Default);
        }

        _inAltScreen = true;
        _scrollTop = 0;
        _scrollBottom = _rows - 1;
        _cursorRow = 0;
        _cursorCol = 0;
        _pendingWrap = false;
    }

    private void LeaveAlternateScreen(bool restoreCursor)
    {
        _inAltScreen = false;
        _scrollTop = 0;
        _scrollBottom = _rows - 1;
        _pendingWrap = false;

        if (restoreCursor)
        {
            _cursorRow = Math.Clamp(_savedMainRow, 0, _rows - 1);
            _cursorCol = Math.Clamp(_savedMainCol, 0, _columns - 1);
            _currentAttr = _savedMainAttr;
        }
    }

    private void SaveCursor()
    {
        if (_inAltScreen)
        {
            _savedAltRow = _cursorRow;
            _savedAltCol = _cursorCol;
            _savedAltAttr = _currentAttr;
        }
        else
        {
            _savedMainRow = _cursorRow;
            _savedMainCol = _cursorCol;
            _savedMainAttr = _currentAttr;
        }
    }

    private void RestoreCursor()
    {
        _pendingWrap = false;
        if (_inAltScreen)
        {
            _cursorRow = Math.Clamp(_savedAltRow, 0, _rows - 1);
            _cursorCol = Math.Clamp(_savedAltCol, 0, _columns - 1);
            _currentAttr = _savedAltAttr;
        }
        else
        {
            _cursorRow = Math.Clamp(_savedMainRow, 0, _rows - 1);
            _cursorCol = Math.Clamp(_savedMainCol, 0, _columns - 1);
            _currentAttr = _savedMainAttr;
        }
    }

    private void ApplySgr(ReadOnlySpan<char> body)
    {
        if (body.IsEmpty)
        {
            _currentAttr = CellAttributes.Default;
            return;
        }

        var fg = _currentAttr.Foreground;
        var bg = _currentAttr.Background;
        var style = _currentAttr.Style;
        var ul = _currentAttr.Underline;
        var ulColor = _currentAttr.UnderlineColor;

        var remaining = body;
        var hasMore = true;

        while (hasMore)
        {
            var token = ReadNextToken(ref remaining, ';', out hasMore);
            if (token.IsEmpty)
            {
                fg = TerminalColorSpec.Default;
                bg = TerminalColorSpec.Default;
                style = CellStyleFlags.None;
                ul = UnderlineStyle.None;
                ulColor = TerminalColorSpec.Default;
                continue;
            }

            if (token.Contains(':'))
            {
                ApplyColonSgrToken(token, ref fg, ref bg, ref style, ref ul, ref ulColor);
                continue;
            }

            if (!int.TryParse(token, NumberStyles.None, CultureInfo.InvariantCulture, out var code))
            {
                continue;
            }

            switch (code)
            {
                case 0:
                    fg = TerminalColorSpec.Default;
                    bg = TerminalColorSpec.Default;
                    style = CellStyleFlags.None;
                    ul = UnderlineStyle.None;
                    ulColor = TerminalColorSpec.Default;
                    break;
                case 1:
                    style |= CellStyleFlags.Bold;
                    break;
                case 2:
                    style |= CellStyleFlags.Dim;
                    break;
                case 3:
                    style |= CellStyleFlags.Italic;
                    break;
                case 4:
                    style |= CellStyleFlags.Underline;
                    ul = UnderlineStyle.Straight;
                    break;
                case 21:
                    style |= CellStyleFlags.Underline;
                    ul = UnderlineStyle.Double;
                    break;
                case 5:
                case 6:
                    style |= CellStyleFlags.Blink;
                    break;
                case 7:
                    style |= CellStyleFlags.Inverse;
                    break;
                case 8:
                    style |= CellStyleFlags.Hidden;
                    break;
                case 9:
                    style |= CellStyleFlags.Strikethrough;
                    break;

                case 22:
                    style &= ~(CellStyleFlags.Bold | CellStyleFlags.Dim);
                    break;
                case 23:
                    style &= ~CellStyleFlags.Italic;
                    break;
                case 24:
                    style &= ~CellStyleFlags.Underline;
                    ul = UnderlineStyle.None;
                    break;
                case 25:
                    style &= ~CellStyleFlags.Blink;
                    break;
                case 27:
                    style &= ~CellStyleFlags.Inverse;
                    break;
                case 28:
                    style &= ~CellStyleFlags.Hidden;
                    break;
                case 29:
                    style &= ~CellStyleFlags.Strikethrough;
                    break;

                case >= 30 and <= 37:
                    fg = TerminalColorSpec.FromIndexed(code - 30);
                    break;
                case 39:
                    fg = TerminalColorSpec.Default;
                    break;

                case >= 40 and <= 47:
                    bg = TerminalColorSpec.FromIndexed(code - 40);
                    break;
                case 49:
                    bg = TerminalColorSpec.Default;
                    break;

                case >= 90 and <= 97:
                    fg = TerminalColorSpec.FromIndexed(code - 90 + 8);
                    break;

                case >= 100 and <= 107:
                    bg = TerminalColorSpec.FromIndexed(code - 100 + 8);
                    break;

                case 59:
                    ulColor = TerminalColorSpec.Default;
                    break;

                case 38:
                case 48:
                case 58:
                    if (hasMore && TryParseSemicolonExtendedColor(ref remaining, ref hasMore, out var extColor))
                    {
                        if (code == 38)
                        {
                            fg = extColor;
                        }
                        else if (code == 48)
                        {
                            bg = extColor;
                        }
                        else
                        {
                            ulColor = extColor;
                        }
                    }
                    break;
            }
        }

        _currentAttr = new CellAttributes(fg, bg, style, ul, ulColor);
    }

    private static void ApplyColonSgrToken(
        ReadOnlySpan<char> token,
        ref TerminalColorSpec fg,
        ref TerminalColorSpec bg,
        ref CellStyleFlags style,
        ref UnderlineStyle ul,
        ref TerminalColorSpec ulColor)
    {
        Span<int> sub = stackalloc int[8];
        var subCount = 0;
        var rem = token;
        var hasMore = true;

        while (hasMore && subCount < sub.Length)
        {
            var part = ReadNextToken(ref rem, ':', out hasMore);
            if (int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out var parsedVal))
            {
                sub[subCount++] = parsedVal;
            }
            else if (subCount == 0)
            {
                return;
            }
            else
            {
                sub[subCount++] = -1;
            }
        }

        if (subCount == 0)
        {
            return;
        }

        var head = sub[0];
        if (head == 4)
        {
            var ulKind = subCount > 1 && sub[1] >= 0 ? sub[1] : 1;
            if (ulKind == 0)
            {
                style &= ~CellStyleFlags.Underline;
                ul = UnderlineStyle.None;
            }
            else
            {
                style |= CellStyleFlags.Underline;
                ul = ulKind is >= 1 and <= 5 ? (UnderlineStyle)ulKind : UnderlineStyle.Straight;
            }
            return;
        }

        if (head is 38 or 48 or 58 && subCount >= 3 && sub[1] >= 0)
        {
            var mode = sub[1];
            TerminalColorSpec? parsed = null;
            if (mode == 5 && sub[2] >= 0)
            {
                parsed = TerminalColorSpec.FromIndexed(sub[2]);
            }
            else if (mode == 2)
            {
                // Supports both ITU-T 38:2:CS:R:G:B (6+ parts) and 38:2:R:G:B (5 parts)
                var rgbOffset = subCount >= 6 ? 3 : 2;
                if (subCount >= rgbOffset + 3 &&
                    sub[rgbOffset] >= 0 &&
                    sub[rgbOffset + 1] >= 0 &&
                    sub[rgbOffset + 2] >= 0)
                {
                    parsed = TerminalColorSpec.FromRgb(
                        (byte)Math.Clamp(sub[rgbOffset], 0, 255),
                        (byte)Math.Clamp(sub[rgbOffset + 1], 0, 255),
                        (byte)Math.Clamp(sub[rgbOffset + 2], 0, 255));
                }
            }

            if (parsed is { } c)
            {
                if (head == 38)
                {
                    fg = c;
                }
                else if (head == 48)
                {
                    bg = c;
                }
                else
                {
                    ulColor = c;
                }
            }
        }
    }

    private static bool TryParseSemicolonExtendedColor(
        ref ReadOnlySpan<char> remaining,
        ref bool hasMore,
        out TerminalColorSpec color)
    {
        color = TerminalColorSpec.Default;
        var scanRem = remaining;
        var scanMore = hasMore;

        if (!scanMore)
        {
            return false;
        }

        var modeToken = ReadNextToken(ref scanRem, ';', out scanMore);
        if (!int.TryParse(modeToken, NumberStyles.None, CultureInfo.InvariantCulture, out var mode))
        {
            return false;
        }

        if (mode == 5 && scanMore)
        {
            var idxToken = ReadNextToken(ref scanRem, ';', out scanMore);
            if (int.TryParse(idxToken, NumberStyles.None, CultureInfo.InvariantCulture, out var paletteIdx))
            {
                color = TerminalColorSpec.FromIndexed(paletteIdx);
            }
            remaining = scanRem;
            hasMore = scanMore;
            return true;
        }

        if (mode == 2 && scanMore)
        {
            var rTok = ReadNextToken(ref scanRem, ';', out scanMore);
            if (!scanMore) return false;
            var gTok = ReadNextToken(ref scanRem, ';', out scanMore);
            if (!scanMore) return false;
            var bTok = ReadNextToken(ref scanRem, ';', out scanMore);

            remaining = scanRem;
            hasMore = scanMore;

            var okR = int.TryParse(rTok, NumberStyles.None, CultureInfo.InvariantCulture, out var r);
            var okG = int.TryParse(gTok, NumberStyles.None, CultureInfo.InvariantCulture, out var g);
            var okB = int.TryParse(bTok, NumberStyles.None, CultureInfo.InvariantCulture, out var b);
            if (okR && okG && okB)
            {
                color = TerminalColorSpec.FromRgb(
                    (byte)Math.Clamp(r, 0, 255),
                    (byte)Math.Clamp(g, 0, 255),
                    (byte)Math.Clamp(b, 0, 255));
                return true;
            }
        }

        return false;
    }

    private void LineFeed()
    {
        if (_cursorRow == _scrollBottom)
        {
            ScrollUpRegion(_scrollTop, _scrollBottom, 1);
        }
        else if (_cursorRow < _rows - 1)
        {
            _cursorRow++;
        }
    }

    private void ReverseIndex()
    {
        if (_cursorRow == _scrollTop)
        {
            ScrollDownRegion(_scrollTop, _scrollBottom, 1);
        }
        else if (_cursorRow > 0)
        {
            _cursorRow--;
        }
    }

    private void ScrollUpRegion(int top, int bottom, int count)
    {
        var grid = ActiveScreen;
        var span = bottom - top + 1;
        var shift = Math.Clamp(count, 1, span);
        var blank = TerminalCell.CreateBlank(_currentAttr);
        var recycledCount = 0;

        if (!_inAltScreen && top == 0)
        {
            for (var i = 0; i < shift; i++)
            {
                var evicted = PushScrollbackRowOwned(grid[i]);
                if (evicted is not null && evicted.Length == _columns && recycledCount < _recycledRowScratch.Length)
                {
                    _recycledRowScratch[recycledCount++] = evicted;
                }
            }
        }
        else
        {
            for (var i = 0; i < shift && recycledCount < _recycledRowScratch.Length; i++)
            {
                var discarded = grid[top + i];
                if (discarded.Length == _columns)
                {
                    _recycledRowScratch[recycledCount++] = discarded;
                }
            }
        }

        for (var r = top; r <= bottom - shift; r++)
        {
            grid[r] = grid[r + shift];
        }

        for (var r = bottom - shift + 1; r <= bottom; r++)
        {
            if (recycledCount > 0)
            {
                var reused = _recycledRowScratch[--recycledCount]!;
                _recycledRowScratch[recycledCount] = null;
                Array.Fill(reused, blank);
                grid[r] = reused;
            }
            else
            {
                grid[r] = AllocateBlankRow(_columns, _currentAttr);
            }
        }
    }

    private void ScrollDownRegion(int top, int bottom, int count)
    {
        var grid = ActiveScreen;
        var span = bottom - top + 1;
        var shift = Math.Clamp(count, 1, span);
        var blank = TerminalCell.CreateBlank(_currentAttr);
        var recycledCount = 0;

        for (var i = 0; i < shift && recycledCount < _recycledRowScratch.Length; i++)
        {
            var discarded = grid[bottom - i];
            if (discarded.Length == _columns)
            {
                _recycledRowScratch[recycledCount++] = discarded;
            }
        }

        for (var r = bottom; r >= top + shift; r--)
        {
            grid[r] = grid[r - shift];
        }

        for (var r = top; r < top + shift; r++)
        {
            if (recycledCount > 0)
            {
                var reused = _recycledRowScratch[--recycledCount]!;
                _recycledRowScratch[recycledCount] = null;
                Array.Fill(reused, blank);
                grid[r] = reused;
            }
            else
            {
                grid[r] = AllocateBlankRow(_columns, _currentAttr);
            }
        }
    }

    private TerminalCell[] GetScrollbackRow(int logicalIndex)
    {
        var physicalIndex = (_scrollbackHead + logicalIndex) % MaxScrollbackLines;
        return _scrollbackRing[physicalIndex]!;
    }

    private TerminalCell[]? PushScrollbackRowOwned(TerminalCell[] ownedRow)
    {
        if (_scrollbackCount < MaxScrollbackLines)
        {
            var writeIdx = (_scrollbackHead + _scrollbackCount) % MaxScrollbackLines;
            _scrollbackRing[writeIdx] = ownedRow;
            _scrollbackCount++;
            return null;
        }

        var evicted = _scrollbackRing[_scrollbackHead];
        _scrollbackRing[_scrollbackHead] = ownedRow;
        _scrollbackHead = (_scrollbackHead + 1) % MaxScrollbackLines;
        return evicted;
    }

    private void PushScrollbackRowCopy(TerminalCell[] row)
    {
        var copy = new TerminalCell[row.Length];
        Array.Copy(row, copy, row.Length);
        PushScrollbackRowOwned(copy);
    }

    private void PopRecentScrollbackRows(int count)
    {
        if (count <= 0)
        {
            return;
        }

        var toRemove = Math.Min(count, _scrollbackCount);
        var newCount = _scrollbackCount - toRemove;
        for (var i = newCount; i < _scrollbackCount; i++)
        {
            var physicalIdx = (_scrollbackHead + i) % MaxScrollbackLines;
            _scrollbackRing[physicalIdx] = null;
        }

        _scrollbackCount = newCount;
        if (newCount == 0)
        {
            _scrollbackHead = 0;
        }
    }

    private void ClearScrollback()
    {
        Array.Clear(_scrollbackRing);
        _scrollbackHead = 0;
        _scrollbackCount = 0;
    }

    private void EraseInDisplay(int mode)
    {
        var grid = ActiveScreen;
        var blank = TerminalCell.CreateBlank(_currentAttr);

        switch (mode)
        {
            case 0: // Cursor to end of screen
                Array.Fill(grid[_cursorRow], blank, _cursorCol, _columns - _cursorCol);
                for (var r = _cursorRow + 1; r < _rows; r++)
                {
                    Array.Fill(grid[r], blank);
                }
                break;

            case 1: // Start of screen to cursor
                for (var r = 0; r < _cursorRow; r++)
                {
                    Array.Fill(grid[r], blank);
                }
                Array.Fill(grid[_cursorRow], blank, 0, Math.Min(_cursorCol + 1, _columns));
                break;

            case 2: // Entire screen
                ClearGrid(grid, _currentAttr);
                break;

            case 3: // Screen + scrollback
                ClearGrid(grid, _currentAttr);
                if (!_inAltScreen)
                {
                    ClearScrollback();
                }
                break;
        }
    }

    private void EraseInLine(int mode)
    {
        var row = ActiveScreen[_cursorRow];
        var blank = TerminalCell.CreateBlank(_currentAttr);

        switch (mode)
        {
            case 0: // Cursor to EOL
                Array.Fill(row, blank, _cursorCol, _columns - _cursorCol);
                break;

            case 1: // SOL to cursor
                Array.Fill(row, blank, 0, Math.Min(_cursorCol + 1, _columns));
                break;

            case 2: // Whole line
                Array.Fill(row, blank);
                break;
        }
    }

    private void EraseCharacters(int count)
    {
        var row = ActiveScreen[_cursorRow];
        var len = Math.Min(count, _columns - _cursorCol);
        Array.Fill(row, TerminalCell.CreateBlank(_currentAttr), _cursorCol, len);
    }

    private void InsertLines(int count)
    {
        if (_cursorRow < _scrollTop || _cursorRow > _scrollBottom)
        {
            return;
        }
        ScrollDownRegion(_cursorRow, _scrollBottom, count);
    }

    private void DeleteLines(int count)
    {
        if (_cursorRow < _scrollTop || _cursorRow > _scrollBottom)
        {
            return;
        }
        ScrollUpRegion(_cursorRow, _scrollBottom, count);
    }

    private void InsertCharacters(int count)
    {
        var row = ActiveScreen[_cursorRow];
        var shift = Math.Clamp(count, 1, _columns - _cursorCol);
        var tail = _columns - _cursorCol - shift;
        if (tail > 0)
        {
            Array.Copy(row, _cursorCol, row, _cursorCol + shift, tail);
        }
        Array.Fill(row, TerminalCell.CreateBlank(_currentAttr), _cursorCol, shift);
    }

    private void DeleteCharacters(int count)
    {
        var row = ActiveScreen[_cursorRow];
        var shift = Math.Clamp(count, 1, _columns - _cursorCol);
        var tail = _columns - _cursorCol - shift;
        if (tail > 0)
        {
            Array.Copy(row, _cursorCol + shift, row, _cursorCol, tail);
        }
        Array.Fill(row, TerminalCell.CreateBlank(_currentAttr), _columns - shift, shift);
    }

    private TerminalCell[][] ResizeGrid(
        TerminalCell[][] oldGrid,
        int oldCols,
        int oldRows,
        int newCols,
        int newRows,
        bool isMainScreen)
    {
        var newGrid = AllocateGrid(newRows, newCols);

        if (isMainScreen && !_inAltScreen)
        {
            // Push overflowing top lines into scrollback if shrinking vertically while cursor is low
            if (newRows < oldRows && _cursorRow >= newRows)
            {
                var overflow = _cursorRow - newRows + 1;
                for (var r = 0; r < overflow && r < oldRows; r++)
                {
                    PushScrollbackRowCopy(oldGrid[r]);
                }

                var copyCount = Math.Min(newRows, oldRows - overflow);
                for (var r = 0; r < copyCount; r++)
                {
                    CopyRowInto(oldGrid[overflow + r], newGrid[r], oldCols, newCols);
                }

                _cursorRow = Math.Max(0, _cursorRow - overflow);
                return newGrid;
            }

            // Pull lines back from scrollback if growing vertically
            if (newRows > oldRows && _scrollbackCount > 0)
            {
                var pullCount = Math.Min(newRows - oldRows, _scrollbackCount);
                var startIdx = _scrollbackCount - pullCount;
                for (var r = 0; r < pullCount; r++)
                {
                    var histRow = GetScrollbackRow(startIdx + r);
                    CopyRowInto(histRow, newGrid[r], histRow.Length, newCols);
                }
                PopRecentScrollbackRows(pullCount);

                for (var r = 0; r < oldRows; r++)
                {
                    CopyRowInto(oldGrid[r], newGrid[pullCount + r], oldCols, newCols);
                }

                _cursorRow += pullCount;
                return newGrid;
            }
        }

        var rowsToCopy = Math.Min(oldRows, newRows);
        for (var r = 0; r < rowsToCopy; r++)
        {
            CopyRowInto(oldGrid[r], newGrid[r], oldCols, newCols);
        }

        return newGrid;
    }

    private static void CopyRowInto(TerminalCell[] src, TerminalCell[] dst, int srcLen, int dstLen)
    {
        var copyCols = Math.Min(Math.Min(srcLen, src.Length), dstLen);
        Array.Copy(src, 0, dst, 0, copyCols);
        if (copyCols < dstLen)
        {
            Array.Fill(dst, TerminalCell.Empty, copyCols, dstLen - copyCols);
        }
    }

    private static TerminalCell[][] AllocateGrid(int rows, int cols)
    {
        var grid = new TerminalCell[rows][];
        for (var r = 0; r < rows; r++)
        {
            grid[r] = AllocateBlankRow(cols, CellAttributes.Default);
        }
        return grid;
    }

    private static TerminalCell[] AllocateBlankRow(int cols, CellAttributes attr)
    {
        var row = new TerminalCell[cols];
        Array.Fill(row, TerminalCell.CreateBlank(attr));
        return row;
    }

    private static void ClearGrid(TerminalCell[][] grid, CellAttributes attr)
    {
        var blank = TerminalCell.CreateBlank(attr);
        for (var r = 0; r < grid.Length; r++)
        {
            Array.Fill(grid[r], blank);
        }
    }

    private static bool IsRowBlank(TerminalCell[] row)
    {
        for (var i = 0; i < row.Length; i++)
        {
            if (row[i].CodePoint != ' ' && row[i].CodePoint != 0)
            {
                return false;
            }
        }
        return true;
    }

    private static void AppendRowText(StringBuilder sb, TerminalCell[] row, int cols)
    {
        var limit = Math.Min(cols, row.Length);
        var lastNonSpace = -1;
        for (var c = limit - 1; c >= 0; c--)
        {
            var cp = row[c].CodePoint;
            if (cp != ' ' && cp != 0)
            {
                lastNonSpace = c;
                break;
            }
        }

        for (var c = 0; c <= lastNonSpace; c++)
        {
            if (row[c].Width == 0)
            {
                continue;
            }
            AppendCodePoint(sb, row[c].CodePoint);
        }
    }

    private static void AppendCodePoint(StringBuilder sb, int cp)
    {
        if (cp <= 0)
        {
            sb.Append(' ');
        }
        else if (cp <= 0xFFFF)
        {
            sb.Append((char)cp);
        }
        else
        {
            sb.Append(char.ConvertFromUtf32(cp));
        }
    }

    private static bool IsZeroWidth(int cp)
    {
        if (cp is (>= 0x0300 and <= 0x036F)
            or (>= 0x1AB0 and <= 0x1AFF)
            or (>= 0x1DC0 and <= 0x1DFF)
            or (>= 0x200B and <= 0x200F)
            or (>= 0x20D0 and <= 0x20FF)
            or (>= 0xFE00 and <= 0xFE0F)
            or 0xFEFF
            or (>= 0xE0100 and <= 0xE01EF))
        {
            return true;
        }

        var cat = CharUnicodeInfo.GetUnicodeCategory(cp);
        return cat == UnicodeCategory.NonSpacingMark;
    }

    public TerminalHyperlinkSpan? GetHyperlinkSpanAt(int row, int col, int scrollOffset)
    {
        lock (_sync)
        {
            var cellRow = GetVirtualRowForViewport(row, scrollOffset);
            if (cellRow is null || col < 0 || col >= cellRow.Length)
            {
                return null;
            }

            var id = cellRow[col].HyperlinkId;
            if (id == 0 || id >= _idToHyperlink.Count)
            {
                return null;
            }

            var start = col;
            while (start > 0 && cellRow[start - 1].HyperlinkId == id)
            {
                start--;
            }

            var end = col;
            while (end + 1 < cellRow.Length && end + 1 < _columns && cellRow[end + 1].HyperlinkId == id)
            {
                end++;
            }

            return new TerminalHyperlinkSpan(row, start, end, _idToHyperlink[id]);
        }
    }

    public List<TerminalSearchMatch> FindMatches(string query, bool caseSensitive = false)
    {
        const int MaxMatches = 5000;
        var results = new List<TerminalSearchMatch>();
        if (string.IsNullOrEmpty(query))
        {
            return results;
        }

        var comparison = caseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        var sb = new StringBuilder(256);
        var charToCol = new List<int>(256);

        lock (_sync)
        {
            var totalRows = _inAltScreen ? _rows : _scrollbackCount + _rows;
            var grid = ActiveScreen;

            for (var vRow = 0; vRow < totalRows && results.Count < MaxMatches; vRow++)
            {
                TerminalCell[] rowCells;
                if (_inAltScreen)
                {
                    rowCells = grid[vRow];
                }
                else if (vRow < _scrollbackCount)
                {
                    rowCells = GetScrollbackRow(vRow);
                }
                else
                {
                    rowCells = grid[vRow - _scrollbackCount];
                }

                sb.Clear();
                charToCol.Clear();
                var limit = Math.Min(rowCells.Length, _columns);
                for (var c = 0; c < limit; c++)
                {
                    var cell = rowCells[c];
                    if (cell.Width == 0)
                    {
                        continue;
                    }

                    var cp = cell.CodePoint <= 0 ? ' ' : cell.CodePoint;
                    if (cp <= 0xFFFF)
                    {
                        sb.Append((char)cp);
                        charToCol.Add(c);
                    }
                    else
                    {
                        var s = char.ConvertFromUtf32(cp);
                        sb.Append(s);
                        charToCol.Add(c);
                        charToCol.Add(c);
                    }
                }

                var lineStr = sb.ToString();
                var searchFrom = 0;
                while (searchFrom <= lineStr.Length - query.Length && results.Count < MaxMatches)
                {
                    var idx = lineStr.IndexOf(query, searchFrom, comparison);
                    if (idx < 0)
                    {
                        break;
                    }

                    var startCol = charToCol[idx];
                    var endCharIdx = idx + query.Length - 1;
                    var endCol = charToCol[endCharIdx];
                    var endCellWidth = endCol < rowCells.Length && rowCells[endCol].Width == 2 ? 2 : 1;
                    var colLen = Math.Max(1, (endCol + endCellWidth) - startCol);
                    results.Add(new TerminalSearchMatch(vRow, startCol, colLen));
                    searchFrom = idx + Math.Max(1, query.Length);
                }
            }
        }

        return results;
    }

    public (int StartCol, int EndCol) GetWordBoundsAt(int row, int col, int scrollOffset)
    {
        lock (_sync)
        {
            var rowCells = GetVirtualRowForViewport(row, scrollOffset);
            if (rowCells is null || _columns == 0)
            {
                return (0, 0);
            }

            var limit = Math.Min(rowCells.Length, _columns);
            var clampedCol = Math.Clamp(col, 0, Math.Max(0, limit - 1));
            var targetClass = ClassifyWordChar(rowCells[clampedCol].CodePoint);

            var start = clampedCol;
            while (start > 0 && ClassifyWordChar(rowCells[start - 1].CodePoint) == targetClass)
            {
                start--;
            }

            var end = clampedCol;
            while (end + 1 < limit && ClassifyWordChar(rowCells[end + 1].CodePoint) == targetClass)
            {
                end++;
            }

            return (start, end);
        }
    }

    public (int StartCol, int EndCol) GetLineBoundsAt(int row, int scrollOffset)
    {
        lock (_sync)
        {
            var rowCells = GetVirtualRowForViewport(row, scrollOffset);
            if (rowCells is null || _columns == 0)
            {
                return (0, 0);
            }

            var limit = Math.Min(rowCells.Length, _columns);
            var lastNonSpace = limit - 1;
            while (lastNonSpace > 0 && (rowCells[lastNonSpace].CodePoint == ' ' || rowCells[lastNonSpace].CodePoint == 0))
            {
                lastNonSpace--;
            }

            return (0, lastNonSpace);
        }
    }

    private TerminalCell[]? GetVirtualRowForViewport(int viewportRow, int scrollOffset)
    {
        if (viewportRow < 0 || viewportRow >= _rows)
        {
            return null;
        }

        var maxScroll = _inAltScreen ? 0 : _scrollbackCount;
        var effectiveOffset = Math.Clamp(scrollOffset, 0, maxScroll);
        var grid = ActiveScreen;
        if (_inAltScreen || effectiveOffset == 0)
        {
            return grid[viewportRow];
        }

        var virtualIdx = (_scrollbackCount - effectiveOffset) + viewportRow;
        if (virtualIdx < 0)
        {
            return null;
        }

        if (virtualIdx < _scrollbackCount)
        {
            return GetScrollbackRow(virtualIdx);
        }

        var screenRow = virtualIdx - _scrollbackCount;
        return screenRow < _rows ? grid[screenRow] : null;
    }

    private static int ClassifyWordChar(int cp)
    {
        if (cp is <= 0 or ' ' or '\t')
        {
            return 0;
        }

        if ((cp >= 'a' && cp <= 'z') || (cp >= 'A' && cp <= 'Z') || (cp >= '0' && cp <= '9')
            || cp is '_' or '-' or '.' or '/' or '~' or ':' or '@')
        {
            return 1;
        }

        return cp <= 0xFFFF && char.IsLetterOrDigit((char)cp) ? 1 : 2;
    }

    private static int GetCharWidth(int cp)
    {
        if (cp < 0x1100)
        {
            return 1;
        }

        if (cp is (>= 0x1100 and <= 0x115F)
            or 0x2329 or 0x232A
            or (>= 0x2E80 and <= 0x303E)
            or (>= 0x3040 and <= 0xA4CF)
            or (>= 0xAC00 and <= 0xD7A3)
            or (>= 0xF900 and <= 0xFAFF)
            or (>= 0xFE10 and <= 0xFE19)
            or (>= 0xFE30 and <= 0xFE6F)
            or (>= 0xFF00 and <= 0xFF60)
            or (>= 0xFFE0 and <= 0xFFE6)
            or (>= 0x1F300 and <= 0x1FAFF)
            or (>= 0x20000 and <= 0x2FFFD)
            or (>= 0x30000 and <= 0x3FFFD))
        {
            return 2;
        }

        return 1;
    }
}
