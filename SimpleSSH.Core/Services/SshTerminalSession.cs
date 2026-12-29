using System.Buffers;
using System.Net.Sockets;
using System.Text;
using Renci.SshNet;
using Renci.SshNet.Common;
using SimpleSSH.Core.Models;
using SimpleSSH.Core.Terminal;

namespace SimpleSSH.Core.Services;

/// <summary>
/// Manages the non-UI SSH ShellStream, PTY sizing, UTF-8 decoding, password prompt detection,
/// and TerminalBuffer lifecycle for a single terminal tab.
/// </summary>
public sealed class SshTerminalSession : IDisposable
{
    private readonly SshConnectionManager _connectionManager;
    private readonly Decoder _utf8Decoder = Encoding.UTF8.GetDecoder();
    private readonly TerminalBuffer _buffer = new();
    private readonly Lock _readSync = new();
    private readonly Lock _writeSync = new();

    private SharedSshConnection? _sharedConnection;
    private SshConnectionProfile? _lastEffectiveProfile;
    private string? _activeConnectionKey;
    private string? _profileFallbackPassword;
    private ShellStream? _shellStream;
    private CancellationTokenSource? _connectCts;
    private uint _viewportCols;
    private uint _viewportRows;
    private uint _viewportWidthPx;
    private uint _viewportHeightPx;
    private int _scrollOffset;
    private volatile SessionState _state = SessionState.Disconnected;
    private volatile bool _isPasswordPromptDetected;
    private volatile bool _isColonPromptCandidate;
    private volatile bool _userTypedDuringCandidate;
    private int _noEchoProbeGeneration;
    private bool _disposed;

    public SshTerminalSession(SshConnectionManager connectionManager, Guid terminalId)
    {
        _connectionManager = connectionManager;
        TerminalId = terminalId;
        _buffer.ResponseGenerated += OnTerminalResponseGenerated;
    }

    public Guid TerminalId { get; }

    public TerminalBuffer Buffer => _buffer;

    public SessionState State => _state;

    public string ServerBanner { get; private set; } = "SSH-2.0";

    public string? ActiveConnectionKey => _activeConnectionKey;

    public bool IsPasswordPromptDetected => _isPasswordPromptDetected;

    public bool HasSessionPassword =>
        _state == SessionState.Connected && !string.IsNullOrEmpty(GetSessionPassword());

    public int ScrollOffset
    {
        get => _scrollOffset;
        set => _scrollOffset = Math.Clamp(value, 0, _buffer.ScrollbackCount);
    }

    public event EventHandler? OutputUpdated;

    public event EventHandler<(SessionState State, string ErrorMessage)>? StateChanged;

    public event EventHandler<string>? BannerChanged;

    public event EventHandler? PasswordPromptStateChanged;

    public string? GetSessionPassword()
    {
        var cached = _connectionManager.GetCachedSessionPassword(_activeConnectionKey);
        if (!string.IsNullOrEmpty(cached))
        {
            return cached;
        }

        return string.IsNullOrEmpty(_profileFallbackPassword) ? null : _profileFallbackPassword;
    }

    public string GetPlainText() => _buffer.GetPlainText();

    public void UpdateTerminalOptions(TerminalFeatureOptions options) => _buffer.UpdateOptions(options);

    public void SendOsc52ClipboardResponse(string selection, string text)
    {
        if (_state == SessionState.Connected)
        {
            WriteToShellStream(TerminalInputEncoder.EncodeOsc52ClipboardResponse(selection, text));
        }
    }

