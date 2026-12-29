using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.TextInput;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using Avalonia.Threading;
using SimpleSSH.Core.Abstractions;
using SimpleSSH.Core.Terminal;
using SimpleSSH.Core.ViewModels;

namespace SimpleSSH.Controls;

/// <summary>
/// GPU-accelerated Avalonia interactive SSH terminal viewport using SkiaSharp 3 custom draw operations.
/// Supports 16ms frame-coalesced rendering, exact PTY resize, SGR/X10 mouse tracking,
/// highlight-to-copy, right-click paste, scrollback wheel, keyboard shortcuts, and mobile IME.
/// </summary>
public sealed class TerminalViewportControl : Control
{
    private const long RedrawCoalesceMs = 16;
    private const long SyncOutputDeferMs = 100;
    private const long MultiClickThresholdMs = 400;

    public static readonly StyledProperty<SshTabViewModel?> TabProperty =
        AvaloniaProperty.Register<TerminalViewportControl, SshTabViewModel?>(nameof(Tab));

    public static readonly StyledProperty<IClipboardService?> ClipboardServiceProperty =
        AvaloniaProperty.Register<TerminalViewportControl, IClipboardService?>(nameof(ClipboardService));

    private readonly TerminalSkiaRenderer _renderer = new();
    private readonly TerminalInputMethodClient _imClient;
    private SshTabViewModel? _observedTab;

    private long _lastRedrawTickMs;
    private int _redrawDirty;
    private int _redrawQueued;
    private int _selectionGeneration;

    private (int Row, int Col)? _selectionStart;
    private (int Row, int Col)? _selectionEnd;
    private bool _isDraggingSelection;
    private int _pressedMouseButton = -1;
    private (int Row, int Col)? _lastReportedMouseCell;
    private long _lastClickTickMs;
    private (int Row, int Col) _lastClickCell = (-1, -1);
    private int _clickCount;
    private TerminalHyperlinkSpan? _hoveredHyperlink;
    private volatile TerminalBuffer? _observedBuffer;

    static TerminalViewportControl()
    {
        FocusableProperty.OverrideDefaultValue<TerminalViewportControl>(true);
    }

    public TerminalViewportControl()
    {
        ClipToBounds = true;
        Cursor = new Cursor(StandardCursorType.Ibeam);
        _imClient = new TerminalInputMethodClient(this);

        _renderer.MetricsMeasured += OnMetricsMeasured;
        TextInputMethodClientRequestedEvent.AddClassHandler<TerminalViewportControl>(OnTextInputMethodClientRequested);
    }

    public SshTabViewModel? Tab
    {
        get => GetValue(TabProperty);
        set => SetValue(TabProperty, value);
    }

    public IClipboardService? ClipboardService
    {
        get => GetValue(ClipboardServiceProperty);
        set => SetValue(ClipboardServiceProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        if (change.Property == TabProperty)
        {
            ClearSelection();
            AttachToTab(change.GetNewValue<SshTabViewModel?>());
            UpdateTerminalDimensions();
            RequestRedraw(immediate: true);
        }
        else if (change.Property == IsVisibleProperty && change.GetNewValue<bool>())
        {
            UpdateTerminalDimensions();
            RequestRedraw(immediate: true);
        }
    }

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        UpdateTerminalDimensions();
        RequestRedraw(immediate: true);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        TerminalColorPalette.PaletteChanged -= OnPaletteChanged;
        DetachFromTab();
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        TerminalColorPalette.PaletteChanged -= OnPaletteChanged;
        TerminalColorPalette.PaletteChanged += OnPaletteChanged;
        AttachToTab(Tab);
        UpdateTerminalDimensions();
        RequestRedraw(immediate: true);
    }

    private void OnPaletteChanged(object? sender, EventArgs e)
    {
        Dispatcher.UIThread.Post(() => RequestRedraw(immediate: true));
    }

    public void RequestRedraw(bool immediate)
    {
        Interlocked.Exchange(ref _redrawDirty, 1);
        if (Interlocked.CompareExchange(ref _redrawQueued, 1, 0) != 0)
        {
            return;
        }

        if (!immediate && _observedBuffer?.IsSynchronizedOutputActive == true)
        {
            _ = DelayedFlushAsync((int)SyncOutputDeferMs);
            return;
        }

        var elapsed = Environment.TickCount64 - Volatile.Read(ref _lastRedrawTickMs);
        if (immediate || elapsed >= RedrawCoalesceMs)
        {
            Dispatcher.UIThread.Post(RunFlushCycle, DispatcherPriority.Render);
            return;
        }

        var waitMs = (int)Math.Clamp(RedrawCoalesceMs - elapsed, 1, RedrawCoalesceMs);
        _ = DelayedFlushAsync(waitMs);
    }

