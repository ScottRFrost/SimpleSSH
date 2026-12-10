using System.Security.Cryptography;
using System.Text;
using Renci.SshNet;
using Renci.SshNet.Common;
using SimpleSSH.Core.Abstractions;
using SimpleSSH.Core.Models;
using SimpleSSH.Core.Security;
using SimpleSSH.Core.Terminal;

namespace SimpleSSH.Core.Services;

/// <summary>
/// Represents a single shared SSH.NET client connection and its active terminal/port-forward leases.
/// </summary>
public sealed class SharedSshConnection
{
    public SharedSshConnection(string key)
    {
        Key = key;
    }

    public string Key { get; }

    public object SyncRoot { get; } = new();

    public SemaphoreSlim ConnectLock { get; } = new(1, 1);

    public SshClient? Client { get; set; }

    public int KeepAliveIntervalSeconds { get; set; } = AppSettings.DefaultKeepAliveIntervalSeconds;

    public string? CachedSessionPassword { get; set; }

    public HashSet<Guid> ActiveTerminalIds { get; } = [];

    public Dictionary<Guid, (ForwardedPort Port, SshPortForwardRule Rule)> ActivePortForwards { get; } = [];

    public bool IsConnected => Client?.IsConnected ?? false;

    public int TotalLeases
    {
        get
        {
            lock (SyncRoot)
            {
                return ActiveTerminalIds.Count + ActivePortForwards.Count;
            }
        }
    }

    public event EventHandler<string>? ConnectionLost;

    internal void RaiseConnectionLost(string reason) => ConnectionLost?.Invoke(this, reason);
}

public sealed class HostKeyDiscoveredEventArgs(
    Guid profileId,
    string host,
    int port,
    string username,
    string fingerprint) : EventArgs
{
    public Guid ProfileId { get; } = profileId;

    public string Host { get; } = host;

    public int Port { get; } = port;

    public string Username { get; } = username;

    public string Fingerprint { get; } = fingerprint;
}

/// <summary>
/// Manages one shared <see cref="SshClient"/> per target server (<c>username@host:port</c>)
/// across all open terminal tabs and active SSH port forwards, and creates SFTP sessions.
/// </summary>
public sealed class SshConnectionManager : IDisposable
{
    public const int DefaultKeepAliveSeconds = AppSettings.DefaultKeepAliveIntervalSeconds;
    public const int MaxKeepAliveSeconds = 3600;
    private static readonly TimeSpan HealthCheckInterval = TimeSpan.FromSeconds(10);

    private readonly IInteractiveAuthPrompter _promptService;
    private readonly IUiDispatcher _uiDispatcher;
    private readonly SshKeyService _keyService;
    private readonly Func<int>? _defaultKeepAliveSecondsProvider;
    private readonly object _poolLock = new();
    private readonly Dictionary<string, SharedSshConnection> _connections = new(StringComparer.OrdinalIgnoreCase);
    private readonly Timer _healthTimer;
    private bool _healthTimerRunning;
    private int _healthCheckInProgress;
    private volatile bool _disposed;
    private Func<Guid, ManagedSshKey?>? _managedKeyResolver;

