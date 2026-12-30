using System.Buffers;
using System.Net;
using System.Net.Sockets;

namespace SimpleSSH.Core.Services;

/// <summary>
/// Loopback TCP proxy that enables OS kernel-level <c>SO_KEEPALIVE</c> on the outbound socket
/// to work around SSH.NET leaving TCP keep-alive disabled on its internal socket.
/// </summary>
public sealed class TcpKeepAliveTunnel : IDisposable
{
    private readonly CancellationTokenSource _pumpCts = new();
    private readonly TcpListener _listener;
    private readonly TcpClient _remoteClient;
    private readonly Socket _remoteSocket;
    private Socket? _localSocket;
    private int _disposed;

    private TcpKeepAliveTunnel(TcpListener listener, TcpClient remoteClient, int localPort)
    {
        _listener = listener;
        _remoteClient = remoteClient;
        _remoteSocket = remoteClient.Client;
        LocalPort = localPort;
    }

    public string LocalHost { get; } = "127.0.0.1";

    public int LocalPort { get; }

    public static async Task<TcpKeepAliveTunnel> ConnectAsync(
        string targetHost,
        int targetPort,
        int keepAliveSeconds,
        TimeSpan connectTimeout,
        CancellationToken cancellationToken)
    {
        var remoteClient = new TcpClient();
        TcpListener? listener = null;
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            if (connectTimeout > TimeSpan.Zero && connectTimeout < TimeSpan.FromMinutes(10))
            {
                timeoutCts.CancelAfter(connectTimeout);
            }

            await remoteClient.ConnectAsync(targetHost, targetPort, timeoutCts.Token).ConfigureAwait(false);
            ConfigureKeepAlive(remoteClient.Client, keepAliveSeconds);

            listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start(backlog: 1);
            var localPort = ((IPEndPoint)listener.LocalEndpoint).Port;

            var tunnel = new TcpKeepAliveTunnel(listener, remoteClient, localPort);
            _ = Task.Run(() => tunnel.AcceptAndPumpAsync());
            return tunnel;
        }
        catch
        {
            try { listener?.Stop(); } catch { }
            try { remoteClient.Dispose(); } catch { }
            throw;
        }
    }

    private static void ConfigureKeepAlive(Socket socket, int keepAliveSeconds)
    {
        try
        {
            socket.NoDelay = true;
        }
        catch { }

        try
        {
            socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
        }
        catch { }

        var idleSeconds = keepAliveSeconds > 0
            ? Math.Clamp(keepAliveSeconds / 2, 10, 30)
            : 15;

        try
        {
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime, idleSeconds);
        }
        catch (SocketException) { }
        catch (PlatformNotSupportedException) { }

        try
        {
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveInterval, 5);
        }
        catch (SocketException) { }
        catch (PlatformNotSupportedException) { }

        try
        {
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveRetryCount, 10);
        }
        catch (SocketException) { }
        catch (PlatformNotSupportedException) { }
    }

    private async Task AcceptAndPumpAsync()
    {
        var ct = _pumpCts.Token;
        try
        {
            var localSocket = await _listener.AcceptSocketAsync(ct).ConfigureAwait(false);
            try { _listener.Stop(); } catch { }

            try
            {
                localSocket.NoDelay = true;
            }
            catch { }

            if (Volatile.Read(ref _disposed) != 0)
            {
                try { localSocket.Dispose(); } catch { }
                return;
            }

            Volatile.Write(ref _localSocket, localSocket);

            var c2s = PumpAsync(localSocket, _remoteSocket, ct);
            var s2c = PumpAsync(_remoteSocket, localSocket, ct);
            await Task.WhenAny(c2s, s2c).ConfigureAwait(false);
        }
        catch
        {
            // Listener stopped or socket accept/pump canceled during shutdown.
        }
        finally
        {
            Dispose();
        }
    }

    private static async Task PumpAsync(Socket source, Socket destination, CancellationToken cancellationToken)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(65536);
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var bytesRead = await source.ReceiveAsync(buffer.AsMemory(), SocketFlags.None, cancellationToken)
                    .ConfigureAwait(false);
                if (bytesRead <= 0)
                {
                    break;
                }

                var sentTotal = 0;
                while (sentTotal < bytesRead)
                {
                    var sent = await destination.SendAsync(
                        buffer.AsMemory(sentTotal, bytesRead - sentTotal),
                        SocketFlags.None,
                        cancellationToken).ConfigureAwait(false);
                    if (sent <= 0)
                    {
                        return;
                    }

                    sentTotal += sent;
                }
            }
        }
        catch
        {
            // Expected on EOF, network drop, or Dispose().
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        try { _pumpCts.Cancel(); } catch { }
        try { _listener.Stop(); } catch { }

        var local = Interlocked.Exchange(ref _localSocket, null);
        ShutdownAndDispose(local);

        try { _remoteSocket.Shutdown(SocketShutdown.Both); } catch { }
        try { _remoteClient.Dispose(); } catch { }

        try { _pumpCts.Dispose(); } catch { }
    }

    private static void ShutdownAndDispose(Socket? socket)
    {
        if (socket is null)
        {
            return;
        }

        try { socket.Shutdown(SocketShutdown.Both); } catch { }
        try { socket.Dispose(); } catch { }
    }
}
