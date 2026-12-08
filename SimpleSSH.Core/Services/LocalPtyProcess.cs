using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace SimpleSSH.Core.Services;

/// <summary>
/// Cross-platform interactive pseudo-terminal (PTY) process abstraction
/// (Windows ConPTY, Linux/macOS POSIX PTY, and pipe fallback).
/// </summary>
internal sealed class LocalPtyProcess : IDisposable
{
    private readonly Stream _inputStream;
    private readonly Stream _outputStream;
    private readonly Action<ushort, ushort> _resizeAction;
    private readonly Action _terminateAction;
    private readonly Action _disposeAction;
    private int _disposed;
    private volatile bool _hasExited;

    private LocalPtyProcess(
        Stream inputStream,
        Stream outputStream,
        Action<ushort, ushort> resizeAction,
        Action terminateAction,
        Action disposeAction)
    {
        _inputStream = inputStream;
        _outputStream = outputStream;
        _resizeAction = resizeAction;
        _terminateAction = terminateAction;
        _disposeAction = disposeAction;
    }

    public Stream InputStream => _inputStream;

    public Stream OutputStream => _outputStream;

    public bool HasExited => _hasExited;

    public event EventHandler? Exited;

    public static LocalPtyProcess Start(
        string shellCommand,
        string? arguments,
        ushort cols,
        ushort rows,
        string workingDirectory)
    {
        if (string.IsNullOrWhiteSpace(shellCommand))
        {
            shellCommand = LocalShellDefaults.GetDefaultShellCommand();
        }

        if (OperatingSystem.IsWindows())
        {
            return StartWindowsConPty(shellCommand.Trim(), arguments, cols, rows, workingDirectory);
        }

        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
        {
            try
            {
                return StartPosixPty(shellCommand.Trim(), arguments, cols, rows, workingDirectory);
            }
            catch
            {
                // Fall back to redirected pipes if PTY allocation fails.
            }
        }

        return StartProcessPipeFallback(shellCommand.Trim(), arguments, workingDirectory);
    }

    public void Resize(ushort cols, ushort rows)
    {
        if (_disposed != 0 || _hasExited)
        {
            return;
        }

        try
        {
            _resizeAction(cols, rows);
        }
        catch
        {
            // Ignore transient resize failures on teardown.
        }
    }

