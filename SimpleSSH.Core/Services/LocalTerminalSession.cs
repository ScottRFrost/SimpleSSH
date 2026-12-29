using System.Buffers;
using System.Text;
using SimpleSSH.Core.Models;
using SimpleSSH.Core.Terminal;

namespace SimpleSSH.Core.Services;

/// <summary>
/// Manages a local pseudo-terminal shell process and feeds its ANSI output into <see cref="TerminalBuffer"/>.
/// </summary>
public sealed class LocalTerminalSession : IDisposable
{
    private readonly Decoder _utf8Decoder = Encoding.UTF8.GetDecoder();
    private readonly TerminalBuffer _buffer = new();
    private readonly Lock _writeSync = new();

    private LocalPtyProcess? _pty;
    private CancellationTokenSource? _readCts;
    private Task? _readTask;
    private uint _viewportCols;
    private uint _viewportRows;
    private int _scrollOffset;
    private volatile SessionState _state = SessionState.Disconnected;
    private bool _disposed;

    public LocalTerminalSession()
    {
        _buffer.ResponseGenerated += OnTerminalResponseGenerated;
    }

    public TerminalBuffer Buffer => _buffer;

    public SessionState State => _state;

    public string ShellLabel { get; private set; } = "Local PTY";

    public int ScrollOffset
    {
        get => _scrollOffset;
        set => _scrollOffset = Math.Clamp(value, 0, _buffer.ScrollbackCount);
    }

    public event EventHandler? OutputUpdated;

    public event EventHandler<(SessionState State, string ErrorMessage)>? StateChanged;

    public event EventHandler<string>? BannerChanged;

    public string GetPlainText() => _buffer.GetPlainText();

    public void UpdateTerminalOptions(TerminalFeatureOptions options) => _buffer.UpdateOptions(options);

    public void SendOsc52ClipboardResponse(string selection, string text)
    {
        if (_state == SessionState.Connected)
        {
            WriteToPty(TerminalInputEncoder.EncodeOsc52ClipboardResponse(selection, text));
        }
    }

    public async Task StartAsync(string shellCommand, string? arguments, uint defaultCols, uint defaultRows)
    {
        await StopAsync(emitStateChange: false);

        var cols = _viewportCols >= 20 ? _viewportCols : Math.Clamp(defaultCols, 20u, 400u);
        var rows = _viewportRows >= 5 ? _viewportRows : Math.Clamp(defaultRows, 5u, 200u);

        _buffer.Resize((int)cols, (int)rows);
        Clear();

        var effectiveCommand = string.IsNullOrWhiteSpace(shellCommand)
            ? LocalShellDefaults.GetDefaultShellCommand()
            : shellCommand.Trim();
        var workDir = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrWhiteSpace(workDir) || !Directory.Exists(workDir))
        {
            workDir = Environment.CurrentDirectory;
        }

        _state = SessionState.Connecting;
        StateChanged?.Invoke(this, (SessionState.Connecting, string.Empty));
        ShellLabel = LocalShellDefaults.GetShellDisplayName(effectiveCommand);
        BannerChanged?.Invoke(this, "Local PTY");