    public SshConnectionManager(
        IInteractiveAuthPrompter promptService,
        IUiDispatcher uiDispatcher,
        SshKeyService keyService,
        Func<int>? defaultKeepAliveSecondsProvider = null)
    {
        _promptService = promptService;
        _uiDispatcher = uiDispatcher;
        _keyService = keyService;
        _defaultKeepAliveSecondsProvider = defaultKeepAliveSecondsProvider;
        _healthTimer = new Timer(OnHealthCheckTimerTick, null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    public static int NormalizeKeepAliveSeconds(int keepAliveSeconds, int fallbackSeconds = DefaultKeepAliveSeconds)
    {
        var safeFallback = fallbackSeconds <= 0
            ? DefaultKeepAliveSeconds
            : Math.Clamp(fallbackSeconds, 1, MaxKeepAliveSeconds);

        return keepAliveSeconds < 0
            ? safeFallback
            : Math.Clamp(keepAliveSeconds, 0, MaxKeepAliveSeconds);
    }

    public static TimeSpan ResolveKeepAliveInterval(int keepAliveSeconds, int fallbackSeconds = DefaultKeepAliveSeconds)
    {
        var normalized = NormalizeKeepAliveSeconds(keepAliveSeconds, fallbackSeconds);
        return normalized <= 0
            ? Timeout.InfiniteTimeSpan
            : TimeSpan.FromSeconds(normalized);
    }

    private int GetDefaultKeepAliveSeconds() =>
        NormalizeKeepAliveSeconds(_defaultKeepAliveSecondsProvider?.Invoke() ?? DefaultKeepAliveSeconds, DefaultKeepAliveSeconds);

    /// <summary>
    /// Updates the keep-alive timer on an active shared connection for the matching profile, if connected.
    /// </summary>
    public void UpdateConnectionKeepAlive(SshConnectionProfile profile)
    {
        if (string.IsNullOrWhiteSpace(profile.Host) || string.IsNullOrWhiteSpace(profile.Username))
        {
            return;
        }

        var key = BuildKey(profile.Host, profile.Port, profile.Username);
        SharedSshConnection? conn;
        lock (_poolLock)
        {
            _connections.TryGetValue(key, out conn);
        }

        if (conn is not null)
        {
            ApplyKeepAliveToConnection(conn, NormalizeKeepAliveSeconds(profile.KeepAliveIntervalSeconds, GetDefaultKeepAliveSeconds()));
        }
    }

    /// <summary>
    /// Live-updates keep-alive intervals across all currently open shared SSH connections.
    /// </summary>
    public void ApplyKeepAliveIntervals(Func<string, int> resolveSecondsForConnectionKey)
    {
        List<SharedSshConnection> snapshot;
        lock (_poolLock)
        {
            snapshot = _connections.Values.ToList();
        }

        var fallback = GetDefaultKeepAliveSeconds();
        foreach (var conn in snapshot)
        {
            var requested = resolveSecondsForConnectionKey(conn.Key);
            ApplyKeepAliveToConnection(conn, NormalizeKeepAliveSeconds(requested, fallback));
        }
    }

    private static void ApplyKeepAliveToConnection(SharedSshConnection conn, int keepAliveSeconds)
    {
        var normalized = Math.Clamp(keepAliveSeconds, 0, MaxKeepAliveSeconds);
        SshClient? client;
        lock (conn.SyncRoot)
        {
            conn.KeepAliveIntervalSeconds = normalized;
            client = conn.Client;
        }

        if (client is null)
        {
            return;
        }

        try
        {
            if (client.IsConnected)
            {
                client.KeepAliveInterval = ResolveKeepAliveInterval(normalized);
            }
        }
        catch (ObjectDisposedException)
        {
            // Ignore races with concurrent teardown.
        }
        catch
        {
            // Ignore transient timer update issues when disconnecting.
        }
    }

    public event EventHandler? PoolStateChanged;

    public event EventHandler<HostKeyDiscoveredEventArgs>? HostKeyFingerprintDiscovered;

    public void SetManagedKeyResolver(Func<Guid, ManagedSshKey?> resolver)
    {
        _managedKeyResolver = resolver;
    }

    public static string BuildKey(string host, int port, string username)
    {
        var normalizedPort = port is > 0 and <= 65535 ? port : 22;
        return $"{username.Trim()}@{host.Trim().ToLowerInvariant()}:{normalizedPort}";
    }

    public static string FormatNegotiatedAlgorithmsLine(ConnectionInfo info)
    {
        return FormatNegotiatedAlgorithmsLine(
            info.CurrentKeyExchangeAlgorithm,
            info.CurrentClientEncryption,
            info.CurrentServerEncryption,
            info.CurrentHostKeyAlgorithm,
            info.CurrentClientHmacAlgorithm,
            info.CurrentServerHmacAlgorithm,
            info.CurrentClientCompressionAlgorithm,
            info.CurrentServerCompressionAlgorithm);
    }

    public static string FormatNegotiatedAlgorithmsLine(
        string? kex,
        string? clientCipher,
        string? serverCipher,
        string? hostKey,
        string? clientHmac,
        string? serverHmac,
        string? clientCompression,
        string? serverCompression)
    {
        var kexDisplay = string.IsNullOrWhiteSpace(kex) ? "unknown" : kex.Trim();
        var cipherDisplay = FormatDirectionalAlgorithm(clientCipher, serverCipher, "unknown");
        var hostKeyDisplay = string.IsNullOrWhiteSpace(hostKey) ? "unknown" : hostKey.Trim();

        var isAeadCipher = cipherDisplay.Contains("gcm", StringComparison.OrdinalIgnoreCase) ||
                           cipherDisplay.Contains("poly1305", StringComparison.OrdinalIgnoreCase);
        var hmacDisplay = FormatDirectionalAlgorithm(clientHmac, serverHmac, isAeadCipher ? "AEAD" : "none");
        var compressionDisplay = FormatDirectionalAlgorithm(clientCompression, serverCompression, "none");

        var line = $"KEX: {kexDisplay} | Cipher: {cipherDisplay} | HostKey: {hostKeyDisplay} | HMAC: {hmacDisplay} | Compression: {compressionDisplay}";

        if (SshAlgorithmCatalog.IsPostQuantum(kexDisplay) && SshAlgorithmCatalog.IsPostQuantum(hostKeyDisplay))
        {
            var (fgR, fgG, fgB) = TerminalColorPalette.UnpackRgb(TerminalColorPalette.SuccessRgb);
            var (bgR, bgG, bgB) = TerminalColorPalette.UnpackRgb(TerminalColorPalette.SuccessContainerRgb);
            line += $" \x1b[1;38;2;{fgR};{fgG};{fgB};48;2;{bgR};{bgG};{bgB}m PQ \x1b[0m";
        }

        return line;
    }

    public static string FormatHostKeyLine(string hostKeyName, int keyLength, string fingerprint, bool isTrusted)
    {
        var colorRgb = isTrusted ? TerminalColorPalette.SuccessRgb : TerminalColorPalette.ErrorRgb;
        var (r, g, b) = TerminalColorPalette.UnpackRgb(colorRgb);
        var trustText = isTrusted ? "[Trusted]" : "[Untrusted]";
        return $"Host key: {hostKeyName} ({keyLength} bit) {fingerprint} \x1b[38;2;{r};{g};{b}m{trustText}\x1b[0m";
    }

    private static string FormatDirectionalAlgorithm(string? clientToServer, string? serverToClient, string fallback)
    {
        var c2s = string.IsNullOrWhiteSpace(clientToServer) ? null : clientToServer.Trim();
        var s2c = string.IsNullOrWhiteSpace(serverToClient) ? null : serverToClient.Trim();

        if (c2s is null && s2c is null)
        {
            return fallback;
        }

        if (c2s is not null && s2c is not null)
        {
            return string.Equals(c2s, s2c, StringComparison.Ordinal) ? c2s : $"{c2s}/{s2c}";
        }

        return c2s ?? s2c ?? fallback;
    }

    public int ActiveServerConnectionCount
    {
        get
        {
            lock (_poolLock)
            {
                return _connections.Values.Count(c => c.IsConnected);
            }
        }
    }

    public bool IsServerConnected(SshConnectionProfile profile)
    {
        if (string.IsNullOrWhiteSpace(profile.Host) || string.IsNullOrWhiteSpace(profile.Username))
        {
            return false;
        }

        var key = BuildKey(profile.Host, profile.Port, profile.Username);
        lock (_poolLock)
        {
            return _connections.TryGetValue(key, out var conn) && conn.IsConnected;
        }
    }

    public bool IsPortForwardActive(Guid ruleId)
    {
        lock (_poolLock)
        {
            foreach (var conn in _connections.Values)
            {
                lock (conn.SyncRoot)
                {
                    if (conn.ActivePortForwards.TryGetValue(ruleId, out var entry) && entry.Port.IsStarted)
                    {
                        return true;
                    }
                }
            }
        }

        return false;
    }

    public string? GetCachedSessionPassword(string? connectionKey)
    {
        if (string.IsNullOrWhiteSpace(connectionKey))
        {
            return null;
        }

        lock (_poolLock)
        {
            return _connections.TryGetValue(connectionKey, out var conn)
                ? conn.CachedSessionPassword
                : null;
        }
    }

    public async Task<(SharedSshConnection Connection, ShellStream Stream, bool Reused)> AcquireTerminalAsync(
        SshConnectionProfile profile,
        Guid terminalId,
        Action<string>? logCallback,
        CancellationToken cancellationToken,
        Func<AuthPromptRequest, CancellationToken, Task<string?>>? promptCallback = null)
    {
        var key = BuildKey(profile.Host, profile.Port, profile.Username);
        var conn = GetOrCreateConnection(key);

        await conn.ConnectLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var reused = conn.IsConnected;
            if (!reused)
            {
                await EnsureConnectedLockedAsync(conn, profile, logCallback, promptCallback, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                var requestedKeepAlive = NormalizeKeepAliveSeconds(profile.KeepAliveIntervalSeconds, GetDefaultKeepAliveSeconds());
                if (requestedKeepAlive > 0 && (conn.KeepAliveIntervalSeconds <= 0 || requestedKeepAlive < conn.KeepAliveIntervalSeconds))
                {
                    ApplyKeepAliveToConnection(conn, requestedKeepAlive);
                }

                if (conn.Client?.ConnectionInfo is { } existingInfo)
                {
                    logCallback?.Invoke(FormatNegotiatedAlgorithmsLine(existingInfo));
                }
                var banner = string.IsNullOrWhiteSpace(conn.Client?.ConnectionInfo.ServerVersion)
                    ? "SSH-2.0"
                    : conn.Client.ConnectionInfo.ServerVersion;
                logCallback?.Invoke($"Reusing shared SSH connection to {key} ({banner})...");
            }

            if (conn.Client is null || !conn.Client.IsConnected)
            {
                throw new SshConnectionException("SSH connection is not active.");
            }

            lock (conn.SyncRoot)
            {
                conn.ActiveTerminalIds.Add(terminalId);
            }

            try
            {
                var termName = string.IsNullOrWhiteSpace(profile.TerminalName) ? "xterm-256color" : profile.TerminalName;
                var cols = (uint)Math.Clamp(profile.Columns, 20, 500);
                var rows = (uint)Math.Clamp(profile.Rows, 5, 200);
                var widthPx = (uint)Math.Clamp(profile.TerminalWidthPixels, 100, 7680);
                var heightPx = (uint)Math.Clamp(profile.TerminalHeightPixels, 100, 4320);
                var bufferSize = Math.Clamp(profile.ShellBufferSize, 512, 65536);

                var stream = conn.Client.CreateShellStream(termName, cols, rows, widthPx, heightPx, bufferSize);
                PoolStateChanged?.Invoke(this, EventArgs.Empty);
                return (conn, stream, reused);
            }
            catch
            {
                bool shouldCleanup;
                lock (conn.SyncRoot)
                {
                    conn.ActiveTerminalIds.Remove(terminalId);
                    shouldCleanup = conn.ActiveTerminalIds.Count == 0 && conn.ActivePortForwards.Count == 0;
                }

                if (shouldCleanup)
                {
                    RemoveAndDisposeConnection(conn);
                }
                throw;
            }
        }
        finally
        {
            conn.ConnectLock.Release();
        }
    }

    public async Task<SftpClient> AcquireSftpClientAsync(
        SshConnectionProfile profile,
        string? cachedPassword,
        CancellationToken cancellationToken,
        Func<AuthPromptRequest, CancellationToken, Task<string?>>? promptCallback = null)
    {
        var effectiveProfile = profile.Clone();
        if (string.IsNullOrEmpty(effectiveProfile.SavedPassword) && !string.IsNullOrEmpty(cachedPassword))
        {
            effectiveProfile.SavedPassword = cachedPassword;
        }

        var (connectionInfo, authCts, isCanceled, _, getHostKeyBlob) = await PrepareConnectionInfoAsync(
            effectiveProfile,
            logCallback: null,
            promptCallback,
            cancellationToken).ConfigureAwait(false);

        var client = new SftpClient(connectionInfo)
        {
            KeepAliveInterval = ResolveKeepAliveInterval(effectiveProfile.KeepAliveIntervalSeconds, GetDefaultKeepAliveSeconds()),
            OperationTimeout = TimeSpan.FromSeconds(Math.Clamp(effectiveProfile.TimeoutSeconds, 60, 600))
        };

        client.HostKeyReceived += (_, e) => OnHostKeyReceived(effectiveProfile, null, e, getHostKeyBlob);

        try
        {
            await client.ConnectAsync(authCts.Token).ConfigureAwait(false);
            if (!client.IsConnected)
            {
                throw new SshConnectionException("SFTP connection did not complete.");
            }

            return client;
        }
        catch (OperationCanceledException) when (isCanceled())
        {
            try { client.Dispose(); } catch { }
            throw new SshAuthenticationException("Authentication canceled by user.");
        }
        catch
        {
            try { client.Dispose(); } catch { }
            throw;
        }
        finally
        {
            authCts.Dispose();
        }
    }

    public Task<string> ReleaseTerminalAsync(string? connectionKey, Guid terminalId, ShellStream? stream)
    {
        return Task.Run(() =>
        {
            if (stream is not null)
            {
                try { stream.Dispose(); } catch { }
            }

            if (string.IsNullOrWhiteSpace(connectionKey))
            {
                return "[Disconnected]";
            }

            SharedSshConnection? conn;
            lock (_poolLock)
            {
                if (!_connections.TryGetValue(connectionKey, out conn))
                {
                    return "[Disconnected]";
                }
            }

            int remainingTerminals;
            int remainingForwards;
            bool shouldTearDown;

            lock (_poolLock)
            {
                lock (conn.SyncRoot)
                {
                    conn.ActiveTerminalIds.Remove(terminalId);
                    remainingTerminals = conn.ActiveTerminalIds.Count;
                    remainingForwards = conn.ActivePortForwards.Count;
                    shouldTearDown = remainingTerminals == 0 && remainingForwards == 0;
                    if (shouldTearDown)
                    {
                        _connections.Remove(conn.Key);
                    }
                }
            }

            if (shouldTearDown)
            {
                lock (_poolLock)
                {
                    EnsureHealthTimerStateLocked();
                }
                DisposeClient(conn);
                PoolStateChanged?.Invoke(this, EventArgs.Empty);
                return "[SSH connection closed - no remaining terminals or port forwards]";
            }

            PoolStateChanged?.Invoke(this, EventArgs.Empty);
            return $"[Terminal closed - keeping shared SSH connection alive ({remainingTerminals} terminal(s), {remainingForwards} port forward(s) active)]";
        });
    }

    public async Task<(bool Success, string Error)> StartPortForwardAsync(
        SshConnectionProfile profile,
        SshPortForwardRule rule,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(profile.Host) || string.IsNullOrWhiteSpace(profile.Username))
        {
            return (false, "Profile host and username are required to start a port forward.");
        }

        var key = BuildKey(profile.Host, profile.Port, profile.Username);
        var conn = GetOrCreateConnection(key);

        await conn.ConnectLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var reusedConnection = conn.IsConnected;
            if (!reusedConnection)
            {
                _uiDispatcher.Post(() => rule.StatusText = "Connecting...");
                await EnsureConnectedLockedAsync(conn, profile, logCallback: null, promptCallback: null, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                var requestedKeepAlive = NormalizeKeepAliveSeconds(profile.KeepAliveIntervalSeconds, GetDefaultKeepAliveSeconds());
                if (requestedKeepAlive > 0 && (conn.KeepAliveIntervalSeconds <= 0 || requestedKeepAlive < conn.KeepAliveIntervalSeconds))
                {
                    ApplyKeepAliveToConnection(conn, requestedKeepAlive);
                }
            }

            if (conn.Client is null || !conn.Client.IsConnected)
            {
                return (false, "Unable to establish SSH connection for port forwarding.");
            }

            bool alreadyActive = false;
            ForwardedPort? stalePort = null;
            lock (conn.SyncRoot)
            {
                if (conn.ActivePortForwards.TryGetValue(rule.Id, out var existing))
                {
                    if (existing.Port.IsStarted)
                    {
                        alreadyActive = true;
                    }
                    else
                    {
                        stalePort = existing.Port;
                        conn.ActivePortForwards.Remove(rule.Id);
                    }
                }
            }

            if (stalePort is not null)
            {
                try
                {
                    conn.Client.RemoveForwardedPort(stalePort);
                }
                catch { }
                try
                {
                    stalePort.Dispose();
                }
                catch { }
            }

            if (alreadyActive)
            {
                await _uiDispatcher.InvokeAsync(() =>
                {
                    rule.IsProfileConnected = true;
                    rule.IsActive = true;
                    rule.StatusText = "Active";
                }).ConfigureAwait(false);
                PoolStateChanged?.Invoke(this, EventArgs.Empty);
                return (true, string.Empty);
            }

            var boundHost = string.IsNullOrWhiteSpace(rule.BoundHost) ? "127.0.0.1" : rule.BoundHost.Trim();
            var targetHost = string.IsNullOrWhiteSpace(rule.TargetHost) ? "127.0.0.1" : rule.TargetHost.Trim();
            var boundPort = (uint)Math.Clamp(rule.BoundPort, 1, 65535);
            var targetPort = (uint)Math.Clamp(rule.TargetPort, 1, 65535);

            var forwardedPort = CreateConfiguredForwardedPort(conn, rule, boundHost, boundPort, targetHost, targetPort);
            try
            {
                conn.Client.AddForwardedPort(forwardedPort);
                forwardedPort.Start();
            }
            catch (Exception ex) when (reusedConnection && (!conn.IsConnected || ex is SshConnectionException or ObjectDisposedException))
            {
                try
                {
                    conn.Client?.RemoveForwardedPort(forwardedPort);
                }
                catch { }
                try
                {
                    forwardedPort.Dispose();
                }
                catch { }

                _uiDispatcher.Post(() => rule.StatusText = "Reconnecting...");
                await EnsureConnectedLockedAsync(conn, profile, logCallback: null, promptCallback: null, cancellationToken).ConfigureAwait(false);
                if (conn.Client is null || !conn.Client.IsConnected)
                {
                    return (false, "Unable to re-establish SSH connection for port forwarding.");
                }

                forwardedPort = CreateConfiguredForwardedPort(conn, rule, boundHost, boundPort, targetHost, targetPort);
                conn.Client.AddForwardedPort(forwardedPort);
                forwardedPort.Start();
            }

            lock (conn.SyncRoot)
            {
                conn.ActivePortForwards[rule.Id] = (forwardedPort, rule);
            }

            lock (_poolLock)
            {
                EnsureHealthTimerStateLocked();
            }

            await _uiDispatcher.InvokeAsync(() =>
            {
                rule.IsProfileConnected = true;
                rule.IsActive = forwardedPort.IsStarted;
                rule.StatusText = forwardedPort.IsStarted ? "Active" : "Stopped";
            }).ConfigureAwait(false);

            PoolStateChanged?.Invoke(this, EventArgs.Empty);
            return (true, string.Empty);
        }
        catch (Exception ex)
        {
            if (conn.TotalLeases == 0)
            {
                RemoveAndDisposeConnection(conn);
            }

            await _uiDispatcher.InvokeAsync(() =>
            {
                rule.IsActive = false;
                rule.StatusText = $"Error: {ex.Message}";
            }).ConfigureAwait(false);

            PoolStateChanged?.Invoke(this, EventArgs.Empty);
            return (false, ex.Message);
        }
        finally
        {
            conn.ConnectLock.Release();
        }
    }

    public async Task StopPortForwardAsync(SshPortForwardRule rule)
    {
        var (hadPort, stillConnected) = await Task.Run(() =>
        {
            SharedSshConnection? ownerConn = null;
            ForwardedPort? stoppedPort = null;

            lock (_poolLock)
            {
                foreach (var conn in _connections.Values)
                {
                    lock (conn.SyncRoot)
                    {
                        if (conn.ActivePortForwards.TryGetValue(rule.Id, out var entry))
                        {
                            ownerConn = conn;
                            stoppedPort = entry.Port;
                            conn.ActivePortForwards.Remove(rule.Id);
                            break;
                        }
                    }
                }
            }

            if (stoppedPort is null || ownerConn is null)
            {
                return (false, false);
            }

            try
            {
                if (stoppedPort.IsStarted)
                {
                    stoppedPort.Stop();
                }
                ownerConn.Client?.RemoveForwardedPort(stoppedPort);
                stoppedPort.Dispose();
            }
            catch
            {
                // Ignore teardown errors when stopping a port forward.
            }

            bool shouldTearDown;
            lock (_poolLock)
            {
                lock (ownerConn.SyncRoot)
                {
                    shouldTearDown = ownerConn.ActiveTerminalIds.Count == 0 && ownerConn.ActivePortForwards.Count == 0;
                    if (shouldTearDown)
                    {
                        _connections.Remove(ownerConn.Key);
                    }
                }
            }

            if (shouldTearDown)
            {
                lock (_poolLock)
                {
                    EnsureHealthTimerStateLocked();
                }
                DisposeClient(ownerConn);
            }

            return (true, !shouldTearDown && ownerConn.IsConnected);
        }).ConfigureAwait(false);

        await _uiDispatcher.InvokeAsync(() =>
        {
            rule.IsActive = false;
            rule.StatusText = "Stopped";
            if (hadPort)
            {
                rule.IsProfileConnected = stillConnected;
            }
        }).ConfigureAwait(false);

        if (hadPort)
        {
            PoolStateChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public void DisposeAll()
    {
        List<SharedSshConnection> snapshot;
        lock (_poolLock)
        {
            snapshot = _connections.Values.ToList();
            _connections.Clear();
            EnsureHealthTimerStateLocked();
        }

        foreach (var conn in snapshot)
        {
            List<(ForwardedPort Port, SshPortForwardRule Rule)> forwards;
            lock (conn.SyncRoot)
            {
                forwards = conn.ActivePortForwards.Values.ToList();
                conn.ActivePortForwards.Clear();
                conn.ActiveTerminalIds.Clear();
            }

            foreach (var (port, rule) in forwards)
            {
                try
                {
                    if (port.IsStarted)
                    {
                        port.Stop();
                    }
                    port.Dispose();
                }
                catch { }

                rule.IsActive = false;
                rule.IsProfileConnected = false;
                rule.StatusText = "Stopped";
            }

            DisposeClient(conn);
        }
    }

    private SharedSshConnection GetOrCreateConnection(string key)
    {
        lock (_poolLock)
        {
            if (!_connections.TryGetValue(key, out var conn))
            {
                conn = new SharedSshConnection(key);
                _connections[key] = conn;
                EnsureHealthTimerStateLocked();
            }
            return conn;
        }
    }

    private ForwardedPort CreateConfiguredForwardedPort(
        SharedSshConnection conn,
        SshPortForwardRule rule,
        string boundHost,
        uint boundPort,
        string targetHost,
        uint targetPort)
    {
        ForwardedPort forwardedPort = rule.ForwardType switch
        {
            PortForwardType.Remote => new ForwardedPortRemote(boundHost, boundPort, targetHost, targetPort),
            PortForwardType.Dynamic => new ForwardedPortDynamic(boundHost, boundPort),
            _ => new ForwardedPortLocal(boundHost, boundPort, targetHost, targetPort)
        };

        forwardedPort.Closing += (_, _) => OnForwardedPortClosing(conn, rule, forwardedPort);
        forwardedPort.Exception += (_, args) => OnForwardedPortException(conn, rule, forwardedPort, args.Exception);
        return forwardedPort;
    }

    private void OnForwardedPortClosing(SharedSshConnection conn, SshPortForwardRule rule, ForwardedPort port)
    {
        bool isTracked;
        lock (conn.SyncRoot)
        {
            isTracked = conn.ActivePortForwards.TryGetValue(rule.Id, out var current) &&
                        ReferenceEquals(current.Port, port);
        }

        // Ignore Closing fired by an intentional StopPortForwardAsync / DisposeClient teardown.
        if (!isTracked)
        {
            return;
        }

        // Dispatch onto the thread pool so we never block SSH.NET's Session listener thread.
        _ = Task.Run(() =>
        {
            if (!conn.IsConnected)
            {
                HandleConnectionError(conn, "SSH connection closed by remote host.");
            }
            else
            {
                HandleUnexpectedPortStop(conn, rule, port, "Stopped");
            }
        });
    }

    private void OnForwardedPortException(SharedSshConnection conn, SshPortForwardRule rule, ForwardedPort port, Exception exception)
    {
        _ = Task.Run(() =>
        {
            if (!conn.IsConnected)
            {
                HandleConnectionError(conn, exception.Message);
            }
            else if (!port.IsStarted)
            {
                HandleUnexpectedPortStop(conn, rule, port, $"Error: {exception.Message}");
            }
            else
            {
                _uiDispatcher.Post(() =>
                {
                    if (rule.IsActive)
                    {
                        rule.StatusText = $"Error: {exception.Message}";
                    }
                });
            }
        });
    }

    private void HandleUnexpectedPortStop(SharedSshConnection conn, SshPortForwardRule rule, ForwardedPort port, string statusText)
    {
        bool stillConnected;
        bool shouldTearDown;

        lock (_poolLock)
        {
            lock (conn.SyncRoot)
            {
                if (!conn.ActivePortForwards.TryGetValue(rule.Id, out var current) ||
                    !ReferenceEquals(current.Port, port))
                {
                    return;
                }

                conn.ActivePortForwards.Remove(rule.Id);
                shouldTearDown = conn.ActiveTerminalIds.Count == 0 && conn.ActivePortForwards.Count == 0;
                if (shouldTearDown)
                {
                    if (_connections.TryGetValue(conn.Key, out var pooled) && ReferenceEquals(pooled, conn))
                    {
                        _connections.Remove(conn.Key);
                    }
                }
            }

            if (shouldTearDown)
            {
                EnsureHealthTimerStateLocked();
            }

            stillConnected = !shouldTearDown && conn.IsConnected;
        }

        try
        {
            conn.Client?.RemoveForwardedPort(port);
        }
        catch { }
        try
        {
            port.Dispose();
        }
        catch { }

        if (shouldTearDown)
        {
            DisposeClient(conn);
        }

        _uiDispatcher.Post(() =>
        {
            rule.IsActive = false;
            rule.IsProfileConnected = stillConnected;
            rule.StatusText = statusText;
        });

        PoolStateChanged?.Invoke(this, EventArgs.Empty);
    }

    private void EnsureHealthTimerStateLocked()
    {
        var shouldRun = !_disposed && _connections.Count > 0;
        if (shouldRun == _healthTimerRunning)
        {
            return;
        }

        _healthTimerRunning = shouldRun;
        try
        {
            _healthTimer.Change(
                shouldRun ? HealthCheckInterval : Timeout.InfiniteTimeSpan,
                shouldRun ? HealthCheckInterval : Timeout.InfiniteTimeSpan);
        }
        catch (ObjectDisposedException)
        {
            _healthTimerRunning = false;
        }
    }

    private void OnHealthCheckTimerTick(object? state)
    {
        if (_disposed || Interlocked.CompareExchange(ref _healthCheckInProgress, 1, 0) != 0)
        {
            return;
        }

        try
        {
            List<SharedSshConnection> snapshot;
            lock (_poolLock)
            {
                if (_disposed || _connections.Count == 0)
                {
                    EnsureHealthTimerStateLocked();
                    return;
                }

                snapshot = _connections.Values.ToList();
            }

            foreach (var conn in snapshot)
            {
                if (_disposed)
                {
                    return;
                }

                // Skip connections currently in Connect/StartPortForward/Reconnect.
                if (conn.ConnectLock.CurrentCount == 0)
                {
                    continue;
                }

                SshClient? client;
                int expectedKeepAlive;
                lock (conn.SyncRoot)
                {
                    client = conn.Client;
                    expectedKeepAlive = conn.KeepAliveIntervalSeconds;
                }

                if (client is null)
                {
                    continue;
                }

                if (!client.IsConnected)
                {
                    HandleConnectionError(conn, "SSH connection was closed.");
                    continue;
                }

                try
                {
                    if (expectedKeepAlive > 0 && client.KeepAliveInterval == Timeout.InfiniteTimeSpan)
                    {
                        client.KeepAliveInterval = ResolveKeepAliveInterval(expectedKeepAlive);
                    }
                }
                catch
                {
                    // Ignore races with concurrent disconnect.
                }

                List<(ForwardedPort Port, SshPortForwardRule Rule)>? stoppedForwards = null;
                lock (conn.SyncRoot)
                {
                    foreach (var entry in conn.ActivePortForwards.Values)
                    {
                        if (!entry.Port.IsStarted)
                        {
                            stoppedForwards ??= [];
                            stoppedForwards.Add(entry);
                        }
                    }
                }

                if (stoppedForwards is not null)
                {
                    foreach (var (port, rule) in stoppedForwards)
                    {
                        HandleUnexpectedPortStop(conn, rule, port, "Stopped");
                    }
                }
            }
        }
        finally
        {
            Volatile.Write(ref _healthCheckInProgress, 0);
        }
    }

    private async Task EnsureConnectedLockedAsync(
        SharedSshConnection conn,
        SshConnectionProfile profile,
        Action<string>? logCallback,
        Func<AuthPromptRequest, CancellationToken, Task<string?>>? promptCallback,
        CancellationToken cancellationToken)
    {
        DisposeClient(conn);

        var (connectionInfo, authCts, isCanceled, getCapturedPassword, getHostKeyBlob) = await PrepareConnectionInfoAsync(
            profile,
            logCallback,
            promptCallback,
            cancellationToken).ConfigureAwait(false);

        var keepAliveSeconds = NormalizeKeepAliveSeconds(profile.KeepAliveIntervalSeconds, GetDefaultKeepAliveSeconds());
        var client = new SshClient(connectionInfo)
        {
            KeepAliveInterval = ResolveKeepAliveInterval(keepAliveSeconds)
        };

        string? pendingHostKeyLine = null;
        void CaptureHostKeyLog(string msg)
        {
            if (msg.StartsWith("Host key:", StringComparison.Ordinal))
            {
                pendingHostKeyLine = msg;
            }
            else
            {
                logCallback?.Invoke(msg);
            }
        }

        client.HostKeyReceived += (_, e) => OnHostKeyReceived(profile, CaptureHostKeyLog, e, getHostKeyBlob);
        client.ErrorOccurred += (_, e) => HandleConnectionError(conn, e.Exception.Message);

        try
        {
            await client.ConnectAsync(authCts.Token).ConfigureAwait(false);
            if (!client.IsConnected)
            {
                throw new SshConnectionException("SSH handshake did not complete.");
            }

            conn.Client = client;
            conn.KeepAliveIntervalSeconds = keepAliveSeconds;
            conn.CachedSessionPassword = getCapturedPassword();

            lock (_poolLock)
            {
                EnsureHealthTimerStateLocked();
            }

            logCallback?.Invoke(FormatNegotiatedAlgorithmsLine(client.ConnectionInfo));
            if (!string.IsNullOrWhiteSpace(pendingHostKeyLine))
            {
                logCallback?.Invoke(pendingHostKeyLine);
            }
        }
        catch (OperationCanceledException) when (isCanceled())
        {
            if (!string.IsNullOrWhiteSpace(pendingHostKeyLine))
            {
                logCallback?.Invoke(pendingHostKeyLine);
            }
            try { client.Dispose(); } catch { }
            conn.Client = null;
            conn.CachedSessionPassword = null;
            throw new SshAuthenticationException("Authentication canceled by user.");
        }
        catch
        {
            if (!string.IsNullOrWhiteSpace(pendingHostKeyLine))
            {
                logCallback?.Invoke(pendingHostKeyLine);
            }
            try { client.Dispose(); } catch { }
            conn.Client = null;
            conn.CachedSessionPassword = null;
            throw;
        }
        finally
        {
            authCts.Dispose();
        }
    }

    private async Task<(
        ConnectionInfo Info,
        CancellationTokenSource AuthCts,
        Func<bool> IsCanceled,
        Func<string?> GetCapturedPassword,
        Func<byte[]?> GetLastMlDsaHostKeyBlob)> PrepareConnectionInfoAsync(
        SshConnectionProfile profile,
        Action<string>? logCallback,
        Func<AuthPromptRequest, CancellationToken, Task<string?>>? promptCallback,
        CancellationToken cancellationToken)
    {
        var trimmedHost = profile.Host.Trim();
        var trimmedUser = profile.Username.Trim();
        var targetPort = profile.Port is > 0 and <= 65535 ? profile.Port : 22;
        var timeoutSeconds = Math.Clamp(profile.TimeoutSeconds, 1, 600);
        var endpointKey = BuildKey(trimmedHost, targetPort, trimmedUser);

        ManagedSshKey? resolvedManagedKey = null;
        if (profile.UsePrivateKey)
        {
            if (profile.PrivateKeyId is { } keyId)
            {
                resolvedManagedKey = _managedKeyResolver?.Invoke(keyId);
                if (resolvedManagedKey is null)
                {
                    throw new FileNotFoundException("Selected managed SSH key was not found in Settings. Unlock storage or select another key.");
                }
            }
            else
            {
                var keyPath = profile.PrivateKeyPath.Trim();
                if (string.IsNullOrWhiteSpace(keyPath) || !File.Exists(keyPath))
                {
                    throw new FileNotFoundException("Please select a valid SSH key.", keyPath);
                }
            }
        }

        if (profile.UseTotp && !string.IsNullOrWhiteSpace(profile.TotpSecret) &&
            !TotpGenerator.TryParse(profile.TotpSecret, out _, out var totpError))
        {
            throw new ArgumentException(totpError, nameof(profile));
        }

        var promptHandler = promptCallback ?? _promptService.PromptAsync;
        var authCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var userCanceledAuth = false;

        var effectivePassword = profile.SavedPassword ?? string.Empty;
        if (profile.UsePasswordAuth && string.IsNullOrEmpty(effectivePassword))
        {
            logCallback?.Invoke("Prompting for SSH password...");
            var enteredPassword = await promptHandler(
                new AuthPromptRequest(
                    "SSH Password",
                    endpointKey,
                    Instruction: null,
                    $"Password for {trimmedUser}@{trimmedHost}:",
                    IsSecret: true,
                    IsTotp: false),
                authCts.Token).ConfigureAwait(false);

            if (enteredPassword is null)
            {
                authCts.Dispose();
                throw new SshAuthenticationException("Authentication canceled by user.");
            }

            effectivePassword = enteredPassword;
        }

        var capturedPassword = effectivePassword;

        var authMethods = BuildAuthenticationMethods(
            profile,
            resolvedManagedKey,
            trimmedUser,
            endpointKey,
            effectivePassword,
            logCallback,
            promptHandler,
            authCts,
            () => userCanceledAuth = true,
            pw =>
            {
                if (!string.IsNullOrEmpty(pw))
                {
                    capturedPassword = pw;
                }
            });

        var (info, getLastMlDsaHostKeyBlob) = BuildConnectionInfo(profile, trimmedHost, targetPort, trimmedUser, timeoutSeconds, authMethods);
        return (info, authCts, () => userCanceledAuth, () => string.IsNullOrEmpty(capturedPassword) ? null : capturedPassword, getLastMlDsaHostKeyBlob);
    }

    private void HandleConnectionError(SharedSshConnection conn, string message)
    {
        List<(ForwardedPort Port, SshPortForwardRule Rule)> forwards;
        bool wasTrackedOrActive;
        lock (_poolLock)
        {
            var removedFromPool = false;
            if (_connections.TryGetValue(conn.Key, out var current) && ReferenceEquals(current, conn))
            {
                _connections.Remove(conn.Key);
                removedFromPool = true;
            }

            lock (conn.SyncRoot)
            {
                wasTrackedOrActive = removedFromPool ||
                                     conn.Client is not null ||
                                     conn.ActivePortForwards.Count > 0 ||
                                     conn.ActiveTerminalIds.Count > 0;
                forwards = conn.ActivePortForwards.Values.ToList();
                conn.ActivePortForwards.Clear();
                conn.ActiveTerminalIds.Clear();
            }

            EnsureHealthTimerStateLocked();
        }

        if (!wasTrackedOrActive)
        {
            return;
        }

        foreach (var (port, _) in forwards)
        {
            try
            {
                if (port.IsStarted)
                {
                    port.Stop();
                }
                port.Dispose();
            }
            catch { }
        }

        DisposeClient(conn);

        _uiDispatcher.Post(() =>
        {
            foreach (var (_, rule) in forwards)
            {
                rule.IsActive = false;
                rule.IsProfileConnected = false;
                rule.StatusText = $"Error: {message}";
            }
        });

        conn.RaiseConnectionLost(message);
        PoolStateChanged?.Invoke(this, EventArgs.Empty);
    }

    private void RemoveAndDisposeConnection(SharedSshConnection conn)
    {
        lock (_poolLock)
        {
            if (_connections.TryGetValue(conn.Key, out var current) && ReferenceEquals(current, conn))
            {
                _connections.Remove(conn.Key);
            }

            EnsureHealthTimerStateLocked();
        }

        DisposeClient(conn);
        PoolStateChanged?.Invoke(this, EventArgs.Empty);
    }

    private static void DisposeClient(SharedSshConnection conn)
    {
        var client = conn.Client;
        conn.Client = null;
        conn.CachedSessionPassword = null;
        if (client is null)
        {
            return;
        }

        try
        {
            if (client.IsConnected)
            {
                client.Disconnect();
            }
            client.Dispose();
        }
        catch
        {
            // Ignore errors during socket teardown.
        }
    }

    private AuthenticationMethod[] BuildAuthenticationMethods(
        SshConnectionProfile profile,
        ManagedSshKey? resolvedManagedKey,
        string username,
        string endpointKey,
        string effectivePassword,
        Action<string>? logCallback,
        Func<AuthPromptRequest, CancellationToken, Task<string?>> promptHandler,
        CancellationTokenSource authCts,
        Action markCanceled,
        Action<string> capturePassword)
    {
        var methods = new List<AuthenticationMethod>();

        if (profile.UsePrivateKey)
        {
            if (resolvedManagedKey is not null)
            {
                var keySource = _keyService.CreatePrivateKeySource(resolvedManagedKey);
                methods.Add(new PrivateKeyAuthenticationMethod(username, keySource));
            }
            else if (!string.IsNullOrWhiteSpace(profile.PrivateKeyPath))
            {
                var keySource = _keyService.CreatePrivateKeySourceFromFile(profile.PrivateKeyPath.Trim(), profile.SavedPassphrase);
                methods.Add(new PrivateKeyAuthenticationMethod(username, keySource));
            }
        }

        if (profile.UsePasswordAuth)
        {
            methods.Add(new PasswordAuthenticationMethod(username, effectivePassword));
        }

        if (profile.UseKeyboardInteractive || profile.UseTotp || profile.UsePasswordAuth)
        {
            var autoTotpUsed = false;
            var autoPasswordUsed = false;
            var kbd = new KeyboardInteractiveAuthenticationMethod(username);
            kbd.AuthenticationPrompt += (_, args) =>
            {
                foreach (var prompt in args.Prompts)
                {
                    if (authCts.IsCancellationRequested)
                    {
                        return;
                    }

                    var requestText = prompt.Request ?? string.Empty;
                    var isTotp = IsTotpPrompt(requestText, args.Instruction);
                    var isPassword = IsPasswordPrompt(requestText);

                    if (isTotp || (profile.UseTotp && !isPassword))
                    {
                        if (!string.IsNullOrWhiteSpace(profile.TotpSecret) && !autoTotpUsed)
                        {
                            autoTotpUsed = true;
                            prompt.Response = TotpGenerator.ComputeCode(profile.TotpSecret);
                            logCallback?.Invoke("Computed 2FA TOTP code automatically from configured secret.");
                            continue;
                        }

                        logCallback?.Invoke(autoTotpUsed
                            ? "Server requested another 2FA code - waiting for inline entry..."
                            : "Waiting for 2FA TOTP verification code...");

                        var code = promptHandler(
                            new AuthPromptRequest(
                                "2FA Verification",
                                endpointKey,
                                args.Instruction,
                                string.IsNullOrWhiteSpace(requestText) ? "Verification code:" : requestText.Trim(),
                                IsSecret: false,
                                IsTotp: true),
                            authCts.Token).GetAwaiter().GetResult();

                        if (code is null)
                        {
                            markCanceled();
                            authCts.Cancel();
                            return;
                        }

                        prompt.Response = code.Trim();
                        continue;
                    }

                    if (isPassword)
                    {
                        if (!string.IsNullOrEmpty(effectivePassword) && !autoPasswordUsed)
                        {
                            autoPasswordUsed = true;
                            prompt.Response = effectivePassword;
                            continue;
                        }

                        if (profile.UseKeyboardInteractive || profile.UseTotp)
                        {
                            var pw = promptHandler(
                                new AuthPromptRequest(
                                    "SSH Authentication",
                                    endpointKey,
                                    args.Instruction,
                                    requestText.Trim(),
                                    IsSecret: !prompt.IsEchoed,
                                    IsTotp: false),
                                authCts.Token).GetAwaiter().GetResult();

                            if (pw is null)
                            {
                                markCanceled();
                                authCts.Cancel();
                                return;
                            }

                            capturePassword(pw);
                            prompt.Response = pw;
                            continue;
                        }

                        prompt.Response = effectivePassword;
                        continue;
                    }

                    if (profile.UseKeyboardInteractive)
                    {
                        var response = promptHandler(
                            new AuthPromptRequest(
                                "SSH Authentication",
                                endpointKey,
                                args.Instruction,
                                string.IsNullOrWhiteSpace(requestText) ? "Enter response:" : requestText.Trim(),
                                IsSecret: !prompt.IsEchoed,
                                IsTotp: false),
                            authCts.Token).GetAwaiter().GetResult();

                        if (response is null)
                        {
                            markCanceled();
                            authCts.Cancel();
                            return;
                        }

                        prompt.Response = response;
                    }
                    else
                    {
                        prompt.Response = effectivePassword;
                    }
                }
            };
            methods.Add(kbd);
        }

        if (methods.Count == 0)
        {
            methods.Add(new PasswordAuthenticationMethod(username, effectivePassword));
        }

        return [.. methods];
    }

    private static bool IsTotpPrompt(string request, string? instruction) =>
        ContainsTotpKeyword(request) || ContainsTotpKeyword(instruction);

    private static bool ContainsTotpKeyword(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        return text.Contains("verification code", StringComparison.OrdinalIgnoreCase)
            || text.Contains("one-time", StringComparison.OrdinalIgnoreCase)
            || text.Contains("totp", StringComparison.OrdinalIgnoreCase)
            || text.Contains("otp", StringComparison.OrdinalIgnoreCase)
            || text.Contains("2fa", StringComparison.OrdinalIgnoreCase)
            || text.Contains("mfa", StringComparison.OrdinalIgnoreCase)
            || text.Contains("authenticator", StringComparison.OrdinalIgnoreCase)
            || text.Contains("passcode", StringComparison.OrdinalIgnoreCase)
            || text.Contains("token", StringComparison.OrdinalIgnoreCase)
            || text.Contains("security code", StringComparison.OrdinalIgnoreCase)
            || text.Contains("second factor", StringComparison.OrdinalIgnoreCase)
            || text.Contains("duo", StringComparison.OrdinalIgnoreCase)
            || text.Contains("yubikey", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsPasswordPrompt(string request) =>
        !ContainsTotpKeyword(request) &&
        request.Contains("password", StringComparison.OrdinalIgnoreCase);

    private static (ConnectionInfo Info, Func<byte[]?> GetLastMlDsaHostKeyBlob) BuildConnectionInfo(
        SshConnectionProfile profile,
        string host,
        int port,
        string username,
        int timeoutSeconds,
        AuthenticationMethod[] authMethods)
    {
        ConnectionInfo info;
        if (Enum.TryParse<ProxyTypes>(profile.ProxyType, ignoreCase: true, out var proxyType)
            && proxyType != ProxyTypes.None
            && !string.IsNullOrWhiteSpace(profile.ProxyHost))
        {
            var proxyPort = profile.ProxyPort is > 0 and <= 65535 ? profile.ProxyPort : 1080;
            info = new ConnectionInfo(
                host,
                port,
                username,
                proxyType,
                profile.ProxyHost.Trim(),
                proxyPort,
                profile.ProxyUsername ?? string.Empty,
                profile.ProxyPassword ?? string.Empty,
                authMethods);
        }
        else
        {
            info = new ConnectionInfo(host, port, username, authMethods);
        }

        info.Timeout = TimeSpan.FromSeconds(timeoutSeconds);
        info.ChannelCloseTimeout = TimeSpan.FromSeconds(Math.Clamp(profile.ChannelCloseTimeoutSeconds, 1, 120));
        info.RetryAttempts = Math.Clamp(profile.RetryAttempts, 1, 50);
        // Ensure at least 10 concurrent channels so shared terminals and port forwards coexist cleanly.
        info.MaxSessions = Math.Clamp(Math.Max(profile.MaxSessions, 10), 10, 100);

        try
        {
            if (!string.IsNullOrWhiteSpace(profile.EncodingName))
            {
                info.Encoding = Encoding.GetEncoding(profile.EncodingName);
            }
        }
        catch
        {
            info.Encoding = Encoding.UTF8;
        }

        byte[]? lastMlDsaHostKeyBlob = null;
        info.HostKeyAlgorithms[MlDsa44Ed25519Key.AlgorithmName] = data =>
        {
            lastMlDsaHostKeyBlob = data;
            return new MlDsa44Ed25519HostAlgorithm(MlDsa44Ed25519Key.FromPublicKeyBlob(data));
        };

        ApplyOrderedAlgorithms(
            info.Encryptions,
            profile.EnabledEncryptions,
            SshAlgorithmCatalog.SecureDefaultEncryptions,
            profile.PreferredEncryption);
        ApplyOrderedAlgorithms(
            info.KeyExchangeAlgorithms,
            profile.EnabledKeyExchangeAlgorithms,
            SshAlgorithmCatalog.SecureDefaultKeyExchangeAlgorithms,
            profile.PreferredKeyExchange);
        ApplyOrderedAlgorithms(
            info.HostKeyAlgorithms,
            profile.EnabledHostKeyAlgorithms,
            SshAlgorithmCatalog.SecureDefaultHostKeyAlgorithms,
            profile.PreferredHostKeyAlgorithm);
        ApplyOrderedAlgorithms(
            info.HmacAlgorithms,
            profile.EnabledHmacAlgorithms,
            SshAlgorithmCatalog.SecureDefaultHmacAlgorithms,
            profile.PreferredHmacAlgorithm);

        if (profile.EnableCompression)
        {
            PrioritizeAlgorithm(info.CompressionAlgorithms, "zlib@openssh.com");
            PrioritizeAlgorithm(info.CompressionAlgorithms, "zlib");
        }

        return (info, () => lastMlDsaHostKeyBlob);
    }

    private static void ApplyOrderedAlgorithms<T>(
        IDictionary<string, T> target,
        IReadOnlyList<string> enabledInOrder,
        IReadOnlyList<string> secureDefaults,
        string legacyPreferred)
    {
        var defaults = new List<KeyValuePair<string, T>>(target);
        var defaultLookup = new Dictionary<string, T>(target, StringComparer.Ordinal);

        if (enabledInOrder is { Count: > 0 })
        {
            target.Clear();
            foreach (var name in enabledInOrder)
            {
                if (!string.IsNullOrWhiteSpace(name) &&
                    defaultLookup.TryGetValue(name, out var value) &&
                    !target.ContainsKey(name))
                {
                    target[name] = value;
                }
            }

            if (target.Count > 0)
            {
                return;
            }
        }

        target.Clear();
        foreach (var name in secureDefaults)
        {
            if (defaultLookup.TryGetValue(name, out var value) && !target.ContainsKey(name))
            {
                target[name] = value;
            }
        }

        if (target.Count == 0)
        {
            foreach (var pair in defaults)
            {
                target[pair.Key] = pair.Value;
            }
        }

        if (!string.IsNullOrWhiteSpace(legacyPreferred) &&
            !legacyPreferred.StartsWith("Any", StringComparison.OrdinalIgnoreCase) &&
            defaultLookup.TryGetValue(legacyPreferred, out var preferredValue))
        {
            if (!target.ContainsKey(legacyPreferred))
            {
                target[legacyPreferred] = preferredValue;
            }
            PrioritizeAlgorithm(target, legacyPreferred);
        }
    }

    private static void PrioritizeAlgorithm<T>(IDictionary<string, T> algorithms, string preferredName)
    {
        if (string.IsNullOrWhiteSpace(preferredName) ||
            preferredName.StartsWith("Any", StringComparison.OrdinalIgnoreCase) ||
            !algorithms.TryGetValue(preferredName, out var preferredValue))
        {
            return;
        }

        var existing = algorithms.ToList();
        algorithms.Clear();
        algorithms[preferredName] = preferredValue;
        foreach (var pair in existing)
        {
            if (!pair.Key.Equals(preferredName, StringComparison.Ordinal))
            {
                algorithms[pair.Key] = pair.Value;
            }
        }
    }

    private void OnHostKeyReceived(
        SshConnectionProfile profile,
        Action<string>? logCallback,
        HostKeyEventArgs e,
        Func<byte[]?>? getMlDsaHostKeyBlob)
    {
        string rawSha256;
        string md5Fallback;
        if (string.Equals(e.HostKeyName, MlDsa44Ed25519Key.AlgorithmName, StringComparison.Ordinal) &&
            getMlDsaHostKeyBlob?.Invoke() is { Length: > 0 } mlDsaBlob)
        {
            rawSha256 = Convert.ToBase64String(SHA256.HashData(mlDsaBlob)).TrimEnd('=');
            md5Fallback = BitConverter.ToString(MD5.HashData(mlDsaBlob)).Replace('-', ':').ToLowerInvariant();
        }
        else
        {
            rawSha256 = e.FingerPrintSHA256?.Trim() ?? string.Empty;
            md5Fallback = e.FingerPrintMD5 ?? string.Empty;
        }

        var sha256 = string.IsNullOrWhiteSpace(rawSha256)
            ? md5Fallback
            : (rawSha256.StartsWith("SHA256:", StringComparison.OrdinalIgnoreCase)
                ? rawSha256
                : $"SHA256:{rawSha256}");

        if (profile.TrustAllHostKeys || string.IsNullOrWhiteSpace(profile.ExpectedHostKeyFingerprint))
        {
            e.CanTrust = true;
        }
        else
        {
            var expected = profile.ExpectedHostKeyFingerprint.Trim();
            e.CanTrust = sha256.Equals(expected, StringComparison.Ordinal) ||
                         rawSha256.Equals(expected, StringComparison.Ordinal);
        }

        if (e.CanTrust &&
            string.IsNullOrWhiteSpace(profile.ExpectedHostKeyFingerprint) &&
            !string.IsNullOrWhiteSpace(sha256))
        {
            profile.ExpectedHostKeyFingerprint = sha256;
            HostKeyFingerprintDiscovered?.Invoke(
                this,
                new HostKeyDiscoveredEventArgs(profile.Id, profile.Host, profile.Port, profile.Username, sha256));
        }

        logCallback?.Invoke(FormatHostKeyLine(e.HostKeyName, e.KeyLength, sha256, e.CanTrust));
    }

    public void Dispose()
    {
        _disposed = true;
        try
        {
            _healthTimer.Dispose();
        }
        catch { }

        DisposeAll();
    }
}