    public void Resize(uint cols, uint rows, uint widthPx, uint heightPx)
    {
        var clampedCols = Math.Clamp(cols, 20u, 400u);
        var clampedRows = Math.Clamp(rows, 5u, 200u);
        var clampedWidth = Math.Clamp(widthPx, 100u, 7680u);
        var clampedHeight = Math.Clamp(heightPx, 100u, 4320u);

        var gridChanged = _viewportCols != clampedCols || _viewportRows != clampedRows;

        _viewportCols = clampedCols;
        _viewportRows = clampedRows;
        _viewportWidthPx = clampedWidth;
        _viewportHeightPx = clampedHeight;

        if (_lastEffectiveProfile is { } savedProfile)
        {
            savedProfile.Columns = (int)clampedCols;
            savedProfile.Rows = (int)clampedRows;
            savedProfile.TerminalWidthPixels = (int)clampedWidth;
            savedProfile.TerminalHeightPixels = (int)clampedHeight;
        }

        _buffer.Resize((int)clampedCols, (int)clampedRows);
        if (gridChanged)
        {
            OutputUpdated?.Invoke(this, EventArgs.Empty);
        }

        var stream = _shellStream;
        if (stream is null || _state != SessionState.Connected)
        {
            return;
        }

        try
        {
            stream.ChangeWindowSize(clampedCols, clampedRows, clampedWidth, clampedHeight);
        }
        catch
        {
            // Ignore resize errors if the remote channel closed concurrently.
        }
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

        // Submitting line / canceling resets prompt state; printable typing at a colon candidate probes for no-echo.
        if (text.Contains('\r') || text.Contains('\n') || text.Contains('\x03') || text.Contains('\x04'))
        {
            ClearPasswordPromptState();
        }
        else if (_isColonPromptCandidate && !_isPasswordPromptDetected && !char.IsControl(text[0]))
        {
            var gen = Interlocked.Increment(ref _noEchoProbeGeneration);
            var ctx = _buffer.CapturePromptContext();
            _ = ProbeNoEchoAsync(gen, ctx.CursorRow, ctx.CursorCol);
        }

        WriteToShellStream(text);
    }

    public bool FillSessionPassword()
    {
        if (_state != SessionState.Connected)
        {
            return false;
        }

        var password = GetSessionPassword();
        if (string.IsNullOrEmpty(password))
        {
            return false;
        }

        var hadTypedChars = _userTypedDuringCandidate;
        ClearPasswordPromptState();

        var payload = hadTypedChars
            ? $"\x15{password}\r"
            : $"{password}\r";
        WriteToShellStream(payload);
        return true;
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
        ClearPasswordPromptState();
        OutputUpdated?.Invoke(this, EventArgs.Empty);
    }

    public void AppendLine(string line)
    {
        _buffer.AppendLine(line);
        OutputUpdated?.Invoke(this, EventArgs.Empty);
    }

    public void CancelPendingConnect()
    {
        _connectCts?.Cancel();
    }