    public async Task CopySelectionOrBufferAsync()
    {
        var tab = Tab;
        if (tab is null || ClipboardService is null)
        {
            return;
        }

        string text;
        if (_selectionStart is { } a && _selectionEnd is { } b && a != b)
        {
            text = tab.Buffer.GetSelectedText(a.Row, a.Col, b.Row, b.Col, tab.ScrollOffset);
            ClearSelection();
            RequestRedraw(immediate: true);
        }
        else
        {
            text = tab.GetPlainText();
        }

        if (!string.IsNullOrEmpty(text))
        {
            await ClipboardService.SetTextAsync(text);
        }
    }

    public async Task PasteFromClipboardAsync()
    {
        var tab = Tab;
        if (tab is not { IsConnected: true } || ClipboardService is null)
        {
            return;
        }

        var pasted = await ClipboardService.GetTextAsync();
        if (!string.IsNullOrEmpty(pasted))
        {
            tab.SendPaste(pasted);
        }
    }

    public async void HandleKeyDown(KeyEventArgs e)
    {
        var tab = Tab;
        if (tab is not { ShowTerminalView: true, IsAuthPromptVisible: false })
        {
            return;
        }

        var mods = e.KeyModifiers;
        var ctrl = mods.HasFlag(KeyModifiers.Control);
        var shift = mods.HasFlag(KeyModifiers.Shift);
        var alt = mods.HasFlag(KeyModifiers.Alt);

        if (ctrl && shift && e.Key == Key.F)
        {
            e.Handled = true;
            tab.OpenTerminalSearchCommand.Execute(null);
            return;
        }

        if (ctrl && shift && e.Key == Key.C)
        {
            e.Handled = true;
            await CopySelectionOrBufferAsync();
            return;
        }

        if (!tab.IsConnected)
        {
            return;
        }

        var kittyFlags = tab.Buffer.KittyKeyboardFlags;

        if (ctrl && shift && e.Key == Key.V)
        {
            e.Handled = true;
            await PasteFromClipboardAsync();
            return;
        }

        // Scrollback shortcuts Shift+PageUp / Shift+PageDown
        if (shift && !ctrl && !alt && !tab.Buffer.IsAlternateScreen &&
            e.Key is Key.PageUp or Key.PageDown)
        {
            e.Handled = true;
            var pageLines = Math.Max(1, tab.Buffer.Rows - 2);
            tab.ScrollBy(e.Key == Key.PageUp ? pageLines : -pageLines);
            return;
        }

        // Ctrl combinations (with Kitty keyboard disambiguation when flag 1 is active)
        if (ctrl && !alt)
        {
            if (e.Key is >= Key.A and <= Key.Z)
            {
                e.Handled = true;
                var letter = (char)('A' + (e.Key - Key.A));
                if ((kittyFlags & 1) != 0 && (shift || letter is 'I' or 'M'))
                {
                    tab.SendRawInput(TerminalInputEncoder.EncodeKittyCodePoint(char.ToLowerInvariant(letter), shift, alt: false, ctrl: true));
                }
                else
                {
                    tab.SendRawInput(TerminalInputEncoder.EncodeCtrlLetter(letter));
                }
                return;
            }

            if ((kittyFlags & 1) != 0 && e.Key == Key.OemOpenBrackets)
            {
                e.Handled = true;
                tab.SendRawInput(TerminalInputEncoder.EncodeKittyCodePoint('[', shift, alt: false, ctrl: true));
                return;
            }

            var ctrlSpecial = e.Key switch
            {
                Key.Space => "\0",
                Key.OemOpenBrackets => "\x1b",
                Key.OemPipe => "\x1c",
                Key.OemCloseBrackets => "\x1d",
                Key.OemQuestion => "\x1f",
                _ => null
            };
            if (ctrlSpecial is not null)
            {
                e.Handled = true;
                tab.SendRawInput(ctrlSpecial);
                return;
            }
        }

        // Alt+Key (Meta escape prefix) when Ctrl isn't also pressed
        if (alt && !ctrl)
        {
            if (e.Key is Key.F4 or Key.Tab)
            {
                return;
            }

            if (e.Key is >= Key.A and <= Key.Z)
            {
                e.Handled = true;
                var letter = (char)((shift ? 'A' : 'a') + (e.Key - Key.A));
                tab.SendRawInput(TerminalInputEncoder.EncodeAltChar(letter));
                return;
            }

            if (e.Key is >= Key.D0 and <= Key.D9)
            {
                e.Handled = true;
                var digit = (char)('0' + (e.Key - Key.D0));
                tab.SendRawInput(TerminalInputEncoder.EncodeAltChar(digit));
                return;
            }

            var altSpecial = TerminalInputEncoder.EncodeAltSpecial(MapTerminalKey(e.Key));
            if (altSpecial is not null)
            {
                e.Handled = true;
                tab.SendRawInput(altSpecial);
                return;
            }
        }

        var mappedKey = MapTerminalKey(e.Key);
        var sequence = TerminalInputEncoder.EncodeSpecialKey(mappedKey, tab.Buffer.ApplicationCursorKeys, shift, alt, ctrl, kittyFlags);
        if (sequence is not null)
        {
            e.Handled = true;
            if (ClearSelection())
            {
                RequestRedraw(immediate: true);
            }
            tab.SendRawInput(sequence);
        }
    }

