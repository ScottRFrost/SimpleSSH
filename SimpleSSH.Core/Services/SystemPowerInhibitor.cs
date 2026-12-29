using System.Diagnostics;
using System.Runtime.InteropServices;

namespace SimpleSSH.Core.Services;

/// <summary>
/// Prevents OS idle sleep (while still allowing the display to turn off) when active SSH sessions exist.
/// Safe and best-effort across Windows, macOS, and Linux Desktop.
/// </summary>
public sealed class SystemPowerInhibitor : IDisposable
{
    private const uint EsContinuous = 0x80000000u;
    private const uint EsSystemRequired = 0x00000001u;

    private readonly object _sync = new();
    private bool _active;
    private bool _disposed;

    // Windows dedicated worker thread (SetThreadExecutionState is thread-affine).
    private AutoResetEvent? _winSignal;
    private Thread? _winThread;
    private volatile bool _winDesiredActive;
    private volatile bool _winStopRequested;

    // macOS / Linux helper process.
    private Process? _helperProcess;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint SetThreadExecutionState(uint esFlags);

    public void SetActive(bool active)
    {
        lock (_sync)
        {
            if (_disposed || _active == active)
            {
                return;
            }

            _active = active;

            if (OperatingSystem.IsWindows())
            {
                SetWindowsInhibitionLocked(active);
            }
            else if (OperatingSystem.IsMacOS())
            {
                SetProcessInhibitionLocked(active, "/usr/bin/caffeinate", $"-i -w {Environment.ProcessId}");
            }
            else if (OperatingSystem.IsLinux() && !OperatingSystem.IsAndroid())
            {
                SetProcessInhibitionLocked(active, "systemd-inhibit", "--what=idle --who=SimpleSSH --why=\"Active SSH connection\" sleep infinity");
            }
        }
    }

    private void SetWindowsInhibitionLocked(bool active)
    {
        _winDesiredActive = active;

        if (_winThread is null)
        {
            if (!active)
            {
                return;
            }

            _winStopRequested = false;
            _winSignal = new AutoResetEvent(false);
            _winThread = new Thread(WindowsExecutionStateLoop)
            {
                IsBackground = true,
                Name = "SimpleSSH.PowerInhibitor"
            };
            _winThread.Start();
            return;
        }

        try { _winSignal?.Set(); } catch { }
    }

    private void WindowsExecutionStateLoop()
    {
        var applied = false;
        try
        {
            while (!_winStopRequested)
            {
                var desired = _winDesiredActive;
                if (desired != applied)
                {
                    try
                    {
                        SetThreadExecutionState(desired ? (EsContinuous | EsSystemRequired) : EsContinuous);
                        applied = desired;
                    }
                    catch
                    {
                        // Best-effort only.
                    }
                }

                try
                {
                    _winSignal?.WaitOne();
                }
                catch
                {
                    break;
                }
            }
        }
        finally
        {
            if (applied)
            {
                try { SetThreadExecutionState(EsContinuous); } catch { }
            }
        }
    }

    private void SetProcessInhibitionLocked(bool active, string fileName, string arguments)
    {
        if (!active)
        {
            StopHelperProcessLocked();
            return;
        }

        if (_helperProcess is { HasExited: false })
        {
            return;
        }

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = fileName,
                Arguments = arguments,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            _helperProcess = Process.Start(psi);
        }
        catch
        {
            _helperProcess = null;
        }
    }

    private void StopHelperProcessLocked()
    {
        var proc = _helperProcess;
        _helperProcess = null;
        if (proc is null)
        {
            return;
        }

        try
        {
            if (!proc.HasExited)
            {
                proc.Kill(entireProcessTree: true);
            }
        }
        catch { }
        try { proc.Dispose(); } catch { }
    }

    public void Dispose()
    {
        Thread? threadToJoin = null;
        AutoResetEvent? signalToDispose = null;

        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _active = false;
            _winDesiredActive = false;
            _winStopRequested = true;

            StopHelperProcessLocked();

            threadToJoin = _winThread;
            signalToDispose = _winSignal;
            _winThread = null;
            _winSignal = null;
        }

        if (signalToDispose is not null)
        {
            try { signalToDispose.Set(); } catch { }
        }

        if (threadToJoin is not null && threadToJoin.IsAlive)
        {
            try { threadToJoin.Join(TimeSpan.FromSeconds(1)); } catch { }
        }

        try { signalToDispose?.Dispose(); } catch { }
    }
}