    public async Task ConnectAsync(
        SshConnectionProfile effectiveProfile,
        Func<AuthPromptRequest, CancellationToken, Task<string?>> promptCallback)
    {
        await DisconnectAsync(emitStateChange: false);

        _profileFallbackPassword = string.IsNullOrEmpty(effectiveProfile.SavedPassword)
            ? null
            : effectiveProfile.SavedPassword;

        if (_viewportCols >= 20 && _viewportRows >= 5)
        {
            effectiveProfile.Columns = (int)_viewportCols;
            effectiveProfile.Rows = (int)_viewportRows;
            effectiveProfile.TerminalWidthPixels = (int)_viewportWidthPx;
            effectiveProfile.TerminalHeightPixels = (int)_viewportHeightPx;
        }

        _buffer.UpdateOptions(effectiveProfile.ToTerminalFeatureOptions());
        _buffer.Resize(effectiveProfile.Columns, effectiveProfile.Rows);
        Clear();

        _state = SessionState.Connecting;
        StateChanged?.Invoke(this, (SessionState.Connecting, string.Empty));

        var trimmedHost = effectiveProfile.Host.Trim();
        var trimmedUser = effectiveProfile.Username.Trim();
        var targetPort = effectiveProfile.Port is > 0 and <= 65535 ? effectiveProfile.Port : 22;
        AppendLine($"Connecting to {trimmedUser}@{trimmedHost}:{targetPort}...");

        var timeoutSeconds = Math.Clamp(effectiveProfile.TimeoutSeconds, 1, 600);
        var mayPromptInteractively =
            (effectiveProfile.UseTotp && string.IsNullOrWhiteSpace(effectiveProfile.TotpSecret)) ||
            effectiveProfile.UseKeyboardInteractive ||
            (effectiveProfile.UsePasswordAuth && string.IsNullOrEmpty(effectiveProfile.SavedPassword));
        var effectiveTimeoutSeconds = mayPromptInteractively ? Math.Max(timeoutSeconds, 120) : timeoutSeconds;
        _connectCts = new CancellationTokenSource(TimeSpan.FromSeconds(effectiveTimeoutSeconds));

        try
        {
            var (connection, stream, reused) = await _connectionManager.AcquireTerminalAsync(
                effectiveProfile,
                TerminalId,
                AppendLine,
                _connectCts.Token,
                promptCallback);

            _sharedConnection = connection;
            _lastEffectiveProfile = effectiveProfile.Clone();
            _activeConnectionKey = connection.Key;
            connection.ConnectionLost += OnSharedConnectionLost;
            connection.ConnectionReconnecting += OnSharedConnectionReconnecting;
            connection.ConnectionReconnected += OnSharedConnectionReconnected;

            ServerBanner = string.IsNullOrWhiteSpace(connection.Client?.ConnectionInfo.ServerVersion)
                ? "SSH-2.0"
                : connection.Client.ConnectionInfo.ServerVersion;
            BannerChanged?.Invoke(this, ServerBanner);

            AppendLine(reused
                ? $"Opened interactive shell on shared SSH connection ({ServerBanner})."
                : $"Connected ({ServerBanner}). Opening interactive shell...");

            _shellStream = stream;
            _state = SessionState.Connected;

            stream.DataReceived += OnShellDataReceived;
            stream.ErrorOccurred += OnShellErrorOccurred;
            stream.Closed += OnShellClosed;

            if (_viewportCols >= 20 && _viewportRows >= 5)
            {
                Resize(_viewportCols, _viewportRows, _viewportWidthPx, _viewportHeightPx);
            }

            // Drain any initial MOTD/prompt bytes that arrived before DataReceived was subscribed.
            DrainShellStream(stream);

            StateChanged?.Invoke(this, (SessionState.Connected, string.Empty));
        }
        catch (OperationCanceledException)
        {
            await ReleaseStreamOnlyAsync();
            var error = $"Connection timed out after {effectiveTimeoutSeconds} seconds.";
            _state = SessionState.Error;
            AppendLine($"\n[Error] {error}");
            StateChanged?.Invoke(this, (SessionState.Error, error));
        }
        catch (Exception ex)
        {
            await ReleaseStreamOnlyAsync();
            _state = SessionState.Error;
            AppendLine($"\n[Error] {ex.Message}");
            StateChanged?.Invoke(this, (SessionState.Error, ex.Message));
        }
        finally
        {
            _connectCts?.Dispose();
            _connectCts = null;
        }
    }

    public async Task<string> DisconnectAsync(bool emitStateChange = true)
    {
        _connectCts?.Cancel();
        ClearPasswordPromptState();
        var note = await ReleaseStreamOnlyAsync();
        _state = SessionState.Disconnected;
        if (emitStateChange)
        {
            StateChanged?.Invoke(this, (SessionState.Disconnected, string.Empty));
        }
        return note;
    }

    private void OnTerminalResponseGenerated(string response)
    {
        WriteToShellStream(response);
    }