    public void HandleTextInput(TextInputEventArgs e)
    {
        var tab = Tab;
        if (tab is not { ShowTerminalView: true, IsConnected: true, IsAuthPromptVisible: false })
        {
            return;
        }

        var text = e.Text;
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        // Filter out control characters (handled in KeyDown)
        var ch = text[0];
        if (ch < ' ' || ch == '\x7f')
        {
            return;
        }

        e.Handled = true;
        if (ClearSelection())
        {
            RequestRedraw(immediate: true);
        }
        tab.SendRawInput(text);
    }

    protected override void OnGotFocus(FocusChangedEventArgs e)
    {
        base.OnGotFocus(e);
        if (Tab is { IsConnected: true } tab && tab.Buffer.FocusReportingEnabled)
        {
            tab.SendRawInput("\x1b[I");
        }
    }

    protected override void OnLostFocus(FocusChangedEventArgs e)
    {
        base.OnLostFocus(e);
        if (Tab is { IsConnected: true } tab && tab.Buffer.FocusReportingEnabled)
        {
            tab.SendRawInput("\x1b[O");
        }
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        var tab = Tab;
        var snapshot = tab?.Buffer.CaptureRenderSnapshot(tab.ScrollOffset);
        context.Custom(new TerminalDrawOperation(
            new Rect(0, 0, Bounds.Width, Bounds.Height),
            _renderer,
            snapshot,
            _selectionStart,
            _selectionEnd,
            tab?.TerminalSearchMatches,
            tab?.CurrentSearchMatchIndex ?? -1,
            _hoveredHyperlink));
    }

