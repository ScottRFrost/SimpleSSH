using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Renci.SshNet;
using Renci.SshNet.Common;
using SimpleSSH.Core.Abstractions;
using SimpleSSH.Core.Models;
using SimpleSSH.Core.Security;
using SimpleSSH.Core.Terminal;

namespace SimpleSSH.Core.Services;

public sealed record RemoteCommandResult(int ExitStatus, string StdOut, string StdErr, TimeSpan Duration);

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

    internal IDisposable? JumpTunnelLease { get; set; }

    internal IDisposable? TransportLease { get; set; }

    public SshConnectionProfile? LastProfile { get; set; }

    public int KeepAliveIntervalSeconds { get; set; } = AppSettings.DefaultKeepAliveIntervalSeconds;

    public string? CachedSessionPassword { get; set; }

    public DateTimeOffset LastProbeUtc { get; set; } = DateTimeOffset.UtcNow;

    public DateTimeOffset LastActivityUtc { get; set; } = DateTimeOffset.UtcNow;

    public int ConsecutiveProbeFailures { get; set; }

    public DateTimeOffset NextProbeRetryUtc { get; set; } = DateTimeOffset.MinValue;

    public bool EnableActiveConnectionProbe { get; set; } = true;

    public int ProbeInProgress;

    public void RecordActivity()
    {
        lock (SyncRoot)
        {
            LastActivityUtc = DateTimeOffset.UtcNow;
            ConsecutiveProbeFailures = 0;
        }
    }

    public volatile bool IsReconnecting;

    public int ReconnectInProgress;

    public int ReconnectAttemptCount { get; set; }

    public DateTimeOffset NextReconnectAttemptUtc { get; set; }

    public CancellationTokenSource? ReconnectCts { get; set; }

    public HashSet<Guid> ActiveTerminalIds { get; } = [];

    public Dictionary<Guid, (ForwardedPort Port, SshPortForwardRule Rule)> ActivePortForwards { get; } = [];

    public Dictionary<Guid, SshPortForwardRule> PendingReconnectPortForwards { get; } = [];

    public bool IsConnected => Client?.IsConnected ?? false;

    public int TotalLeases
    {
        get
        {
            lock (SyncRoot)
            {
                return ActiveTerminalIds.Count + ActivePortForwards.Count + PendingReconnectPortForwards.Count;
            }
        }
    }

    public event EventHandler<string>? ConnectionLost;

    public event EventHandler<string>? ConnectionReconnecting;

    public event EventHandler? ConnectionReconnected;

    internal void RaiseConnectionLost(string reason) => ConnectionLost?.Invoke(this, reason);

    internal void RaiseConnectionReconnecting(string reason) => ConnectionReconnecting?.Invoke(this, reason);

    internal void RaiseConnectionReconnected() => ConnectionReconnected?.Invoke(this, EventArgs.Empty);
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
    public static readonly TimeSpan ActiveProbeInterval = TimeSpan.FromSeconds(120);
    private static readonly TimeSpan ActiveProbeTimeout = TimeSpan.FromSeconds(15);
    public const int MaxConsecutiveProbeFailures = 3;
    private static readonly TimeSpan ProbeRetryDelay = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan SleepResumeWallClockThreshold = TimeSpan.FromSeconds(25);
    private static readonly TimeSpan HealthCheckInterval = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan[] ReconnectBackoffDelays =
    [
        TimeSpan.FromSeconds(3),
        TimeSpan.FromSeconds(5),
        TimeSpan.FromSeconds(10),
        TimeSpan.FromSeconds(15),
        TimeSpan.FromSeconds(30)
    ];

    private readonly IInteractiveAuthPrompter _promptService;
    private readonly IUiDispatcher _uiDispatcher;
    private readonly SshKeyService _keyService;
    private readonly Func<int>? _defaultKeepAliveSecondsProvider;
    private readonly object _poolLock = new();
    private readonly Dictionary<string, SharedSshConnection> _connections = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<SftpClient, IDisposable> _sftpJumpLeases = new();
    private readonly Timer _healthTimer;
    private readonly SystemPowerInhibitor _powerInhibitor = new();
    private DateTimeOffset _lastHealthTickUtc = DateTimeOffset.UtcNow;
    private bool _healthTimerRunning;
    private int _healthCheckInProgress;
    private int _networkChangedFlag;
    private volatile bool _isNetworkAvailable = NetworkInterface.GetIsNetworkAvailable();
    private volatile bool _preventSleepWhileConnected;
    private volatile bool _disposed;
    private Func<Guid, ManagedSshKey?>? _managedKeyResolver;
    private Func<Guid, SshConnectionProfile?>? _profileResolver;

    private sealed class CompositeLease(params IDisposable?[] leases) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            foreach (var lease in leases)
            {
                if (lease is null)
                {
                    continue;
                }

                try { lease.Dispose(); } catch { }
            }
        }
    }

    private sealed class JumpTunnelLease : IDisposable
    {
        private readonly List<(SshClient Client, ForwardedPortLocal? Port)> _hops = [];
        private int _disposed;

        public string LocalHost { get; set; } = "127.0.0.1";

        public int LocalPort { get; set; }

        public IDisposable? FirstHopTransportLease { get; set; }

        public void AddHop(SshClient client, ForwardedPortLocal? port) => _hops.Add((client, port));

        public bool AreAllHopsConnected()
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return false;
            }

            for (var i = 0; i < _hops.Count; i++)
            {
                try
                {
                    var (client, port) = _hops[i];
                    if (!client.IsConnected || (port is not null && !port.IsStarted))
                    {
                        return false;
                    }
                }
                catch
                {
                    return false;
                }
            }

            return true;
        }

        public void SendKeepAlives()
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            for (var i = 0; i < _hops.Count; i++)
            {
                try
                {
                    var (client, _) = _hops[i];
                    if (client.IsConnected)
                    {
#pragma warning disable CS0618
                        client.SendKeepAlive();
#pragma warning restore CS0618
                    }
                }
                catch
                {
                    // Health check will detect dead hop and trigger reconnect.
                }
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            for (var i = _hops.Count - 1; i >= 0; i--)
            {
                var (client, port) = _hops[i];
                if (port is not null)
                {
                    try
                    {
                        if (port.IsStarted) port.Stop();
                    }
                    catch { }
                    try { client.RemoveForwardedPort(port); } catch { }
                    try { port.Dispose(); } catch { }
                }

                try
                {
                    if (client.IsConnected) client.Disconnect();
                }
                catch { }
                try { client.Dispose(); } catch { }
            }

            _hops.Clear();

            var firstHopTransport = FirstHopTransportLease;
            FirstHopTransportLease = null;
            if (firstHopTransport is not null)
            {
                try { firstHopTransport.Dispose(); } catch { }
            }
        }
    }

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
        NetworkChange.NetworkAvailabilityChanged += OnNetworkAvailabilityChanged;
        NetworkChange.NetworkAddressChanged += OnNetworkAddressChanged;
    }

    public void SetPreventSleepEnabled(bool enabled)
    {
        _preventSleepWhileConnected = enabled;
        bool shouldInhibit;
        lock (_poolLock)
        {
            shouldInhibit = !_disposed && _preventSleepWhileConnected && _connections.Count > 0;
        }
        _powerInhibitor.SetActive(shouldInhibit);
    }

    private void OnNetworkAvailabilityChanged(object? sender, NetworkAvailabilityEventArgs e)
    {
        _isNetworkAvailable = e.IsAvailable;
        if (e.IsAvailable)
        {
            SignalNetworkChangedAndTriggerReconnect();
        }
    }

    private void OnNetworkAddressChanged(object? sender, EventArgs e)
    {
        _isNetworkAvailable = NetworkInterface.GetIsNetworkAvailable();
        SignalNetworkChangedAndTriggerReconnect();
    }

    private void SignalNetworkChangedAndTriggerReconnect()
    {
        if (_disposed)
        {
            return;
        }

        Interlocked.Exchange(ref _networkChangedFlag, 1);

        List<SharedSshConnection> reconnecting;
        lock (_poolLock)
        {
            if (_connections.Count == 0)
            {
                return;
            }

            reconnecting = _connections.Values.Where(c => c.IsReconnecting).ToList();
        }

        if (reconnecting.Count == 0)
        {
            return;
        }

        foreach (var conn in reconnecting)
        {
            lock (conn.SyncRoot)
            {
                conn.NextReconnectAttemptUtc = DateTimeOffset.UtcNow;
            }
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromMilliseconds(1500)).ConfigureAwait(false);
                if (_disposed)
                {
                    return;
                }

                foreach (var conn in reconnecting)
                {
                    if (conn.IsReconnecting)
                    {
                        await ExecuteSilentReconnectAttemptAsync(conn, "Network changed — retrying connection...").ConfigureAwait(false);
                    }
                }
            }
            catch { }
        });
    }

    private static bool ShouldUseTcpKeepAliveTunnel(SshConnectionProfile profile, string? existingOverrideHost)
        => profile.EnableTcpKeepAlive
           && string.IsNullOrWhiteSpace(existingOverrideHost)
           && string.Equals(profile.ProxyType, "None", StringComparison.OrdinalIgnoreCase);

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

    public void SetProfileResolver(Func<Guid, SshConnectionProfile?> resolver)
    {
        _profileResolver = resolver;
    }

    public List<SshConnectionProfile> ResolveJumpHostChain(SshConnectionProfile targetProfile)
    {
        const int MaxJumpHops = 8;
        var chain = new List<SshConnectionProfile>();
        var visited = new HashSet<Guid>();
        if (targetProfile.Id != Guid.Empty)
        {
            visited.Add(targetProfile.Id);
        }

        var nextId = targetProfile.JumpHostProfileId;
        while (nextId is { } jumpId)
        {
            if (jumpId == Guid.Empty)
            {
                break;
            }

            if (!visited.Add(jumpId))
            {
                throw new InvalidOperationException("Circular SSH jump host configuration detected.");
            }

            if (chain.Count >= MaxJumpHops)
            {
                throw new InvalidOperationException($"SSH jump host chain exceeds the maximum of {MaxJumpHops} hops.");
            }

            var hopProfile = _profileResolver?.Invoke(jumpId);
            if (hopProfile is null)
            {
                throw new InvalidOperationException("Configured SSH jump host profile was not found.");
            }

            chain.Add(hopProfile.Clone());
            nextId = hopProfile.JumpHostProfileId;
        }

        chain.Reverse();
        return chain;
    }

    public static ShellStream CreateConfiguredShellStream(SshClient client, SshConnectionProfile profile)
    {
        var termName = string.IsNullOrWhiteSpace(profile.TerminalName) ? "xterm-256color" : profile.TerminalName;
        var cols = (uint)Math.Clamp(profile.Columns, 20, 500);
        var rows = (uint)Math.Clamp(profile.Rows, 5, 200);
        var widthPx = (uint)Math.Clamp(profile.TerminalWidthPixels, 100, 7680);
        var heightPx = (uint)Math.Clamp(profile.TerminalHeightPixels, 100, 4320);
        var bufferSize = Math.Clamp(profile.ShellBufferSize, 512, 65536);

        if (profile.EnablePtyUtf8Mode)
        {
            var modes = new Dictionary<TerminalModes, uint>
            {
                [TerminalModes.IUTF8] = 1,
                [TerminalModes.VERASE] = 0x7F
            };
            return client.CreateShellStream(termName, cols, rows, widthPx, heightPx, bufferSize, modes);
        }

        return client.CreateShellStream(termName, cols, rows, widthPx, heightPx, bufferSize);
    }

    public async Task<RemoteCommandResult> ExecuteRemoteCommandAsync(
        string connectionKey,
        string commandText,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(connectionKey))
        {
            throw new InvalidOperationException("No active SSH connection for this tab.");
        }

        SharedSshConnection? conn;
        lock (_poolLock)
        {
            _connections.TryGetValue(connectionKey, out conn);
        }

        var client = conn?.Client;
        if (client is null || !client.IsConnected)
        {
            throw new SshConnectionException("SSH connection is not active.");
        }

        var sw = System.Diagnostics.Stopwatch.StartNew();
        using var cmd = client.CreateCommand(commandText);
        await cmd.ExecuteAsync(cancellationToken).ConfigureAwait(false);
        sw.Stop();

        return new RemoteCommandResult(
            cmd.ExitStatus ?? -1,
            cmd.Result ?? string.Empty,
            cmd.Error ?? string.Empty,
            sw.Elapsed);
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

    public bool IsPortForwardReconnecting(Guid ruleId)
    {
        lock (_poolLock)
        {
            foreach (var conn in _connections.Values)
            {
                lock (conn.SyncRoot)
                {
                    if (conn.PendingReconnectPortForwards.ContainsKey(ruleId))
                    {
                        return true;
                    }
                }
            }
        }

        return false;
    }

    public bool IsPortForwardTracked(Guid ruleId) =>
        IsPortForwardActive(ruleId) || IsPortForwardReconnecting(ruleId);

    public void NotifyConnectionSuspectedDead(SharedSshConnection conn, string reason)
    {
        if (_disposed || conn.IsReconnecting)
        {
            return;
        }

        var failedClient = conn.Client;
        _ = Task.Run(() => TriggerSilentReconnectAsync(conn, failedClient, reason));
    }

    public async Task<ShellStream> ReopenTerminalStreamAsync(
        SharedSshConnection conn,
        SshConnectionProfile profile,
        Guid terminalId,
        CancellationToken cancellationToken)
    {
        await conn.ConnectLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            lock (conn.SyncRoot)
            {
                if (!conn.ActiveTerminalIds.Contains(terminalId))
                {
                    throw new OperationCanceledException("Terminal lease is no longer active.");
                }
            }

            if (conn.Client is null || !conn.Client.IsConnected)
            {
                throw new SshConnectionException("SSH connection is not active.");
            }

            return CreateConfiguredShellStream(conn.Client, profile);
        }
        finally
        {
            conn.ConnectLock.Release();
        }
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
                var stream = CreateConfiguredShellStream(conn.Client, profile);
                PoolStateChanged?.Invoke(this, EventArgs.Empty);
                return (conn, stream, reused);
            }
            catch
            {
                bool shouldCleanup;
                lock (conn.SyncRoot)
                {
                    conn.ActiveTerminalIds.Remove(terminalId);
                    shouldCleanup = conn.ActiveTerminalIds.Count == 0 &&
                                    conn.ActivePortForwards.Count == 0 &&
                                    conn.PendingReconnectPortForwards.Count == 0;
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

        var jumpLease = await EstablishJumpTunnelChainAsync(
            effectiveProfile,
            logCallback: null,
            promptCallback,
            cancellationToken).ConfigureAwait(false);

        TcpKeepAliveTunnel? tcpTunnel = null;
        SftpClient? client = null;
        CancellationTokenSource? authCts = null;
        Func<bool> isCanceled = static () => false;

        try
        {
            var sftpKeepAlive = NormalizeKeepAliveSeconds(effectiveProfile.KeepAliveIntervalSeconds, GetDefaultKeepAliveSeconds());
            if (jumpLease is null && ShouldUseTcpKeepAliveTunnel(effectiveProfile, null))
            {
                var sftpTimeout = TimeSpan.FromSeconds(Math.Clamp(effectiveProfile.TimeoutSeconds, 1, 600));
                tcpTunnel = await TcpKeepAliveTunnel.ConnectAsync(
                    effectiveProfile.Host.Trim(),
                    effectiveProfile.Port is > 0 and <= 65535 ? effectiveProfile.Port : 22,
                    sftpKeepAlive,
                    sftpTimeout,
                    cancellationToken).ConfigureAwait(false);
            }

            var prepared = await PrepareConnectionInfoAsync(
                effectiveProfile,
                logCallback: null,
                promptCallback,
                cancellationToken,
                jumpLease?.LocalHost ?? tcpTunnel?.LocalHost,
                jumpLease?.LocalPort ?? tcpTunnel?.LocalPort).ConfigureAwait(false);

            authCts = prepared.AuthCts;
            isCanceled = prepared.IsCanceled;

            client = new SftpClient(prepared.Info)
            {
                KeepAliveInterval = ResolveKeepAliveInterval(sftpKeepAlive),
                OperationTimeout = TimeSpan.FromSeconds(Math.Clamp(effectiveProfile.TimeoutSeconds, 60, 600))
            };

            client.HostKeyReceived += (_, e) => OnHostKeyReceived(effectiveProfile, null, e, prepared.GetLastMlDsaHostKeyBlob);

            await client.ConnectAsync(authCts.Token).ConfigureAwait(false);
            if (!client.IsConnected)
            {
                throw new SshConnectionException("SFTP connection did not complete.");
            }

            if (jumpLease is not null || tcpTunnel is not null)
            {
                IDisposable lease = (jumpLease, tcpTunnel) switch
                {
                    (not null, not null) => new CompositeLease(jumpLease, tcpTunnel),
                    (not null, null) => jumpLease,
                    _ => tcpTunnel!
                };
                lock (_poolLock)
                {
                    _sftpJumpLeases[client] = lease;
                }
            }

            return client;
        }
        catch (OperationCanceledException) when (isCanceled())
        {
            if (client is not null) { try { client.Dispose(); } catch { } }
            jumpLease?.Dispose();
            tcpTunnel?.Dispose();
            throw new SshAuthenticationException("Authentication canceled by user.");
        }
        catch
        {
            if (client is not null) { try { client.Dispose(); } catch { } }
            jumpLease?.Dispose();
            tcpTunnel?.Dispose();
            throw;
        }
        finally
        {
            authCts?.Dispose();
        }
    }

    public void ReleaseSftpClient(SftpClient? client)
    {
        if (client is null)
        {
            return;
        }

        IDisposable? jumpLease = null;
        lock (_poolLock)
        {
            if (_sftpJumpLeases.Remove(client, out var removed))
            {
                jumpLease = removed;
            }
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
            // Ignore SFTP teardown errors.
        }
        finally
        {
            jumpLease?.Dispose();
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
            CancellationTokenSource? reconnectCts = null;

            lock (_poolLock)
            {
                lock (conn.SyncRoot)
                {
                    conn.ActiveTerminalIds.Remove(terminalId);
                    remainingTerminals = conn.ActiveTerminalIds.Count;
                    remainingForwards = conn.ActivePortForwards.Count + conn.PendingReconnectPortForwards.Count;
                    shouldTearDown = remainingTerminals == 0 && remainingForwards == 0;
                    if (shouldTearDown)
                    {
                        _connections.Remove(conn.Key);
                        conn.IsReconnecting = false;
                        reconnectCts = conn.ReconnectCts;
                        conn.ReconnectCts = null;
                    }
                }
            }

            if (shouldTearDown)
            {
                CancelAndDisposeCts(reconnectCts);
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
                conn.PendingReconnectPortForwards.Remove(rule.Id);
                conn.ActivePortForwards[rule.Id] = (forwardedPort, rule);
            }

            lock (_poolLock)
            {
                EnsureHealthTimerStateLocked();
            }

            await _uiDispatcher.InvokeAsync(() =>
            {
                rule.IsReconnecting = false;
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
                rule.IsReconnecting = false;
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
            var wasPendingReconnect = false;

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

                        if (conn.PendingReconnectPortForwards.Remove(rule.Id))
                        {
                            ownerConn = conn;
                            wasPendingReconnect = true;
                            break;
                        }
                    }
                }
            }

            if ((stoppedPort is null && !wasPendingReconnect) || ownerConn is null)
            {
                return (false, false);
            }

            if (stoppedPort is not null)
            {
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
            }

            bool shouldTearDown;
            CancellationTokenSource? reconnectCts = null;
            lock (_poolLock)
            {
                lock (ownerConn.SyncRoot)
                {
                    shouldTearDown = ownerConn.ActiveTerminalIds.Count == 0 &&
                                     ownerConn.ActivePortForwards.Count == 0 &&
                                     ownerConn.PendingReconnectPortForwards.Count == 0;
                    if (shouldTearDown)
                    {
                        _connections.Remove(ownerConn.Key);
                        ownerConn.IsReconnecting = false;
                        reconnectCts = ownerConn.ReconnectCts;
                        ownerConn.ReconnectCts = null;
                    }
                }
            }

            if (shouldTearDown)
            {
                CancelAndDisposeCts(reconnectCts);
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
            rule.IsReconnecting = false;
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
        List<IDisposable> sftpLeases;
        lock (_poolLock)
        {
            snapshot = _connections.Values.ToList();
            _connections.Clear();
            sftpLeases = _sftpJumpLeases.Values.ToList();
            _sftpJumpLeases.Clear();
            EnsureHealthTimerStateLocked();
        }

        foreach (var lease in sftpLeases)
        {
            try { lease.Dispose(); } catch { }
        }

        foreach (var conn in snapshot)
        {
            List<(ForwardedPort Port, SshPortForwardRule Rule)> forwards;
            List<SshPortForwardRule> pendingRules;
            CancellationTokenSource? reconnectCts;
            lock (conn.SyncRoot)
            {
                forwards = conn.ActivePortForwards.Values.ToList();
                conn.ActivePortForwards.Clear();
                pendingRules = conn.PendingReconnectPortForwards.Values.ToList();
                conn.PendingReconnectPortForwards.Clear();
                conn.ActiveTerminalIds.Clear();
                conn.IsReconnecting = false;
                reconnectCts = conn.ReconnectCts;
                conn.ReconnectCts = null;
            }

            CancelAndDisposeCts(reconnectCts);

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

                rule.IsReconnecting = false;
                rule.IsActive = false;
                rule.IsProfileConnected = false;
                rule.StatusText = "Stopped";
            }

            foreach (var rule in pendingRules)
            {
                rule.IsReconnecting = false;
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
        if (conn.IsReconnecting)
        {
            return;
        }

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
        _ = Task.Run(async () =>
        {
            if (conn.IsReconnecting)
            {
                return;
            }

            if (!conn.IsConnected)
            {
                await TriggerSilentReconnectAsync(conn, conn.Client, "SSH connection closed by remote host.").ConfigureAwait(false);
            }
            else
            {
                await RestartSinglePortForwardAsync(conn, rule, port).ConfigureAwait(false);
            }
        });
    }

    private void OnForwardedPortException(SharedSshConnection conn, SshPortForwardRule rule, ForwardedPort port, Exception exception)
    {
        if (conn.IsReconnecting)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            if (conn.IsReconnecting)
            {
                return;
            }

            if (!conn.IsConnected)
            {
                await TriggerSilentReconnectAsync(conn, conn.Client, exception.Message).ConfigureAwait(false);
            }
            else if (!port.IsStarted)
            {
                await RestartSinglePortForwardAsync(conn, rule, port).ConfigureAwait(false);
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
                shouldTearDown = conn.ActiveTerminalIds.Count == 0 &&
                                 conn.ActivePortForwards.Count == 0 &&
                                 conn.PendingReconnectPortForwards.Count == 0;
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
        _powerInhibitor.SetActive(shouldRun && _preventSleepWhileConnected);
        if (shouldRun == _healthTimerRunning)
        {
            return;
        }

        _healthTimerRunning = shouldRun;
        if (shouldRun)
        {
            _lastHealthTickUtc = DateTimeOffset.UtcNow;
        }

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
            var nowUtc = DateTimeOffset.UtcNow;
            var wallElapsed = nowUtc - _lastHealthTickUtc;
            _lastHealthTickUtc = nowUtc;
            var systemResumed = wallElapsed >= SleepResumeWallClockThreshold;
            var networkChanged = Interlocked.Exchange(ref _networkChangedFlag, 0) != 0;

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

                if (conn.IsReconnecting)
                {
                    if (systemResumed || networkChanged || nowUtc >= conn.NextReconnectAttemptUtc)
                    {
                        var targetConn = conn;
                        _ = Task.Run(() => ExecuteSilentReconnectAttemptAsync(targetConn, "Retrying connection..."));
                    }
                    continue;
                }

                // Skip connections currently in Connect/StartPortForward/Reconnect.
                if (conn.ConnectLock.CurrentCount == 0)
                {
                    continue;
                }

                SshClient? client;
                JumpTunnelLease? jumpLease;
                int expectedKeepAlive;
                DateTimeOffset lastProbeUtc;
                DateTimeOffset lastActivityUtc;
                int consecutiveFailures;
                DateTimeOffset nextRetryUtc;
                lock (conn.SyncRoot)
                {
                    client = conn.Client;
                    jumpLease = conn.JumpTunnelLease as JumpTunnelLease;
                    expectedKeepAlive = conn.KeepAliveIntervalSeconds;
                    lastProbeUtc = conn.LastProbeUtc;
                    lastActivityUtc = conn.LastActivityUtc;
                    consecutiveFailures = conn.ConsecutiveProbeFailures;
                    nextRetryUtc = conn.NextProbeRetryUtc;
                }

                if (client is null || !client.IsConnected)
                {
                    if (conn.TotalLeases > 0)
                    {
                        var targetConn = conn;
                        var failedClient = client;
                        _ = Task.Run(() => TriggerSilentReconnectAsync(targetConn, failedClient, "SSH connection was closed."));
                    }
                    continue;
                }

                if (jumpLease is not null)
                {
                    if (!jumpLease.AreAllHopsConnected())
                    {
                        var targetConn = conn;
                        var failedClient = client;
                        _ = Task.Run(() => TriggerSilentReconnectAsync(targetConn, failedClient, "SSH jump host connection was closed."));
                        continue;
                    }

                    if (expectedKeepAlive > 0)
                    {
                        jumpLease.SendKeepAlives();
                    }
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

                var shouldProbe = systemResumed
                    || networkChanged
                    || (consecutiveFailures > 0 && nowUtc >= nextRetryUtc)
                    || (nowUtc - lastProbeUtc >= ActiveProbeInterval && nowUtc - lastActivityUtc >= ActiveProbeInterval);

                if (shouldProbe)
                {
                    var targetConn = conn;
                    var targetClient = client;
                    var forceProbe = systemResumed || networkChanged;
                    _ = Task.Run(() => ProbeAndRecoverConnectionAsync(targetConn, targetClient, forceProbe));
                }
            }
        }
        finally
        {
            Volatile.Write(ref _healthCheckInProgress, 0);
        }
    }

    private async Task ProbeAndRecoverConnectionAsync(SharedSshConnection conn, SshClient expectedClient, bool forceProbe)
    {
        if (_disposed || Interlocked.CompareExchange(ref conn.ProbeInProgress, 1, 0) != 0)
        {
            return;
        }

        try
        {
            if (_disposed || conn.IsReconnecting || !ReferenceEquals(conn.Client, expectedClient))
            {
                return;
            }

            if (!expectedClient.IsConnected)
            {
                await TriggerSilentReconnectAsync(conn, expectedClient, "SSH connection was closed.").ConfigureAwait(false);
                return;
            }

            int expectedKeepAlive;
            bool probeEnabled;
            lock (conn.SyncRoot)
            {
                expectedKeepAlive = conn.KeepAliveIntervalSeconds;
                probeEnabled = conn.EnableActiveConnectionProbe;
            }

            // 1. Send protocol-level null/ignore keep-alive packet when keep-alive is enabled.
            if (expectedKeepAlive > 0)
            {
                try
                {
#pragma warning disable CS0618
                    expectedClient.SendKeepAlive();
#pragma warning restore CS0618
                }
                catch (Exception ex)
                {
                    await TriggerSilentReconnectAsync(conn, expectedClient, $"Keep-alive packet failed: {ex.Message}").ConfigureAwait(false);
                    return;
                }
            }

            // 2. Send fault-tolerant round-trip no-op probe (requires 3 consecutive failures before tearing down a live socket).
            if (probeEnabled && (expectedKeepAlive > 0 || forceProbe))
            {
                var (alive, failReason) = await ProbeSshRoundTripAsync(expectedClient, ActiveProbeTimeout).ConfigureAwait(false);
                if (!alive)
                {
                    if (!expectedClient.IsConnected)
                    {
                        await TriggerSilentReconnectAsync(conn, expectedClient, failReason).ConfigureAwait(false);
                        return;
                    }

                    if (!_isNetworkAvailable)
                    {
                        return;
                    }

                    int failureCount;
                    lock (conn.SyncRoot)
                    {
                        failureCount = ++conn.ConsecutiveProbeFailures;
                        conn.NextProbeRetryUtc = DateTimeOffset.UtcNow + ProbeRetryDelay;
                    }

                    if (failureCount >= MaxConsecutiveProbeFailures)
                    {
                        await TriggerSilentReconnectAsync(
                            conn,
                            expectedClient,
                            $"{failReason} ({failureCount} consecutive failures)").ConfigureAwait(false);
                    }
                    return;
                }
            }

            if (_disposed || conn.IsReconnecting || !ReferenceEquals(conn.Client, expectedClient))
            {
                return;
            }

            lock (conn.SyncRoot)
            {
                var now = DateTimeOffset.UtcNow;
                conn.LastProbeUtc = now;
                conn.LastActivityUtc = now;
                conn.ConsecutiveProbeFailures = 0;
            }

            // 3. Verify all active port forwards are still started and attached to the client.
            List<(ForwardedPort Port, SshPortForwardRule Rule)>? forwardsToRestart = null;
            HashSet<ForwardedPort>? attachedPorts = null;
            try
            {
                attachedPorts = expectedClient.ForwardedPorts.ToHashSet();
            }
            catch
            {
                // Ignore if client transitioned concurrently.
            }

            lock (conn.SyncRoot)
            {
                foreach (var entry in conn.ActivePortForwards.Values)
                {
                    var isAttached = attachedPorts is null || attachedPorts.Contains(entry.Port);
                    if (!entry.Port.IsStarted || !isAttached)
                    {
                        forwardsToRestart ??= [];
                        forwardsToRestart.Add(entry);
                    }
                }
            }

            if (forwardsToRestart is not null)
            {
                foreach (var (port, rule) in forwardsToRestart)
                {
                    if (_disposed || conn.IsReconnecting || !ReferenceEquals(conn.Client, expectedClient))
                    {
                        return;
                    }

                    await RestartSinglePortForwardAsync(conn, rule, port).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            Volatile.Write(ref conn.ProbeInProgress, 0);
        }
    }

    private static async Task<(bool Alive, string FailureReason)> ProbeSshRoundTripAsync(SshClient client, TimeSpan timeout)
    {
        if (!client.IsConnected)
        {
            return (false, "SSH connection is no longer connected.");
        }

        var probeCts = new CancellationTokenSource(timeout);
        var execTask = Task.Run(async () =>
        {
            SshCommand? cmd = null;
            try
            {
                cmd = client.CreateCommand(":");
                cmd.CommandTimeout = timeout;
                await cmd.ExecuteAsync(probeCts.Token).ConfigureAwait(false);
                return client.IsConnected
                    ? (true, string.Empty)
                    : (false, "SSH connection closed during keep-alive probe.");
            }
            catch (Exception ex) when (ex is SshConnectionException or SshOperationTimeoutException or SocketException or IOException or ObjectDisposedException or OperationCanceledException)
            {
                return (false, string.IsNullOrWhiteSpace(ex.Message) ? "SSH keep-alive probe failed." : ex.Message);
            }
            catch (SshException ex)
            {
                // A non-connection SshException (e.g. server rejected exec on a restricted forward-only account)
                // still proves the server replied over the live transport.
                return client.IsConnected
                    ? (true, string.Empty)
                    : (false, string.IsNullOrWhiteSpace(ex.Message) ? "SSH keep-alive probe failed." : ex.Message);
            }
            catch (Exception ex)
            {
                return client.IsConnected
                    ? (true, string.Empty)
                    : (false, ex.Message);
            }
            finally
            {
                if (cmd is not null)
                {
                    try { cmd.Dispose(); } catch { }
                }
                try { probeCts.Dispose(); } catch { }
            }
        });

        _ = execTask.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);

        var completed = await Task.WhenAny(execTask, Task.Delay(timeout)).ConfigureAwait(false);
        if (completed != execTask)
        {
            try { probeCts.Cancel(); } catch (ObjectDisposedException) { }
            return (false, "SSH keep-alive probe timed out.");
        }

        return await execTask.ConfigureAwait(false);
    }

    private async Task RestartSinglePortForwardAsync(SharedSshConnection conn, SshPortForwardRule rule, ForwardedPort deadPort)
    {
        await conn.ConnectLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed || conn.IsReconnecting)
            {
                return;
            }

            bool isTracked;
            lock (conn.SyncRoot)
            {
                isTracked = conn.ActivePortForwards.TryGetValue(rule.Id, out var current) &&
                            ReferenceEquals(current.Port, deadPort);
            }

            if (!isTracked)
            {
                return;
            }

            var client = conn.Client;
            if (client is null || !client.IsConnected)
            {
                conn.ConnectLock.Release();
                try
                {
                    await TriggerSilentReconnectAsync(conn, client, "SSH connection lost while checking port forward.").ConfigureAwait(false);
                }
                finally
                {
                    await conn.ConnectLock.WaitAsync().ConfigureAwait(false);
                }
                return;
            }

            try
            {
                if (deadPort.IsStarted)
                {
                    deadPort.Stop();
                }
            }
            catch { }
            try { client.RemoveForwardedPort(deadPort); } catch { }
            try { deadPort.Dispose(); } catch { }

            var boundHost = string.IsNullOrWhiteSpace(rule.BoundHost) ? "127.0.0.1" : rule.BoundHost.Trim();
            var targetHost = string.IsNullOrWhiteSpace(rule.TargetHost) ? "127.0.0.1" : rule.TargetHost.Trim();
            var boundPort = (uint)Math.Clamp(rule.BoundPort, 1, 65535);
            var targetPort = (uint)Math.Clamp(rule.TargetPort, 1, 65535);

            var replacement = CreateConfiguredForwardedPort(conn, rule, boundHost, boundPort, targetHost, targetPort);
            try
            {
                client.AddForwardedPort(replacement);
                replacement.Start();

                lock (conn.SyncRoot)
                {
                    conn.ActivePortForwards[rule.Id] = (replacement, rule);
                }

                _uiDispatcher.Post(() =>
                {
                    rule.IsReconnecting = false;
                    rule.IsProfileConnected = true;
                    rule.IsActive = replacement.IsStarted;
                    rule.StatusText = replacement.IsStarted ? "Active" : "Stopped";
                });
                PoolStateChanged?.Invoke(this, EventArgs.Empty);
            }
            catch (Exception ex) when (!client.IsConnected || ex is SshConnectionException or SshOperationTimeoutException or SocketException or IOException or ObjectDisposedException)
            {
                try { client.RemoveForwardedPort(replacement); } catch { }
                try { replacement.Dispose(); } catch { }

                conn.ConnectLock.Release();
                try
                {
                    await TriggerSilentReconnectAsync(conn, client, ex.Message).ConfigureAwait(false);
                }
                finally
                {
                    await conn.ConnectLock.WaitAsync().ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                try { client.RemoveForwardedPort(replacement); } catch { }
                try { replacement.Dispose(); } catch { }

                HandleUnexpectedPortStop(conn, rule, deadPort, $"Error: {ex.Message}");
            }
        }
        finally
        {
            conn.ConnectLock.Release();
        }
    }

    private async Task TriggerSilentReconnectAsync(SharedSshConnection conn, SshClient? failedClient, string reason)
    {
        if (_disposed)
        {
            return;
        }

        var shouldAttemptNow = false;
        var shouldFallbackError = false;
        List<SshPortForwardRule>? pendingRulesForUi = null;

        await conn.ConnectLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed)
            {
                return;
            }

            if (conn.TotalLeases == 0)
            {
                RemoveAndDisposeConnection(conn);
                return;
            }

            if (conn.IsReconnecting)
            {
                return;
            }

            // Another reconnect already replaced the failed client with a live one.
            if (failedClient is not null && conn.Client is not null && !ReferenceEquals(conn.Client, failedClient))
            {
                return;
            }

            if (conn.LastProfile is null)
            {
                shouldFallbackError = true;
            }
            else
            {
                List<ForwardedPort> deadPorts;
                lock (conn.SyncRoot)
                {
                    conn.IsReconnecting = true;
                    conn.ReconnectAttemptCount = 0;
                    conn.NextReconnectAttemptUtc = DateTimeOffset.UtcNow;
                    conn.ReconnectCts ??= new CancellationTokenSource();

                    deadPorts = new List<ForwardedPort>(conn.ActivePortForwards.Count);
                    foreach (var (ruleId, entry) in conn.ActivePortForwards)
                    {
                        deadPorts.Add(entry.Port);
                        conn.PendingReconnectPortForwards[ruleId] = entry.Rule;
                    }
                    conn.ActivePortForwards.Clear();
                    pendingRulesForUi = conn.PendingReconnectPortForwards.Values.ToList();
                }

                // Notify terminal sessions BEFORE disposing client so they detach dead streams without releasing leases.
                conn.RaiseConnectionReconnecting(reason);

                foreach (var port in deadPorts)
                {
                    try
                    {
                        if (port.IsStarted)
                        {
                            port.Stop();
                        }
                    }
                    catch { }
                    try { conn.Client?.RemoveForwardedPort(port); } catch { }
                    try { port.Dispose(); } catch { }
                }

                DisposeClient(conn, preserveCachedPassword: true);

                lock (_poolLock)
                {
                    EnsureHealthTimerStateLocked();
                }

                shouldAttemptNow = true;
            }
        }
        finally
        {
            conn.ConnectLock.Release();
        }

        if (shouldFallbackError)
        {
            HandleConnectionError(conn, reason);
            return;
        }

        if (pendingRulesForUi is { Count: > 0 })
        {
            var uiRules = pendingRulesForUi;
            _uiDispatcher.Post(() =>
            {
                foreach (var rule in uiRules)
                {
                    rule.IsActive = false;
                    rule.IsProfileConnected = false;
                    rule.IsReconnecting = true;
                    rule.StatusText = "Reconnecting...";
                }
            });
        }

        PoolStateChanged?.Invoke(this, EventArgs.Empty);

        if (shouldAttemptNow)
        {
            await ExecuteSilentReconnectAttemptAsync(conn, reason).ConfigureAwait(false);
        }
    }

    private async Task ExecuteSilentReconnectAttemptAsync(SharedSshConnection conn, string reason)
    {
        if (_disposed || !conn.IsReconnecting || Interlocked.CompareExchange(ref conn.ReconnectInProgress, 1, 0) != 0)
        {
            return;
        }

        try
        {
            string? authFailureMessage = null;
            var reconnected = false;
            List<(SshPortForwardRule Rule, bool Started, string Status)>? forwardResults = null;

            await conn.ConnectLock.WaitAsync().ConfigureAwait(false);
            try
            {
                if (_disposed || !conn.IsReconnecting)
                {
                    return;
                }

                if (conn.TotalLeases == 0)
                {
                    CancellationTokenSource? ctsToDispose;
                    lock (conn.SyncRoot)
                    {
                        conn.IsReconnecting = false;
                        ctsToDispose = conn.ReconnectCts;
                        conn.ReconnectCts = null;
                    }
                    CancelAndDisposeCts(ctsToDispose);
                    RemoveAndDisposeConnection(conn);
                    return;
                }

                var baseProfile = conn.LastProfile;
                if (baseProfile is null)
                {
                    authFailureMessage = reason;
                }
                else
                {
                    var reconnectProfile = baseProfile.Clone();
                    if (string.IsNullOrEmpty(reconnectProfile.SavedPassword) && !string.IsNullOrEmpty(conn.CachedSessionPassword))
                    {
                        reconnectProfile.SavedPassword = conn.CachedSessionPassword;
                    }
                    reconnectProfile.TimeoutSeconds = Math.Clamp(Math.Min(reconnectProfile.TimeoutSeconds, 15), 1, 15);

                    var reconnectToken = conn.ReconnectCts?.Token ?? CancellationToken.None;
                    using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(reconnectToken);
                    linkedCts.CancelAfter(TimeSpan.FromSeconds(20));

                    try
                    {
                        await EnsureConnectedLockedAsync(
                            conn,
                            reconnectProfile,
                            logCallback: null,
                            promptCallback: static (_, _) => Task.FromResult<string?>(null),
                            linkedCts.Token).ConfigureAwait(false);

                        if (conn.Client is not { IsConnected: true } newClient)
                        {
                            throw new SshConnectionException("SSH reconnection did not complete.");
                        }

                        List<SshPortForwardRule> rulesToRestore;
                        lock (conn.SyncRoot)
                        {
                            rulesToRestore = conn.PendingReconnectPortForwards.Values.ToList();
                            conn.PendingReconnectPortForwards.Clear();
                        }

                        if (rulesToRestore.Count > 0)
                        {
                            forwardResults = new List<(SshPortForwardRule, bool, string)>(rulesToRestore.Count);
                            foreach (var rule in rulesToRestore)
                            {
                                var boundHost = string.IsNullOrWhiteSpace(rule.BoundHost) ? "127.0.0.1" : rule.BoundHost.Trim();
                                var targetHost = string.IsNullOrWhiteSpace(rule.TargetHost) ? "127.0.0.1" : rule.TargetHost.Trim();
                                var boundPort = (uint)Math.Clamp(rule.BoundPort, 1, 65535);
                                var targetPort = (uint)Math.Clamp(rule.TargetPort, 1, 65535);

                                var forwardedPort = CreateConfiguredForwardedPort(conn, rule, boundHost, boundPort, targetHost, targetPort);
                                try
                                {
                                    newClient.AddForwardedPort(forwardedPort);
                                    forwardedPort.Start();
                                    lock (conn.SyncRoot)
                                    {
                                        conn.ActivePortForwards[rule.Id] = (forwardedPort, rule);
                                    }
                                    forwardResults.Add((rule, forwardedPort.IsStarted, forwardedPort.IsStarted ? "Active" : "Stopped"));
                                }
                                catch (Exception ex)
                                {
                                    try { newClient.RemoveForwardedPort(forwardedPort); } catch { }
                                    try { forwardedPort.Dispose(); } catch { }
                                    forwardResults.Add((rule, false, $"Error: {ex.Message}"));
                                }
                            }
                        }

                        CancellationTokenSource? oldCts;
                        lock (conn.SyncRoot)
                        {
                            conn.IsReconnecting = false;
                            conn.ReconnectAttemptCount = 0;
                            conn.LastProbeUtc = DateTimeOffset.UtcNow;
                            oldCts = conn.ReconnectCts;
                            conn.ReconnectCts = null;
                        }
                        CancelAndDisposeCts(oldCts);
                        reconnected = true;
                    }
                    catch (SshAuthenticationException ex)
                    {
                        CancellationTokenSource? oldCts;
                        lock (conn.SyncRoot)
                        {
                            conn.IsReconnecting = false;
                            oldCts = conn.ReconnectCts;
                            conn.ReconnectCts = null;
                        }
                        CancelAndDisposeCts(oldCts);
                        authFailureMessage = ex.Message;
                    }
                    catch (OperationCanceledException) when (reconnectToken.IsCancellationRequested)
                    {
                        return;
                    }
                    catch
                    {
                        lock (conn.SyncRoot)
                        {
                            var attempt = conn.ReconnectAttemptCount++;
                            var delay = ReconnectBackoffDelays[Math.Min(attempt, ReconnectBackoffDelays.Length - 1)];
                            conn.NextReconnectAttemptUtc = DateTimeOffset.UtcNow + delay;
                            conn.IsReconnecting = true;
                        }

                        lock (_poolLock)
                        {
                            EnsureHealthTimerStateLocked();
                        }
                    }
                }
            }
            finally
            {
                conn.ConnectLock.Release();
            }

            if (authFailureMessage is not null)
            {
                HandleConnectionError(conn, authFailureMessage);
                return;
            }

            if (reconnected)
            {
                if (forwardResults is { Count: > 0 })
                {
                    var results = forwardResults;
                    _uiDispatcher.Post(() =>
                    {
                        foreach (var (rule, started, status) in results)
                        {
                            rule.IsReconnecting = false;
                            rule.IsProfileConnected = true;
                            rule.IsActive = started;
                            rule.StatusText = status;
                        }
                    });
                }

                conn.RaiseConnectionReconnected();
                PoolStateChanged?.Invoke(this, EventArgs.Empty);
            }
        }
        finally
        {
            Volatile.Write(ref conn.ReconnectInProgress, 0);
        }
    }

    private static void CancelAndDisposeCts(CancellationTokenSource? cts)
    {
        if (cts is null)
        {
            return;
        }

        try { cts.Cancel(); } catch { }
        try { cts.Dispose(); } catch { }
    }

    private async Task<JumpTunnelLease?> EstablishJumpTunnelChainAsync(
        SshConnectionProfile targetProfile,
        Action<string>? logCallback,
        Func<AuthPromptRequest, CancellationToken, Task<string?>>? promptCallback,
        CancellationToken cancellationToken,
        Action<string>? onHopError = null)
    {
        var chain = ResolveJumpHostChain(targetProfile);
        if (chain.Count == 0)
        {
            return null;
        }

        var lease = new JumpTunnelLease();
        string? nextLocalHost = null;
        int? nextLocalPort = null;

        try
        {
            for (var i = 0; i < chain.Count; i++)
            {
                var hop = chain[i];
                var nextTarget = i + 1 < chain.Count ? chain[i + 1] : targetProfile;
                var nextHost = nextTarget.Host.Trim();
                var nextPort = (uint)(nextTarget.Port is > 0 and <= 65535 ? nextTarget.Port : 22);
                var hopKeepAlive = NormalizeKeepAliveSeconds(hop.KeepAliveIntervalSeconds, GetDefaultKeepAliveSeconds());

                logCallback?.Invoke($"Connecting via jump host {hop.DisplayEndpoint}...");

                if (i == 0 && ShouldUseTcpKeepAliveTunnel(hop, nextLocalHost))
                {
                    var hopTimeout = TimeSpan.FromSeconds(Math.Clamp(hop.TimeoutSeconds, 1, 600));
                    var firstHopTunnel = await TcpKeepAliveTunnel.ConnectAsync(
                        hop.Host.Trim(),
                        hop.Port is > 0 and <= 65535 ? hop.Port : 22,
                        hopKeepAlive,
                        hopTimeout,
                        cancellationToken).ConfigureAwait(false);
                    lease.FirstHopTransportLease = firstHopTunnel;
                    nextLocalHost = firstHopTunnel.LocalHost;
                    nextLocalPort = firstHopTunnel.LocalPort;
                }

                var (info, authCts, isCanceled, _, getHostKeyBlob) = await PrepareConnectionInfoAsync(
                    hop,
                    logCallback,
                    promptCallback,
                    cancellationToken,
                    nextLocalHost,
                    nextLocalPort).ConfigureAwait(false);

                var hopClient = new SshClient(info)
                {
                    KeepAliveInterval = ResolveKeepAliveInterval(hopKeepAlive)
                };
                hopClient.HostKeyReceived += (_, e) => OnHostKeyReceived(hop, logCallback, e, getHostKeyBlob);
                if (onHopError is not null)
                {
                    var hopEndpoint = hop.DisplayEndpoint;
                    hopClient.ErrorOccurred += (_, e) => onHopError($"Jump host {hopEndpoint}: {e.Exception.Message}");
                }

                try
                {
                    await hopClient.ConnectAsync(authCts.Token).ConfigureAwait(false);
                    if (!hopClient.IsConnected)
                    {
                        throw new SshConnectionException($"Jump host connection to {hop.DisplayEndpoint} did not complete.");
                    }

                    var forwardedPort = new ForwardedPortLocal("127.0.0.1", 0, nextHost, nextPort);
                    hopClient.AddForwardedPort(forwardedPort);
                    forwardedPort.Start();

                    if (!forwardedPort.IsStarted || forwardedPort.BoundPort == 0)
                    {
                        throw new SshConnectionException($"Failed to open local tunnel through jump host {hop.DisplayEndpoint}.");
                    }

                    lease.AddHop(hopClient, forwardedPort);
                    nextLocalHost = "127.0.0.1";
                    nextLocalPort = (int)forwardedPort.BoundPort;
                }
                catch (OperationCanceledException) when (isCanceled())
                {
                    try { hopClient.Dispose(); } catch { }
                    throw new SshAuthenticationException($"Jump host authentication canceled for {hop.DisplayEndpoint}.");
                }
                catch
                {
                    try { hopClient.Dispose(); } catch { }
                    throw;
                }
                finally
                {
                    authCts.Dispose();
                }
            }

            lease.LocalHost = nextLocalHost ?? "127.0.0.1";
            lease.LocalPort = nextLocalPort ?? targetProfile.Port;
            return lease;
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    private async Task EnsureConnectedLockedAsync(
        SharedSshConnection conn,
        SshConnectionProfile profile,
        Action<string>? logCallback,
        Func<AuthPromptRequest, CancellationToken, Task<string?>>? promptCallback,
        CancellationToken cancellationToken)
    {
        DisposeClient(conn, preserveCachedPassword: true);

        var jumpLease = await EstablishJumpTunnelChainAsync(
            profile,
            logCallback,
            promptCallback,
            cancellationToken,
            reason => NotifyConnectionSuspectedDead(conn, reason)).ConfigureAwait(false);

        TcpKeepAliveTunnel? tcpTunnel = null;
        SshClient? client = null;
        CancellationTokenSource? authCts = null;
        Func<bool> isCanceled = static () => false;
        string? pendingHostKeyLine = null;

        try
        {
            var keepAliveSeconds = NormalizeKeepAliveSeconds(profile.KeepAliveIntervalSeconds, GetDefaultKeepAliveSeconds());
            if (jumpLease is null && ShouldUseTcpKeepAliveTunnel(profile, null))
            {
                var connectTimeout = TimeSpan.FromSeconds(Math.Clamp(profile.TimeoutSeconds, 1, 600));
                tcpTunnel = await TcpKeepAliveTunnel.ConnectAsync(
                    profile.Host.Trim(),
                    profile.Port is > 0 and <= 65535 ? profile.Port : 22,
                    keepAliveSeconds,
                    connectTimeout,
                    cancellationToken).ConfigureAwait(false);
            }

            var prepared = await PrepareConnectionInfoAsync(
                profile,
                logCallback,
                promptCallback,
                cancellationToken,
                jumpLease?.LocalHost ?? tcpTunnel?.LocalHost,
                jumpLease?.LocalPort ?? tcpTunnel?.LocalPort).ConfigureAwait(false);

            authCts = prepared.AuthCts;
            isCanceled = prepared.IsCanceled;

            client = new SshClient(prepared.Info)
            {
                KeepAliveInterval = ResolveKeepAliveInterval(keepAliveSeconds)
            };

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

            var createdClient = client;
            client.HostKeyReceived += (_, e) => OnHostKeyReceived(profile, CaptureHostKeyLog, e, prepared.GetLastMlDsaHostKeyBlob);
            client.ErrorOccurred += (_, e) =>
            {
                if (!ReferenceEquals(conn.Client, createdClient) || conn.IsReconnecting)
                {
                    return;
                }

                _ = Task.Run(() => TriggerSilentReconnectAsync(conn, createdClient, e.Exception.Message));
            };

            await client.ConnectAsync(authCts.Token).ConfigureAwait(false);
            if (!client.IsConnected)
            {
                throw new SshConnectionException("SSH handshake did not complete.");
            }

            var nowUtc = DateTimeOffset.UtcNow;
            conn.Client = client;
            conn.JumpTunnelLease = jumpLease;
            conn.TransportLease = tcpTunnel;
            conn.LastProfile = profile.Clone();
            conn.KeepAliveIntervalSeconds = keepAliveSeconds;
            conn.CachedSessionPassword = prepared.GetCapturedPassword() ?? conn.CachedSessionPassword;
            conn.LastProbeUtc = nowUtc;
            conn.LastActivityUtc = nowUtc;
            conn.ConsecutiveProbeFailures = 0;
            conn.NextProbeRetryUtc = DateTimeOffset.MinValue;
            conn.EnableActiveConnectionProbe = profile.EnableActiveConnectionProbe;
            conn.IsReconnecting = false;
            conn.ReconnectAttemptCount = 0;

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
            if (client is not null) { try { client.Dispose(); } catch { } }
            jumpLease?.Dispose();
            tcpTunnel?.Dispose();
            conn.Client = null;
            conn.JumpTunnelLease = null;
            conn.TransportLease = null;
            if (!conn.IsReconnecting)
            {
                conn.CachedSessionPassword = null;
            }
            throw new SshAuthenticationException("Authentication canceled by user.");
        }
        catch
        {
            if (!string.IsNullOrWhiteSpace(pendingHostKeyLine))
            {
                logCallback?.Invoke(pendingHostKeyLine);
            }
            if (client is not null) { try { client.Dispose(); } catch { } }
            jumpLease?.Dispose();
            tcpTunnel?.Dispose();
            conn.Client = null;
            conn.JumpTunnelLease = null;
            conn.TransportLease = null;
            if (!conn.IsReconnecting)
            {
                conn.CachedSessionPassword = null;
            }
            throw;
        }
        finally
        {
            authCts?.Dispose();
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
        CancellationToken cancellationToken,
        string? overrideHost = null,
        int? overridePort = null)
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

        var connectHost = !string.IsNullOrWhiteSpace(overrideHost) ? overrideHost : trimmedHost;
        var connectPort = overridePort is > 0 and <= 65535 ? overridePort.Value : targetPort;
        var (info, getLastMlDsaHostKeyBlob) = BuildConnectionInfo(
            profile,
            connectHost,
            connectPort,
            trimmedUser,
            timeoutSeconds,
            authMethods,
            ignoreProxy: !string.IsNullOrWhiteSpace(overrideHost));
        return (info, authCts, () => userCanceledAuth, () => string.IsNullOrEmpty(capturedPassword) ? null : capturedPassword, getLastMlDsaHostKeyBlob);
    }

    private void HandleConnectionError(SharedSshConnection conn, string message)
    {
        List<(ForwardedPort Port, SshPortForwardRule Rule)> forwards;
        List<SshPortForwardRule> pendingForwards;
        CancellationTokenSource? reconnectCts;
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
                                     conn.PendingReconnectPortForwards.Count > 0 ||
                                     conn.ActiveTerminalIds.Count > 0;
                forwards = conn.ActivePortForwards.Values.ToList();
                conn.ActivePortForwards.Clear();
                pendingForwards = conn.PendingReconnectPortForwards.Values.ToList();
                conn.PendingReconnectPortForwards.Clear();
                conn.ActiveTerminalIds.Clear();
                conn.IsReconnecting = false;
                reconnectCts = conn.ReconnectCts;
                conn.ReconnectCts = null;
            }

            EnsureHealthTimerStateLocked();
        }

        CancelAndDisposeCts(reconnectCts);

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
                rule.IsReconnecting = false;
                rule.IsActive = false;
                rule.IsProfileConnected = false;
                rule.StatusText = $"Error: {message}";
            }

            foreach (var rule in pendingForwards)
            {
                rule.IsReconnecting = false;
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
        CancellationTokenSource? reconnectCts;
        lock (_poolLock)
        {
            if (_connections.TryGetValue(conn.Key, out var current) && ReferenceEquals(current, conn))
            {
                _connections.Remove(conn.Key);
            }

            lock (conn.SyncRoot)
            {
                conn.IsReconnecting = false;
                reconnectCts = conn.ReconnectCts;
                conn.ReconnectCts = null;
            }

            EnsureHealthTimerStateLocked();
        }

        CancelAndDisposeCts(reconnectCts);
        DisposeClient(conn);
        PoolStateChanged?.Invoke(this, EventArgs.Empty);
    }

    private static void DisposeClient(SharedSshConnection conn, bool preserveCachedPassword = false)
    {
        var client = conn.Client;
        var jumpLease = conn.JumpTunnelLease;
        var transportLease = conn.TransportLease;
        conn.Client = null;
        conn.JumpTunnelLease = null;
        conn.TransportLease = null;
        if (!preserveCachedPassword)
        {
            conn.CachedSessionPassword = null;
        }

        if (client is not null)
        {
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

        if (jumpLease is not null)
        {
            try
            {
                jumpLease.Dispose();
            }
            catch
            {
                // Ignore jump tunnel teardown errors.
            }
        }

        if (transportLease is not null)
        {
            try
            {
                transportLease.Dispose();
            }
            catch
            {
                // Ignore transport keep-alive tunnel teardown errors.
            }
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
        AuthenticationMethod[] authMethods,
        bool ignoreProxy = false)
    {
        ConnectionInfo info;
        if (!ignoreProxy
            && Enum.TryParse<ProxyTypes>(profile.ProxyType, ignoreCase: true, out var proxyType)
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
        NetworkChange.NetworkAvailabilityChanged -= OnNetworkAvailabilityChanged;
        NetworkChange.NetworkAddressChanged -= OnNetworkAddressChanged;
        try
        {
            _healthTimer.Dispose();
        }
        catch { }

        DisposeAll();
        _powerInhibitor.Dispose();
    }
}