        try
        {
            var pty = LocalPtyProcess.Start(effectiveCommand, arguments, (ushort)cols, (ushort)rows, workDir);
            _pty = pty;
            pty.Exited += OnPtyExited;

            _readCts = new CancellationTokenSource();
            _readTask = Task.Run(() => ReadLoopAsync(pty, _readCts.Token));

            _state = SessionState.Connected;
            StateChanged?.Invoke(this, (SessionState.Connected, string.Empty));
        }
        catch (Exception ex)
        {
            _state = SessionState.Error;
            AppendLine($"\n[Error launching local shell '{effectiveCommand}': {ex.Message}]");
            StateChanged?.Invoke(this, (SessionState.Error, ex.Message));
        }
    }

    public Task<string> StopAsync(bool emitStateChange = true)
    {
        return Task.Run(() =>
        {
            var pty = Interlocked.Exchange(ref _pty, null);
            var cts = Interlocked.Exchange(ref _readCts, null);

            try { cts?.Cancel(); } catch { }

            if (pty is not null)
            {
                pty.Exited -= OnPtyExited;
                pty.Dispose();
            }

            try { cts?.Dispose(); } catch { }

            if (_state != SessionState.Disconnected)
            {
                _state = SessionState.Disconnected;
                if (emitStateChange)
                {
                    StateChanged?.Invoke(this, (SessionState.Disconnected, string.Empty));
                }
            }

            return "[Local shell stopped]";
        });
    }

    public void Resize(uint cols, uint rows, uint widthPx, uint heightPx)
    {
        var clampedCols = Math.Clamp(cols, 20u, 400u);
        var clampedRows = Math.Clamp(rows, 5u, 200u);
        var changed = _viewportCols != clampedCols || _viewportRows != clampedRows;

        _viewportCols = clampedCols;
        _viewportRows = clampedRows;

        _buffer.Resize((int)clampedCols, (int)clampedRows);
        if (changed)
        {
            OutputUpdated?.Invoke(this, EventArgs.Empty);
        }

        _pty?.Resize((ushort)clampedCols, (ushort)clampedRows);
    }

    public void SendRawInput(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        if (_scrollOffset != 0)
        {
            _scrollOffset = 0;
            OutputUpdated?.Invoke(this, EventArgs.Empty);
        }

        WriteToPty(text);
    }

    public void SendPaste(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        SendRawInput(TerminalInputEncoder.EncodePaste(text, _buffer.BracketedPasteMode));
    }

    public void ScrollBy(int deltaLines)
    {
        var max = _buffer.ScrollbackCount;
        var next = Math.Clamp(_scrollOffset + deltaLines, 0, max);
        if (next != _scrollOffset)
        {
            _scrollOffset = next;
            OutputUpdated?.Invoke(this, EventArgs.Empty);
        }
    }

    public void Clear()
    {
        _utf8Decoder.Reset();
        _scrollOffset = 0;
        _buffer.Clear();
        OutputUpdated?.Invoke(this, EventArgs.Empty);
    }

    public void AppendLine(string line)
    {
        _buffer.AppendLine(line);
        OutputUpdated?.Invoke(this, EventArgs.Empty);
    }

    private void OnTerminalResponseGenerated(string response)
    {
        WriteToPty(response);
    }

    private void WriteToPty(string text)
    {
        var pty = _pty;
        if (pty is null || _state != SessionState.Connected)
        {
            return;
        }

        var byteCount = Encoding.UTF8.GetByteCount(text);
        var rented = ArrayPool<byte>.Shared.Rent(byteCount);
        try
        {
            var encodedLength = Encoding.UTF8.GetBytes(text, rented);
            lock (_writeSync)
            {
                pty.InputStream.Write(rented, 0, encodedLength);
                pty.InputStream.Flush();
            }
        }
        catch
        {
            // Ignore write races while shell closes.
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private void ReadLoopAsync(LocalPtyProcess pty, CancellationToken ct)
    {
        var byteBuffer = new byte[4096];
        var charBuffer = new char[8192];

        try
        {
            while (!ct.IsCancellationRequested)
            {
                var bytesRead = pty.OutputStream.Read(byteBuffer, 0, byteBuffer.Length);
                if (bytesRead <= 0)
                {
                    break;
                }

                var charsDecoded = _utf8Decoder.GetChars(byteBuffer, 0, bytesRead, charBuffer, 0, flush: false);
                if (charsDecoded > 0)
                {
                    _buffer.Append(charBuffer.AsSpan(0, charsDecoded));
                    if (_scrollOffset > 0)
                    {
                        _scrollOffset = Math.Min(_scrollOffset, _buffer.ScrollbackCount);
                    }
                    OutputUpdated?.Invoke(this, EventArgs.Empty);
                }
            }
        }
        catch
        {
            // Stream closed on exit/dispose.
        }
    }

    private void OnPtyExited(object? sender, EventArgs e)
    {
        if (_disposed || !ReferenceEquals(_pty, sender))
        {
            return;
        }

        _state = SessionState.Disconnected;
        AppendLine("\n[Local shell exited]");
        StateChanged?.Invoke(this, (SessionState.Disconnected, string.Empty));
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _buffer.ResponseGenerated -= OnTerminalResponseGenerated;
        _ = StopAsync(emitStateChange: false);
        GC.SuppressFinalize(this);
    }
}