    protected override async void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);

        e.Handled = true;
        Focus();

        if (Tab is not { ShowTerminalView: true } tab)
        {
            return;
        }

        var point = e.GetCurrentPoint(this);
        var props = point.Properties;
        var shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        var cell = _renderer.HitTestCell(
            (float)point.Position.X,
            (float)point.Position.Y,
            tab.Buffer.Rows,
            tab.Buffer.Columns);

        if (tab.IsConnected && tab.Buffer.MouseTrackingMode > 0 && !shift)
        {
            ClearSelection();
            var button = props.IsLeftButtonPressed ? 0
                : props.IsMiddleButtonPressed ? 1
                : props.IsRightButtonPressed ? 2
                : -1;

            if (button >= 0)
            {
                _pressedMouseButton = button;
                _lastReportedMouseCell = cell;
                e.Pointer.Capture(this);
                SendMouseSequence(tab, button, cell.Col, cell.Row, pressed: true);
            }
            return;
        }

        if (props.IsRightButtonPressed)
        {
            ClearSelection();
            RequestRedraw(immediate: true);

            if (tab.IsConnected && ClipboardService is not null)
            {
                var text = await ClipboardService.GetTextAsync();
                if (!string.IsNullOrEmpty(text))
                {
                    tab.SendPaste(text);
                }
            }

            Focus();
            return;
        }

        if (props.IsLeftButtonPressed)
        {
            var ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control);
            if (ctrl)
            {
                var link = tab.Buffer.GetHyperlinkSpanAt(cell.Row, cell.Col, tab.ScrollOffset);
                if (link is { } span && Uri.TryCreate(span.Uri, UriKind.Absolute, out var uri))
                {
                    var topLevel = TopLevel.GetTopLevel(this);
                    if (topLevel is not null)
                    {
                        _ = topLevel.Launcher.LaunchUriAsync(uri);
                    }
                    return;
                }
            }

            var now = Environment.TickCount64;
            if (now - _lastClickTickMs <= MultiClickThresholdMs && _lastClickCell == cell)
            {
                _clickCount = Math.Min(3, _clickCount + 1);
            }
            else
            {
                _clickCount = 1;
            }
            _lastClickTickMs = now;
            _lastClickCell = cell;

            if (_clickCount == 2)
            {
                var (startCol, endCol) = tab.Buffer.GetWordBoundsAt(cell.Row, cell.Col, tab.ScrollOffset);
                _isDraggingSelection = false;
                _selectionStart = (cell.Row, startCol);
                _selectionEnd = (cell.Row, endCol);
                RequestRedraw(immediate: true);
                var selected = tab.Buffer.GetSelectedText(cell.Row, startCol, cell.Row, endCol, tab.ScrollOffset);
                var gen = Interlocked.Increment(ref _selectionGeneration);
                _ = CopySelectionAndFlashClearAsync(selected, gen);
                return;
            }

            if (_clickCount == 3)
            {
                var (startCol, endCol) = tab.Buffer.GetLineBoundsAt(cell.Row, tab.ScrollOffset);
                _isDraggingSelection = false;
                _selectionStart = (cell.Row, startCol);
                _selectionEnd = (cell.Row, endCol);
                RequestRedraw(immediate: true);
                var selected = tab.Buffer.GetSelectedText(cell.Row, startCol, cell.Row, endCol, tab.ScrollOffset);
                var gen = Interlocked.Increment(ref _selectionGeneration);
                _ = CopySelectionAndFlashClearAsync(selected, gen);
                return;
            }

            Interlocked.Increment(ref _selectionGeneration);
            _isDraggingSelection = true;
            _selectionStart = cell;
            _selectionEnd = cell;
            e.Pointer.Capture(this);
            RequestRedraw(immediate: true);
        }
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);

        if (Tab is not { ShowTerminalView: true } tab)
        {
            return;
        }

        var point = e.GetCurrentPoint(this);
        var cell = _renderer.HitTestCell(
            (float)point.Position.X,
            (float)point.Position.Y,
            tab.Buffer.Rows,
            tab.Buffer.Columns);

        if (_isDraggingSelection)
        {
            e.Handled = true;
            if (_selectionEnd != cell)
            {
                _selectionEnd = cell;
                RequestRedraw(immediate: true);
            }
            return;
        }

        // OSC 8 hyperlink hover underline when holding Ctrl
        var nextHover = e.KeyModifiers.HasFlag(KeyModifiers.Control)
            ? tab.Buffer.GetHyperlinkSpanAt(cell.Row, cell.Col, tab.ScrollOffset)
            : null;
        if (nextHover != _hoveredHyperlink)
        {
            _hoveredHyperlink = nextHover;
            Cursor = new Cursor(nextHover is not null ? StandardCursorType.Hand : StandardCursorType.Ibeam);
            RequestRedraw(immediate: true);
        }

        var tracking = tab.Buffer.MouseTrackingMode;
        if (tab.IsConnected && tracking >= 1002 && !e.KeyModifiers.HasFlag(KeyModifiers.Shift))
        {
            if (_lastReportedMouseCell == cell)
            {
                return;
            }

            if (_pressedMouseButton >= 0)
            {
                _lastReportedMouseCell = cell;
                SendMouseSequence(tab, _pressedMouseButton + 32, cell.Col, cell.Row, pressed: true);
            }
            else if (tracking == 1003)
            {
                _lastReportedMouseCell = cell;
                SendMouseSequence(tab, 3 + 32, cell.Col, cell.Row, pressed: true);
            }
        }
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        e.Handled = true;

        var wasDragging = _isDraggingSelection;
        var selStart = _selectionStart;
        var pressedButton = _pressedMouseButton;
        _isDraggingSelection = false;
        _pressedMouseButton = -1;
        _lastReportedMouseCell = null;

        if (e.Pointer.Captured == this)
        {
            e.Pointer.Capture(null);
        }

        if (Tab is not { ShowTerminalView: true } tab)
        {
            if (wasDragging)
            {
                ClearSelection();
                RequestRedraw(immediate: true);
            }
            Focus();
            return;
        }

        var point = e.GetCurrentPoint(this);
        var cell = _renderer.HitTestCell(
            (float)point.Position.X,
            (float)point.Position.Y,
            tab.Buffer.Rows,
            tab.Buffer.Columns);

        if (wasDragging)
        {
            if (selStart is { } s && s != cell)
            {
                _selectionEnd = cell;
                RequestRedraw(immediate: true);

                var selected = tab.Buffer.GetSelectedText(s.Row, s.Col, cell.Row, cell.Col, tab.ScrollOffset);
                var generation = Volatile.Read(ref _selectionGeneration);
                _ = CopySelectionAndFlashClearAsync(selected, generation);
            }
            else
            {
                ClearSelection();
                RequestRedraw(immediate: true);
            }

            Focus();
            return;
        }

        if (pressedButton >= 0 && tab.IsConnected && tab.Buffer.MouseTrackingMode > 0)
        {
            SendMouseSequence(tab, pressedButton, cell.Col, cell.Row, pressed: false);
        }

        Focus();
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        if (_hoveredHyperlink is not null)
        {
            _hoveredHyperlink = null;
            Cursor = new Cursor(StandardCursorType.Ibeam);
            RequestRedraw(immediate: true);
        }
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        AbortPointerInteraction();
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);

        if (Tab is not { ShowTerminalView: true } tab)
        {
            return;
        }

        var dy = e.Delta.Y;
        if (Math.Abs(dy) < 0.001)
        {
            return;
        }

        var shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        if (tab.IsConnected && tab.Buffer.MouseTrackingMode > 0 && !shift)
        {
            var point = e.GetCurrentPoint(this);
            var cell = _renderer.HitTestCell(
                (float)point.Position.X,
                (float)point.Position.Y,
                tab.Buffer.Rows,
                tab.Buffer.Columns);
            var button = dy > 0 ? 64 : 65;
            SendMouseSequence(tab, button, cell.Col, cell.Row, pressed: true);
            e.Handled = true;
            return;
        }

        if (!tab.Buffer.IsAlternateScreen)
        {
            var lines = (int)Math.Round(dy * 3);
            if (lines == 0)
            {
                lines = dy > 0 ? 1 : -1;
            }
            tab.ScrollBy(lines);
            e.Handled = true;
        }
    }

    private void OnTextInputMethodClientRequested(TerminalViewportControl sender, TextInputMethodClientRequestedEventArgs e)
    {
        e.Client = _imClient;
    }

    private void OnMetricsMeasured(float _, float __)
    {
        Dispatcher.UIThread.Post(() =>
        {
            UpdateTerminalDimensions();
            RequestRedraw(immediate: true);
        });
    }

    private void AttachToTab(SshTabViewModel? tab)
    {
        if (ReferenceEquals(_observedTab, tab))
        {
            return;
        }

        DetachFromTab();
        _observedTab = tab;

        if (_observedTab is not null)
        {
            _observedTab.TerminalOutputUpdated += OnTerminalOutputUpdated;
            _observedTab.SearchStateChanged += OnSearchStateChanged;
            _observedTab.PropertyChanged += OnObservedTabPropertyChanged;
            _observedBuffer = _observedTab.Buffer;
            _observedBuffer.SynchronizedOutputEnded += OnSynchronizedOutputEnded;
        }
    }

    private void DetachFromTab()
    {
        if (_observedBuffer is not null)
        {
            _observedBuffer.SynchronizedOutputEnded -= OnSynchronizedOutputEnded;
            _observedBuffer = null;
        }

        if (_hoveredHyperlink is not null)
        {
            _hoveredHyperlink = null;
            Cursor = new Cursor(StandardCursorType.Ibeam);
        }

        if (_observedTab is null)
        {
            return;
        }

        _observedTab.TerminalOutputUpdated -= OnTerminalOutputUpdated;
        _observedTab.SearchStateChanged -= OnSearchStateChanged;
        _observedTab.PropertyChanged -= OnObservedTabPropertyChanged;
        _observedTab = null;
    }

    private void OnSearchStateChanged(object? sender, EventArgs e)
    {
        RequestRedraw(immediate: true);
    }

    private void OnSynchronizedOutputEnded()
    {
        RequestRedraw(immediate: true);
    }

    private void OnTerminalOutputUpdated(object? sender, EventArgs e)
    {
        RequestRedraw(immediate: false);
    }

    private void OnObservedTabPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(SshTabViewModel.ShowTerminalView) or nameof(SshTabViewModel.State) &&
            sender is SshTabViewModel { ShowTerminalView: true })
        {
            UpdateTerminalDimensions();
            RequestRedraw(immediate: true);
        }
    }

    private void UpdateTerminalDimensions()
    {
        var width = Bounds.Width;
        var height = Bounds.Height;
        if (width <= 50 || height <= 50)
        {
            return;
        }

        _renderer.EnsureMetrics();
        var usableWidth = Math.Max(40d, width - _renderer.PaddingX * 2d);
        var usableHeight = Math.Max(20d, height - _renderer.PaddingY * 2d);

        var cols = (uint)Math.Clamp((int)Math.Floor(usableWidth / Math.Max(1f, _renderer.CellWidth)), 20, 400);
        var rows = (uint)Math.Clamp((int)Math.Floor(usableHeight / Math.Max(1f, _renderer.CellHeight)), 5, 200);
        Tab?.Buffer.SetPixelMetrics(
            (int)Math.Round(width),
            (int)Math.Round(height),
            Math.Max(1, (int)MathF.Round(_renderer.CellWidth)),
            Math.Max(1, (int)MathF.Round(_renderer.CellHeight)));
        Tab?.ResizeTerminal(cols, rows, (uint)width, (uint)height);
    }

    private async Task DelayedFlushAsync(int waitMs)
    {
        try
        {
            await Task.Delay(waitMs).ConfigureAwait(false);
            Dispatcher.UIThread.Post(RunFlushCycle, DispatcherPriority.Render);
        }
        catch
        {
            Interlocked.Exchange(ref _redrawQueued, 0);
        }
    }

    /// <summary>
    /// Releases owned native Skia fonts, paints, and typeface handles when closing the window.
    /// </summary>
    public void DisposeRenderer()
    {
        _renderer.MetricsMeasured -= OnMetricsMeasured;
        _renderer.Dispose();
    }

    private void RunFlushCycle()
    {
        try
        {
            Interlocked.Exchange(ref _redrawDirty, 0);
            Volatile.Write(ref _lastRedrawTickMs, Environment.TickCount64);
            InvalidateVisual();
        }
        finally
        {
            Interlocked.Exchange(ref _redrawQueued, 0);
        }

        if (Volatile.Read(ref _redrawDirty) != 0)
        {
            RequestRedraw(immediate: false);
        }
    }

    private void AbortPointerInteraction()
    {
        var wasDragging = _isDraggingSelection;
        var pressedButton = _pressedMouseButton;
        var lastCell = _lastReportedMouseCell;

        _isDraggingSelection = false;
        _pressedMouseButton = -1;
        _lastReportedMouseCell = null;

        if (wasDragging)
        {
            ClearSelection();
            RequestRedraw(immediate: true);
        }

        if (pressedButton >= 0
            && Tab is { ShowTerminalView: true, IsConnected: true } tab
            && tab.Buffer.MouseTrackingMode > 0)
        {
            var cell = lastCell ?? (0, 0);
            SendMouseSequence(tab, pressedButton, cell.Col, cell.Row, pressed: false);
        }
    }

    private async Task CopySelectionAndFlashClearAsync(string selected, int generation)
    {
        if (!string.IsNullOrEmpty(selected) && ClipboardService is not null)
        {
            await ClipboardService.SetTextAsync(selected);
        }

        await Task.Delay(220);

        if (Volatile.Read(ref _selectionGeneration) == generation)
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (Volatile.Read(ref _selectionGeneration) == generation)
                {
                    ClearSelection();
                    RequestRedraw(immediate: true);
                }
            });
        }
    }

    private bool ClearSelection()
    {
        Interlocked.Increment(ref _selectionGeneration);
        if (_selectionStart is null && _selectionEnd is null)
        {
            return false;
        }

        _selectionStart = null;
        _selectionEnd = null;
        return true;
    }

    private static void SendMouseSequence(SshTabViewModel tab, int buttonCode, int col, int row, bool pressed)
    {
        tab.SendRawInput(TerminalInputEncoder.EncodeMouseSequence(buttonCode, col, row, pressed, tab.Buffer.SgrMouseMode));
    }

    private static TerminalKey MapTerminalKey(Key key) => key switch
    {
        Key.Enter => TerminalKey.Enter,
        Key.Back => TerminalKey.Back,
        Key.Tab => TerminalKey.Tab,
        Key.Escape => TerminalKey.Escape,
        Key.Space => TerminalKey.Space,
        Key.Up => TerminalKey.Up,
        Key.Down => TerminalKey.Down,
        Key.Right => TerminalKey.Right,
        Key.Left => TerminalKey.Left,
        Key.Home => TerminalKey.Home,
        Key.End => TerminalKey.End,
        Key.Insert => TerminalKey.Insert,
        Key.Delete => TerminalKey.Delete,
        Key.PageUp => TerminalKey.PageUp,
        Key.PageDown => TerminalKey.PageDown,
        Key.F1 => TerminalKey.F1,
        Key.F2 => TerminalKey.F2,
        Key.F3 => TerminalKey.F3,
        Key.F4 => TerminalKey.F4,
        Key.F5 => TerminalKey.F5,
        Key.F6 => TerminalKey.F6,
        Key.F7 => TerminalKey.F7,
        Key.F8 => TerminalKey.F8,
        Key.F9 => TerminalKey.F9,
        Key.F10 => TerminalKey.F10,
        Key.F11 => TerminalKey.F11,
        Key.F12 => TerminalKey.F12,
        _ => TerminalKey.None
    };

    private sealed class TerminalDrawOperation : ICustomDrawOperation
    {
        private readonly TerminalSkiaRenderer _renderer;
        private readonly TerminalRenderSnapshot? _snapshot;
        private readonly (int Row, int Col)? _selStart;
        private readonly (int Row, int Col)? _selEnd;
        private readonly IReadOnlyList<TerminalSearchMatch>? _searchMatches;
        private readonly int _activeSearchMatchIndex;
        private readonly TerminalHyperlinkSpan? _hoveredHyperlink;

        public TerminalDrawOperation(
            Rect bounds,
            TerminalSkiaRenderer renderer,
            TerminalRenderSnapshot? snapshot,
            (int Row, int Col)? selStart,
            (int Row, int Col)? selEnd,
            IReadOnlyList<TerminalSearchMatch>? searchMatches,
            int activeSearchMatchIndex,
            TerminalHyperlinkSpan? hoveredHyperlink)
        {
            Bounds = bounds;
            _renderer = renderer;
            _snapshot = snapshot;
            _selStart = selStart;
            _selEnd = selEnd;
            _searchMatches = searchMatches;
            _activeSearchMatchIndex = activeSearchMatchIndex;
            _hoveredHyperlink = hoveredHyperlink;
        }

        public Rect Bounds { get; }

        public void Dispose()
        {
        }

        public bool HitTest(Point p) => Bounds.Contains(p);

        public bool Equals(ICustomDrawOperation? other) => false;

        public void Render(ImmediateDrawingContext context)
        {
            var leaseFeature = context.TryGetFeature<ISkiaSharpApiLeaseFeature>();
            if (leaseFeature is null)
            {
                return;
            }

            using var lease = leaseFeature.Lease();
            var canvas = lease.SkCanvas;
            if (canvas is null)
            {
                return;
            }

            canvas.Save();
            _renderer.Draw(
                canvas,
                (float)Bounds.Width,
                (float)Bounds.Height,
                _snapshot,
                _selStart,
                _selEnd,
                _searchMatches,
                _activeSearchMatchIndex,
                _hoveredHyperlink);
            canvas.Restore();
        }
    }

    private sealed class TerminalInputMethodClient : TextInputMethodClient
    {
        private readonly TerminalViewportControl _owner;

        public TerminalInputMethodClient(TerminalViewportControl owner)
        {
            _owner = owner;
        }

        public override Visual TextViewVisual => _owner;

        public override bool SupportsPreedit => false;

        public override bool SupportsSurroundingText => false;

        public override string SurroundingText => string.Empty;

        public override Rect CursorRectangle => new(0, 0, _owner._renderer.CellWidth, _owner._renderer.CellHeight);

        public override TextSelection Selection { get; set; }
    }
}