    private void WriteToShellStream(string text)
    {
        var stream = _shellStream;
        if (stream is null || _state != SessionState.Connected || string.IsNullOrEmpty(text))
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
                if (_shellStream is not { } activeStream || _state != SessionState.Connected)
                {
                    return;
                }
                activeStream.Write(rented, 0, encodedLength);
                activeStream.Flush();
            }
        }
        catch (Exception ex) when (ex is SshConnectionException or IOException or ObjectDisposedException or SocketException)
        {
            ClearPasswordPromptState();
            if (_sharedConnection is { } conn)
            {
                _connectionManager.NotifyConnectionSuspectedDead(conn, ex.Message);
            }
            else
            {
                _state = SessionState.Error;
                AppendLine($"\n[Input Error] {ex.Message}");
                StateChanged?.Invoke(this, (SessionState.Error, ex.Message));
            }
        }
        catch (Exception ex)
        {
            ClearPasswordPromptState();
            _state = SessionState.Error;
            AppendLine($"\n[Input Error] {ex.Message}");
            StateChanged?.Invoke(this, (SessionState.Error, ex.Message));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    /// <summary>
    /// Drains any currently buffered bytes from <paramref name="stream"/> while <paramref name="hasDataAvailable"/> returns true.
    /// </summary>
    public bool DrainStreamChunks(Stream stream, Func<bool> hasDataAvailable)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(hasDataAvailable);
        return DrainBufferedStreamCore(stream, hasDataAvailable, static () => true);
    }

    private void OnShellDataReceived(object? sender, ShellDataEventArgs e)
    {
        DrainShellStream(sender as ShellStream ?? _shellStream);
    }

    private void DrainShellStream(ShellStream? stream)
    {
        if (stream is null || _disposed)
        {
            return;
        }

        DrainBufferedStreamCore(stream, () => stream.DataAvailable, () => ReferenceEquals(_shellStream, stream));
    }

    private bool DrainBufferedStreamCore(Stream stream, Func<bool> hasDataAvailable, Func<bool> isActive)
    {
        var producedOutput = false;
        byte[]? rentedBytes = null;
        char[]? rentedChars = null;

        lock (_readSync)
        {
            if (_disposed || !isActive())
            {
                return false;
            }

            try
            {
                while (!_disposed && isActive() && hasDataAvailable())
                {
                    rentedBytes ??= ArrayPool<byte>.Shared.Rent(8192);
                    rentedChars ??= ArrayPool<char>.Shared.Rent(Encoding.UTF8.GetMaxCharCount(rentedBytes.Length));

                    var bytesRead = stream.Read(rentedBytes, 0, rentedBytes.Length);
                    if (bytesRead <= 0)
                    {
                        break;
                    }

                    var charCount = _utf8Decoder.GetChars(rentedBytes, 0, bytesRead, rentedChars, 0, flush: false);
                    if (charCount > 0)
                    {
                        _buffer.Append(rentedChars.AsSpan(0, charCount));
                        producedOutput = true;
                    }
                }
            }
            catch (ObjectDisposedException)
            {
                // Ignore races when the stream is torn down concurrently.
            }
            catch (IOException)
            {
                // Ignore stream read errors when closing concurrently.
            }
            catch (InvalidOperationException)
            {
                // Ignore invalid state errors if the underlying channel already closed.
            }
            finally
            {
                if (rentedBytes is not null)
                {
                    ArrayPool<byte>.Shared.Return(rentedBytes);
                }

                if (rentedChars is not null)
                {
                    ArrayPool<char>.Shared.Return(rentedChars);
                }
            }
        }

        if (producedOutput && !_disposed)
        {
            _sharedConnection?.RecordActivity();
            Interlocked.Increment(ref _noEchoProbeGeneration);
            UpdatePasswordPromptDetection();
            OutputUpdated?.Invoke(this, EventArgs.Empty);
        }

        return producedOutput;
    }

    private void UpdatePasswordPromptDetection()
    {
        if (_state != SessionState.Connected)
        {
            ClearPasswordPromptState();
            return;
        }

        var ctx = _buffer.CapturePromptContext();
        var match = PasswordPromptDetector.Analyze(ctx);
        _isColonPromptCandidate = match.IsColonPromptCandidate;

        if (match.IsMatch)
        {
            _userTypedDuringCandidate = false;
            if (!_isPasswordPromptDetected)
            {
                _isPasswordPromptDetected = true;
                PasswordPromptStateChanged?.Invoke(this, EventArgs.Empty);
            }
        }
        else if (_isPasswordPromptDetected)
        {
            _isPasswordPromptDetected = false;
            _userTypedDuringCandidate = false;
            PasswordPromptStateChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private async Task ProbeNoEchoAsync(int expectedGeneration, int origRow, int origCol)
    {
        await Task.Delay(180).ConfigureAwait(false);
        if (_disposed || _state != SessionState.Connected)
        {
            return;
        }

        if (Volatile.Read(ref _noEchoProbeGeneration) != expectedGeneration)
        {
            return;
        }

        var ctx = _buffer.CapturePromptContext();
        if (!ctx.IsAlternateScreen &&
            ctx.CursorRow == origRow &&
            ctx.CursorCol == origCol &&
            _isColonPromptCandidate &&
            !_isPasswordPromptDetected)
        {
            _userTypedDuringCandidate = true;
            _isPasswordPromptDetected = true;
            PasswordPromptStateChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private void ClearPasswordPromptState()
    {
        Interlocked.Increment(ref _noEchoProbeGeneration);
        _isColonPromptCandidate = false;
        _userTypedDuringCandidate = false;
        if (_isPasswordPromptDetected)
        {
            _isPasswordPromptDetected = false;
            PasswordPromptStateChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private void OnShellErrorOccurred(object? sender, ExceptionEventArgs e)
    {
        if (!ReferenceEquals(sender, _shellStream) || _sharedConnection is { IsReconnecting: true })
        {
            return;
        }

        if (_sharedConnection is { } conn && !conn.IsConnected)
        {
            _connectionManager.NotifyConnectionSuspectedDead(conn, e.Exception.Message);
            return;
        }

        AppendLine($"\n[Shell Error] {e.Exception.Message}");
        _ = HandleUnexpectedStreamEndAsync(SessionState.Error, e.Exception.Message);
    }

    private void OnShellClosed(object? sender, EventArgs e)
    {
        if (sender is not ShellStream closedStream || !ReferenceEquals(closedStream, _shellStream) || _sharedConnection is { IsReconnecting: true })
        {
            return;
        }

        _ = HandleShellClosedAsync(closedStream);
    }

    private async Task HandleShellClosedAsync(ShellStream closedStream)
    {
        // SSH.NET fires Session.Disconnected (closing ShellStream) before disposing the socket,
        // so wait briefly to distinguish a transport drop from a clean remote shell exit.
        await Task.Delay(250).ConfigureAwait(false);

        if (_disposed || _sharedConnection is { IsReconnecting: true } || !ReferenceEquals(_shellStream, closedStream))
        {
            return;
        }

        if (_sharedConnection is { } conn && !conn.IsConnected)
        {
            _connectionManager.NotifyConnectionSuspectedDead(conn, "SSH connection closed.");
            return;
        }

        AppendLine($"\r\n[{DateTime.Now:HH:mm:ss}] [Remote shell closed]");
        await HandleUnexpectedStreamEndAsync(SessionState.Disconnected, string.Empty).ConfigureAwait(false);
    }

    private void OnSharedConnectionReconnecting(object? sender, string reason)
    {
        ClearPasswordPromptState();
        var oldStream = Interlocked.Exchange(ref _shellStream, null);
        if (oldStream is not null)
        {
            oldStream.DataReceived -= OnShellDataReceived;
            oldStream.ErrorOccurred -= OnShellErrorOccurred;
            oldStream.Closed -= OnShellClosed;
            try { oldStream.Dispose(); } catch { }
        }

        var detail = string.IsNullOrWhiteSpace(reason) ? "connection lost" : reason;
        AppendLine($"\r\n[{DateTime.Now:HH:mm:ss}] [Connection interrupted: {detail} — reconnecting...]");
    }

    private void OnSharedConnectionReconnected(object? sender, EventArgs e)
    {
        _ = ReopenStreamAfterReconnectAsync();
    }

    private async Task ReopenStreamAfterReconnectAsync()
    {
        if (_disposed || _sharedConnection is not { } conn || _lastEffectiveProfile is not { } baseProfile)
        {
            return;
        }

        var profileCopy = baseProfile.Clone();
        if (_viewportCols >= 20 && _viewportRows >= 5)
        {
            profileCopy.Columns = (int)_viewportCols;
            profileCopy.Rows = (int)_viewportRows;
            profileCopy.TerminalWidthPixels = (int)_viewportWidthPx;
            profileCopy.TerminalHeightPixels = (int)_viewportHeightPx;
        }

        try
        {
            var newStream = await _connectionManager.ReopenTerminalStreamAsync(conn, profileCopy, TerminalId, CancellationToken.None)
                .ConfigureAwait(false);

            if (_disposed || !ReferenceEquals(_sharedConnection, conn))
            {
                try { newStream.Dispose(); } catch { }
                return;
            }

            var previous = Interlocked.Exchange(ref _shellStream, newStream);
            if (previous is not null)
            {
                previous.DataReceived -= OnShellDataReceived;
                previous.ErrorOccurred -= OnShellErrorOccurred;
                previous.Closed -= OnShellClosed;
                try { previous.Dispose(); } catch { }
            }

            _state = SessionState.Connected;
            newStream.DataReceived += OnShellDataReceived;
            newStream.ErrorOccurred += OnShellErrorOccurred;
            newStream.Closed += OnShellClosed;

            if (_viewportCols >= 20 && _viewportRows >= 5)
            {
                Resize(_viewportCols, _viewportRows, _viewportWidthPx, _viewportHeightPx);
            }

            AppendLine($"[{DateTime.Now:HH:mm:ss}] [Reconnected — new shell session opened]");
            DrainShellStream(newStream);
            StateChanged?.Invoke(this, (SessionState.Connected, string.Empty));
        }
        catch (OperationCanceledException)
        {
            // Terminal lease was released concurrently.
        }
        catch (Exception ex)
        {
            if (!_disposed && ReferenceEquals(_sharedConnection, conn))
            {
                _connectionManager.NotifyConnectionSuspectedDead(conn, ex.Message);
            }
        }
    }

    private void OnSharedConnectionLost(object? sender, string reason)
    {
        AppendLine($"\n[SSH Session Lost] {reason}");
        _ = HandleUnexpectedStreamEndAsync(SessionState.Error, reason);
    }

    private async Task HandleUnexpectedStreamEndAsync(SessionState targetState, string errorMessage)
    {
        ClearPasswordPromptState();
        await ReleaseStreamOnlyAsync();
        _state = targetState;
        StateChanged?.Invoke(this, (targetState, errorMessage));
    }

    private Task<string> ReleaseStreamOnlyAsync()
    {
        var stream = Interlocked.Exchange(ref _shellStream, null);
        var conn = Interlocked.Exchange(ref _sharedConnection, null);
        var key = Interlocked.Exchange(ref _activeConnectionKey, null);

        if (conn is not null)
        {
            conn.ConnectionLost -= OnSharedConnectionLost;
            conn.ConnectionReconnecting -= OnSharedConnectionReconnecting;
            conn.ConnectionReconnected -= OnSharedConnectionReconnected;
        }

        if (stream is not null)
        {
            stream.DataReceived -= OnShellDataReceived;
            stream.ErrorOccurred -= OnShellErrorOccurred;
            stream.Closed -= OnShellClosed;
        }

        return _connectionManager.ReleaseTerminalAsync(key, TerminalId, stream);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _buffer.ResponseGenerated -= OnTerminalResponseGenerated;
        _connectCts?.Cancel();
        _connectCts?.Dispose();
        _connectCts = null;

        var stream = Interlocked.Exchange(ref _shellStream, null);
        var conn = Interlocked.Exchange(ref _sharedConnection, null);
        var key = Interlocked.Exchange(ref _activeConnectionKey, null);

        if (conn is not null)
        {
            conn.ConnectionLost -= OnSharedConnectionLost;
            conn.ConnectionReconnecting -= OnSharedConnectionReconnecting;
            conn.ConnectionReconnected -= OnSharedConnectionReconnected;
        }

        if (stream is not null)
        {
            stream.DataReceived -= OnShellDataReceived;
            stream.ErrorOccurred -= OnShellErrorOccurred;
            stream.Closed -= OnShellClosed;
        }

        _ = _connectionManager.ReleaseTerminalAsync(key, TerminalId, stream);
        GC.SuppressFinalize(this);
    }
}