    public void Terminate()
    {
        if (_hasExited)
        {
            return;
        }

        try
        {
            _terminateAction();
        }
        catch
        {
            // Ignore termination races.
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        try
        {
            _terminateAction();
        }
        catch
        {
            // Ignore shutdown races.
        }

        try { _inputStream.Dispose(); } catch { }
        try { _outputStream.Dispose(); } catch { }

        try
        {
            _disposeAction();
        }
        catch
        {
            // Ignore handle cleanup failures.
        }
    }

    private void RaiseExited()
    {
        if (_hasExited)
        {
            return;
        }

        _hasExited = true;
        Exited?.Invoke(this, EventArgs.Empty);
    }

    #region Windows ConPTY

    private static LocalPtyProcess StartWindowsConPty(
        string shellCommand,
        string? arguments,
        ushort cols,
        ushort rows,
        string workingDirectory)
    {
        var sa = new Win32SecurityAttributes
        {
            nLength = Marshal.SizeOf<Win32SecurityAttributes>(),
            lpSecurityDescriptor = IntPtr.Zero,
            bInheritHandle = 0
        };

        if (!Win32CreatePipe(out var inRead, out var inWrite, ref sa, 0))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Failed to create ConPTY input pipe.");
        }

        if (!Win32CreatePipe(out var outRead, out var outWrite, ref sa, 0))
        {
            inRead.Dispose();
            inWrite.Dispose();
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Failed to create ConPTY output pipe.");
        }

        var pseudoConsole = IntPtr.Zero;
        var attributeList = IntPtr.Zero;
        var cmdLinePtr = IntPtr.Zero;
        var workDirPtr = IntPtr.Zero;
        var processHandle = IntPtr.Zero;
        var threadHandle = IntPtr.Zero;

        try
        {
            var size = new Win32Coord { X = (short)cols, Y = (short)rows };
            var hr = Win32CreatePseudoConsole(size, inRead, outWrite, 0, out pseudoConsole);
            if (hr != 0)
            {
                throw new Win32Exception(hr, $"CreatePseudoConsole failed (0x{hr:X8}).");
            }

            var attrSize = IntPtr.Zero;
            Win32InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref attrSize);
            attributeList = Marshal.AllocHGlobal(attrSize);
            if (!Win32InitializeProcThreadAttributeList(attributeList, 1, 0, ref attrSize))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "InitializeProcThreadAttributeList failed.");
            }

            const nint ProcThreadAttributePseudoconsole = 0x00020016;
            if (!Win32UpdateProcThreadAttribute(
                    attributeList,
                    0,
                    ProcThreadAttributePseudoconsole,
                    pseudoConsole,
                    (nint)IntPtr.Size,
                    IntPtr.Zero,
                    IntPtr.Zero))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "UpdateProcThreadAttribute failed.");
            }

            const int StartfUseStdHandles = 0x00000100;
            var startupInfo = new Win32StartupInfoEx
            {
                StartupInfo = new Win32StartupInfo
                {
                    cb = Marshal.SizeOf<Win32StartupInfoEx>(),
                    dwFlags = StartfUseStdHandles,
                    hStdInput = IntPtr.Zero,
                    hStdOutput = IntPtr.Zero,
                    hStdError = IntPtr.Zero
                },
                lpAttributeList = attributeList
            };

            var commandLine = BuildWindowsCommandLine(shellCommand, arguments);
            cmdLinePtr = Marshal.StringToHGlobalUni(commandLine);
            workDirPtr = string.IsNullOrWhiteSpace(workingDirectory)
                ? IntPtr.Zero
                : Marshal.StringToHGlobalUni(workingDirectory);

            const uint ExtendedStartupInfoPresent = 0x00080000;
            const uint CreateUnicodeEnvironment = 0x00000400;

            if (!Win32CreateProcessW(
                    IntPtr.Zero,
                    cmdLinePtr,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    false,
                    ExtendedStartupInfoPresent | CreateUnicodeEnvironment,
                    IntPtr.Zero,
                    workDirPtr,
                    ref startupInfo,
                    out var procInfo))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), $"Failed to launch '{shellCommand}'.");
            }

            inRead.Dispose();
            outWrite.Dispose();

            processHandle = procInfo.hProcess;
            threadHandle = procInfo.hThread;
            if (threadHandle != IntPtr.Zero)
            {
                Win32CloseHandle(threadHandle);
                threadHandle = IntPtr.Zero;
            }

            var inputStream = new FileStream(inWrite, FileAccess.Write, 4096, isAsync: false);
            var outputStream = new FileStream(outRead, FileAccess.Read, 4096, isAsync: false);

            var sync = new object();
            var hPcLocal = pseudoConsole;
            var hProcLocal = processHandle;
            var waitHandle = processHandle;
            var cleanedUp = false;
            Task? waitTask = null;

            var pty = new LocalPtyProcess(
                inputStream,
                outputStream,
                resizeAction: (c, r) =>
                {
                    lock (sync)
                    {
                        if (hPcLocal != IntPtr.Zero)
                        {
                            Win32ResizePseudoConsole(hPcLocal, new Win32Coord { X = (short)c, Y = (short)r });
                        }
                    }
                },
                terminateAction: () =>
                {
                    lock (sync)
                    {
                        if (hProcLocal != IntPtr.Zero)
                        {
                            Win32TerminateProcess(hProcLocal, 0);
                        }

                        if (hPcLocal != IntPtr.Zero)
                        {
                            Win32ClosePseudoConsole(hPcLocal);
                            hPcLocal = IntPtr.Zero;
                        }
                    }
                },
                disposeAction: () =>
                {
                    if (waitTask is not null)
                    {
                        try { waitTask.Wait(500); } catch { }
                    }

                    lock (sync)
                    {
                        if (cleanedUp) return;
                        cleanedUp = true;

                        if (hPcLocal != IntPtr.Zero)
                        {
                            Win32ClosePseudoConsole(hPcLocal);
                            hPcLocal = IntPtr.Zero;
                        }

                        if (hProcLocal != IntPtr.Zero)
                        {
                            Win32CloseHandle(hProcLocal);
                            hProcLocal = IntPtr.Zero;
                        }
                    }
                });

            waitTask = Task.Run(() =>
            {
                try
                {
                    Win32WaitForSingleObject(waitHandle, unchecked((uint)-1));
                }
                catch
                {
                    // Ignore wait failure.
                }
                finally
                {
                    pty.RaiseExited();
                }
            });

            // Ownership transferred to pty.
            pseudoConsole = IntPtr.Zero;
            processHandle = IntPtr.Zero;
            return pty;
        }
        catch
        {
            if (threadHandle != IntPtr.Zero) Win32CloseHandle(threadHandle);
            if (processHandle != IntPtr.Zero)
            {
                Win32TerminateProcess(processHandle, 1);
                Win32CloseHandle(processHandle);
            }
            if (pseudoConsole != IntPtr.Zero) Win32ClosePseudoConsole(pseudoConsole);
            inRead.Dispose();
            inWrite.Dispose();
            outRead.Dispose();
            outWrite.Dispose();
            throw;
        }
        finally
        {
            if (attributeList != IntPtr.Zero)
            {
                Win32DeleteProcThreadAttributeList(attributeList);
                Marshal.FreeHGlobal(attributeList);
            }
            if (cmdLinePtr != IntPtr.Zero) Marshal.FreeHGlobal(cmdLinePtr);
            if (workDirPtr != IntPtr.Zero) Marshal.FreeHGlobal(workDirPtr);
        }
    }

    private static string BuildWindowsCommandLine(string shellCommand, string? arguments)
    {
        var quotedExe = shellCommand.Contains(' ') && !shellCommand.StartsWith('"')
            ? $"\"{shellCommand}\""
            : shellCommand;

        return string.IsNullOrWhiteSpace(arguments)
            ? quotedExe
            : $"{quotedExe} {arguments.Trim()}";
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Win32Coord
    {
        public short X;
        public short Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Win32SecurityAttributes
    {
        public int nLength;
        public IntPtr lpSecurityDescriptor;
        public int bInheritHandle;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Win32StartupInfo
    {
        public int cb;
        public IntPtr lpReserved;
        public IntPtr lpDesktop;
        public IntPtr lpTitle;
        public int dwX;
        public int dwY;
        public int dwXSize;
        public int dwYSize;
        public int dwXCountChars;
        public int dwYCountChars;
        public int dwFillAttribute;
        public int dwFlags;
        public short wShowWindow;
        public short cbReserved2;
        public IntPtr lpReserved2;
        public IntPtr hStdInput;
        public IntPtr hStdOutput;
        public IntPtr hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Win32StartupInfoEx
    {
        public Win32StartupInfo StartupInfo;
        public IntPtr lpAttributeList;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Win32ProcessInformation
    {
        public IntPtr hProcess;
        public IntPtr hThread;
        public uint dwProcessId;
        public uint dwThreadId;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CreatePipe(
        out SafeFileHandle hReadPipe,
        out SafeFileHandle hWritePipe,
        ref Win32SecurityAttributes lpPipeAttributes,
        uint nSize);

    private static bool Win32CreatePipe(
        out SafeFileHandle read,
        out SafeFileHandle write,
        ref Win32SecurityAttributes sa,
        uint size) => CreatePipe(out read, out write, ref sa, size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern int CreatePseudoConsole(
        Win32Coord size,
        SafeFileHandle hInput,
        SafeFileHandle hOutput,
        uint dwFlags,
        out IntPtr phPC);

    private static int Win32CreatePseudoConsole(Win32Coord size, SafeFileHandle input, SafeFileHandle output, uint flags, out IntPtr phPC) =>
        CreatePseudoConsole(size, input, output, flags, out phPC);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern int ResizePseudoConsole(IntPtr hPC, Win32Coord size);

    private static int Win32ResizePseudoConsole(IntPtr hPC, Win32Coord size) => ResizePseudoConsole(hPC, size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern void ClosePseudoConsole(IntPtr hPC);

    private static void Win32ClosePseudoConsole(IntPtr hPC) => ClosePseudoConsole(hPC);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool InitializeProcThreadAttributeList(
        IntPtr lpAttributeList,
        int dwAttributeCount,
        int dwFlags,
        ref IntPtr lpSize);

    private static bool Win32InitializeProcThreadAttributeList(IntPtr list, int count, int flags, ref IntPtr size) =>
        InitializeProcThreadAttributeList(list, count, flags, ref size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool UpdateProcThreadAttribute(
        IntPtr lpAttributeList,
        uint dwFlags,
        nint Attribute,
        IntPtr lpValue,
        nint cbSize,
        IntPtr lpPreviousValue,
        IntPtr lpReturnSize);

    private static bool Win32UpdateProcThreadAttribute(
        IntPtr list,
        uint flags,
        nint attribute,
        IntPtr lpValue,
        nint cbSize,
        IntPtr prev,
        IntPtr retSize) => UpdateProcThreadAttribute(list, flags, attribute, lpValue, cbSize, prev, retSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern void DeleteProcThreadAttributeList(IntPtr lpAttributeList);

    private static void Win32DeleteProcThreadAttributeList(IntPtr list) => DeleteProcThreadAttributeList(list);

    [DllImport("kernel32.dll", SetLastError = true, EntryPoint = "CreateProcessW")]
    private static extern bool Win32CreateProcessW(
        IntPtr lpApplicationName,
        IntPtr lpCommandLine,
        IntPtr lpProcessAttributes,
        IntPtr lpThreadAttributes,
        bool bInheritHandles,
        uint dwCreationFlags,
        IntPtr lpEnvironment,
        IntPtr lpCurrentDirectory,
        ref Win32StartupInfoEx lpStartupInfo,
        out Win32ProcessInformation lpProcessInformation);

    [DllImport("kernel32.dll", SetLastError = true, EntryPoint = "WaitForSingleObject")]
    private static extern uint Win32WaitForSingleObject(IntPtr hHandle, uint dwMilliseconds);

    [DllImport("kernel32.dll", SetLastError = true, EntryPoint = "TerminateProcess")]
    private static extern bool Win32TerminateProcess(IntPtr hProcess, uint uExitCode);

    [DllImport("kernel32.dll", SetLastError = true, EntryPoint = "CloseHandle")]
    private static extern bool Win32CloseHandle(IntPtr hObject);

    #endregion

    #region POSIX PTY (Linux / macOS)

    private static LocalPtyProcess StartPosixPty(
        string shellCommand,
        string? arguments,
        ushort cols,
        ushort rows,
        string workingDirectory)
    {
        var isMac = OperatingSystem.IsMacOS();
        const int Ordwr = 2;
        var onoctty = isMac ? 0x20000 : 0x100;
        var tiocswinsz = isMac ? 0x80087467UL : 0x5414UL;
        var tiocsctty = isMac ? 0x20007461UL : 0x540EUL;

        var masterFd = isMac
            ? MacPosixOpenPt(Ordwr | onoctty)
            : LinuxPosixOpenPt(Ordwr | onoctty);
        if (masterFd < 0)
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError(), "posix_openpt failed.");
        }

        var grantRes = isMac ? MacGrantPt(masterFd) : LinuxGrantPt(masterFd);
        var unlockRes = isMac ? MacUnlockPt(masterFd) : LinuxUnlockPt(masterFd);
        if (grantRes != 0 || unlockRes != 0)
        {
            CloseFd(isMac, masterFd);
            throw new Win32Exception(Marshal.GetLastPInvokeError(), "grantpt/unlockpt failed.");
        }

        var ptsNamePtr = isMac ? MacPtsName(masterFd) : LinuxPtsName(masterFd);
        var slaveName = ptsNamePtr != IntPtr.Zero ? Marshal.PtrToStringUTF8(ptsNamePtr) : null;
        if (string.IsNullOrEmpty(slaveName))
        {
            CloseFd(isMac, masterFd);
            throw new InvalidOperationException("ptsname returned empty path.");
        }

        // Pre-allocate all managed/unmanaged buffers before fork() for signal safety.
        var argvStrings = SplitArguments(shellCommand, arguments);
        var argPtrs = new IntPtr[argvStrings.Count + 1];
        for (var i = 0; i < argvStrings.Count; i++)
        {
            argPtrs[i] = Marshal.StringToCoTaskMemUTF8(argvStrings[i]);
        }
        argPtrs[^1] = IntPtr.Zero;

        var argvArrayPtr = Marshal.AllocHGlobal(IntPtr.Size * argPtrs.Length);
        Marshal.Copy(argPtrs, 0, argvArrayPtr, argPtrs.Length);

        var filePtr = Marshal.StringToCoTaskMemUTF8(shellCommand);
        var slavePtr = Marshal.StringToCoTaskMemUTF8(slaveName);
        var workDirPtr = string.IsNullOrWhiteSpace(workingDirectory)
            ? IntPtr.Zero
            : Marshal.StringToCoTaskMemUTF8(workingDirectory);
        var termKeyPtr = Marshal.StringToCoTaskMemUTF8("TERM");
        var termEnvPtr = Marshal.StringToCoTaskMemUTF8("xterm-256color");

        var ws = new PosixWinSize { ws_row = rows, ws_col = cols, ws_xpixel = 0, ws_ypixel = 0 };
        SetWinSize(isMac, masterFd, tiocswinsz, ref ws);

        try
        {
            var pid = isMac ? MacFork() : LinuxFork();
            if (pid < 0)
            {
                CloseFd(isMac, masterFd);
                throw new Win32Exception(Marshal.GetLastPInvokeError(), "fork() failed.");
            }

            if (pid == 0)
            {
                // Child process: detach session, open slave TTY as stdio, exec shell.
                if (isMac)
                {
                    MacSetSid();
                    var slaveFd = MacOpen(slavePtr, Ordwr);
                    if (slaveFd < 0) MacExit(127);
                    MacIoctlInt(slaveFd, tiocsctty, 0);
                    MacDup2(slaveFd, 0);
                    MacDup2(slaveFd, 1);
                    MacDup2(slaveFd, 2);
                    if (slaveFd > 2) MacClose(slaveFd);
                    MacClose(masterFd);
                    if (workDirPtr != IntPtr.Zero) MacChdir(workDirPtr);
                    MacSetEnv(termKeyPtr, termEnvPtr, 1);
                    MacExecVp(filePtr, argvArrayPtr);
                    MacExit(127);
                }
                else
                {
                    LinuxSetSid();
                    var slaveFd = LinuxOpen(slavePtr, Ordwr);
                    if (slaveFd < 0) LinuxExit(127);
                    LinuxIoctlInt(slaveFd, tiocsctty, 0);
                    LinuxDup2(slaveFd, 0);
                    LinuxDup2(slaveFd, 1);
                    LinuxDup2(slaveFd, 2);
                    if (slaveFd > 2) LinuxClose(slaveFd);
                    LinuxClose(masterFd);
                    if (workDirPtr != IntPtr.Zero) LinuxChdir(workDirPtr);
                    LinuxSetEnv(termKeyPtr, termEnvPtr, 1);
                    LinuxExecVp(filePtr, argvArrayPtr);
                    LinuxExit(127);
                }
            }

            var masterHandle = new SafeFileHandle((nint)masterFd, ownsHandle: true);
            var readStream = new FileStream(masterHandle, FileAccess.Read, 4096, isAsync: false);
            var writeHandle = new SafeFileHandle((nint)masterFd, ownsHandle: false);
            var writeStream = new FileStream(writeHandle, FileAccess.Write, 4096, isAsync: false);

            var childExited = false;
            var pty = new LocalPtyProcess(
                writeStream,
                readStream,
                resizeAction: (c, r) =>
                {
                    var nextWs = new PosixWinSize { ws_row = r, ws_col = c, ws_xpixel = 0, ws_ypixel = 0 };
                    SetWinSize(isMac, masterFd, tiocswinsz, ref nextWs);
                },
                terminateAction: () =>
                {
                    if (!childExited)
                    {
                        const int SigHup = 1;
                        _ = isMac ? MacKill(pid, SigHup) : LinuxKill(pid, SigHup);
                    }
                },
                disposeAction: () =>
                {
                    if (!childExited)
                    {
                        _ = isMac ? MacWaitPid(pid, out _, 1) : LinuxWaitPid(pid, out _, 1);
                    }
                });

            _ = Task.Run(() =>
            {
                try
                {
                    _ = isMac ? MacWaitPid(pid, out _, 0) : LinuxWaitPid(pid, out _, 0);
                }
                catch
                {
                    // Ignore wait errors.
                }
                finally
                {
                    childExited = true;
                    pty.RaiseExited();
                }
            });

            return pty;
        }
        finally
        {
            foreach (var p in argPtrs)
            {
                if (p != IntPtr.Zero) Marshal.FreeCoTaskMem(p);
            }
            Marshal.FreeHGlobal(argvArrayPtr);
            Marshal.FreeCoTaskMem(filePtr);
            Marshal.FreeCoTaskMem(slavePtr);
            if (workDirPtr != IntPtr.Zero) Marshal.FreeCoTaskMem(workDirPtr);
            Marshal.FreeCoTaskMem(termKeyPtr);
            Marshal.FreeCoTaskMem(termEnvPtr);
        }
    }

    private static void CloseFd(bool isMac, int fd)
    {
        _ = isMac ? MacClose(fd) : LinuxClose(fd);
    }

    private static void SetWinSize(bool isMac, int fd, ulong request, ref PosixWinSize ws)
    {
        _ = isMac ? MacIoctlWinSize(fd, request, ref ws) : LinuxIoctlWinSize(fd, request, ref ws);
    }

    private static List<string> SplitArguments(string shellCommand, string? arguments)
    {
        var result = new List<string> { shellCommand };
        if (string.IsNullOrWhiteSpace(arguments))
        {
            return result;
        }

        var current = new StringBuilder();
        char? quote = null;
        foreach (var ch in arguments.Trim())
        {
            if (quote is not null)
            {
                if (ch == quote) quote = null;
                else current.Append(ch);
            }
            else if (ch is '"' or '\'')
            {
                quote = ch;
            }
            else if (char.IsWhiteSpace(ch))
            {
                if (current.Length > 0)
                {
                    result.Add(current.ToString());
                    current.Clear();
                }
            }
            else
            {
                current.Append(ch);
            }
        }

        if (current.Length > 0)
        {
            result.Add(current.ToString());
        }

        return result;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PosixWinSize
    {
        public ushort ws_row;
        public ushort ws_col;
        public ushort ws_xpixel;
        public ushort ws_ypixel;
    }

    private const string LinuxLibc = "libc";
    private const string MacLibc = "/usr/lib/libSystem.B.dylib";

    [DllImport(LinuxLibc, EntryPoint = "posix_openpt", SetLastError = true)]
    private static extern int LinuxPosixOpenPt(int oflag);
    [DllImport(LinuxLibc, EntryPoint = "grantpt", SetLastError = true)]
    private static extern int LinuxGrantPt(int fd);
    [DllImport(LinuxLibc, EntryPoint = "unlockpt", SetLastError = true)]
    private static extern int LinuxUnlockPt(int fd);
    [DllImport(LinuxLibc, EntryPoint = "ptsname", SetLastError = true)]
    private static extern IntPtr LinuxPtsName(int fd);
    [DllImport(LinuxLibc, EntryPoint = "fork", SetLastError = true)]
    private static extern int LinuxFork();
    [DllImport(LinuxLibc, EntryPoint = "setsid", SetLastError = true)]
    private static extern int LinuxSetSid();
    [DllImport(LinuxLibc, EntryPoint = "open", SetLastError = true)]
    private static extern int LinuxOpen(IntPtr pathname, int flags);
    [DllImport(LinuxLibc, EntryPoint = "ioctl", SetLastError = true)]
    private static extern int LinuxIoctlInt(int fd, ulong request, int arg);
    [DllImport(LinuxLibc, EntryPoint = "ioctl", SetLastError = true)]
    private static extern int LinuxIoctlWinSize(int fd, ulong request, ref PosixWinSize ws);
    [DllImport(LinuxLibc, EntryPoint = "dup2", SetLastError = true)]
    private static extern int LinuxDup2(int oldfd, int newfd);
    [DllImport(LinuxLibc, EntryPoint = "close", SetLastError = true)]
    private static extern int LinuxClose(int fd);
    [DllImport(LinuxLibc, EntryPoint = "chdir", SetLastError = true)]
    private static extern int LinuxChdir(IntPtr path);
    [DllImport(LinuxLibc, EntryPoint = "setenv", SetLastError = true)]
    private static extern int LinuxSetEnv(IntPtr name, IntPtr value, int overwrite);
    [DllImport(LinuxLibc, EntryPoint = "execvp", SetLastError = true)]
    private static extern int LinuxExecVp(IntPtr file, IntPtr argv);
    [DllImport(LinuxLibc, EntryPoint = "_exit")]
    private static extern void LinuxExit(int status);
    [DllImport(LinuxLibc, EntryPoint = "kill", SetLastError = true)]
    private static extern int LinuxKill(int pid, int sig);
    [DllImport(LinuxLibc, EntryPoint = "waitpid", SetLastError = true)]
    private static extern int LinuxWaitPid(int pid, out int status, int options);

    [DllImport(MacLibc, EntryPoint = "posix_openpt", SetLastError = true)]
    private static extern int MacPosixOpenPt(int oflag);
    [DllImport(MacLibc, EntryPoint = "grantpt", SetLastError = true)]
    private static extern int MacGrantPt(int fd);
    [DllImport(MacLibc, EntryPoint = "unlockpt", SetLastError = true)]
    private static extern int MacUnlockPt(int fd);
    [DllImport(MacLibc, EntryPoint = "ptsname", SetLastError = true)]
    private static extern IntPtr MacPtsName(int fd);
    [DllImport(MacLibc, EntryPoint = "fork", SetLastError = true)]
    private static extern int MacFork();
    [DllImport(MacLibc, EntryPoint = "setsid", SetLastError = true)]
    private static extern int MacSetSid();
    [DllImport(MacLibc, EntryPoint = "open", SetLastError = true)]
    private static extern int MacOpen(IntPtr pathname, int flags);
    [DllImport(MacLibc, EntryPoint = "ioctl", SetLastError = true)]
    private static extern int MacIoctlInt(int fd, ulong request, int arg);
    [DllImport(MacLibc, EntryPoint = "ioctl", SetLastError = true)]
    private static extern int MacIoctlWinSize(int fd, ulong request, ref PosixWinSize ws);
    [DllImport(MacLibc, EntryPoint = "dup2", SetLastError = true)]
    private static extern int MacDup2(int oldfd, int newfd);
    [DllImport(MacLibc, EntryPoint = "close", SetLastError = true)]
    private static extern int MacClose(int fd);
    [DllImport(MacLibc, EntryPoint = "chdir", SetLastError = true)]
    private static extern int MacChdir(IntPtr path);
    [DllImport(MacLibc, EntryPoint = "setenv", SetLastError = true)]
    private static extern int MacSetEnv(IntPtr name, IntPtr value, int overwrite);
    [DllImport(MacLibc, EntryPoint = "execvp", SetLastError = true)]
    private static extern int MacExecVp(IntPtr file, IntPtr argv);
    [DllImport(MacLibc, EntryPoint = "_exit")]
    private static extern void MacExit(int status);
    [DllImport(MacLibc, EntryPoint = "kill", SetLastError = true)]
    private static extern int MacKill(int pid, int sig);
    [DllImport(MacLibc, EntryPoint = "waitpid", SetLastError = true)]
    private static extern int MacWaitPid(int pid, out int status, int options);

    #endregion

    #region Pipe Fallback (Android / Restricted Environments)

    private static LocalPtyProcess StartProcessPipeFallback(
        string shellCommand,
        string? arguments,
        string workingDirectory)
    {
        var psi = new ProcessStartInfo
        {
            FileName = shellCommand,
            Arguments = arguments ?? string.Empty,
            WorkingDirectory = workingDirectory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        psi.Environment["TERM"] = "xterm-256color";

        var proc = Process.Start(psi)
            ?? throw new InvalidOperationException($"Failed to start local process '{shellCommand}'.");
        proc.EnableRaisingEvents = true;

        var pty = new LocalPtyProcess(
            proc.StandardInput.BaseStream,
            proc.StandardOutput.BaseStream,
            resizeAction: (_, _) => { },
            terminateAction: () =>
            {
                if (!proc.HasExited)
                {
                    proc.Kill(entireProcessTree: true);
                }
            },
            disposeAction: proc.Dispose);

        proc.Exited += (_, _) => pty.RaiseExited();
        return pty;
    }

    #endregion
}
