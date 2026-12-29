# SimpleSSH

**SimpleSSH** is a fast, cross-platform, multi-tabbed SSH client built with **Avalonia UI 12** on **.NET 11** and **SSH.NET (`Renci.SshNet`)**, targeting **Windows Desktop, macOS, Linux Desktop, and Android**.

It features a dark-mode-by-default interface modeled after Windows Terminal, a hardware-accelerated **SkiaSharp 3** VT100/xterm-256color/24-bit TrueColor terminal viewport, shared per-server SSH connections, and NativeAOT compilation.

---

## Features

- **Multi-Tabbed Terminal Workspace**: Windows Terminal-style tab strip with quick tab creation, duplication (auto-connecting duplicated active sessions), per-session status indicators, dynamic tab titles (`OSC 0`/`2`), inline `OSC 9;4` progress bars, and unread bell badges on inactive tabs.
- **Built-In Local Terminal (`Local Shell`)**: Launch your configured local shell (`powershell.exe` on Windows, `$SHELL` / `/bin/zsh` on macOS, `$SHELL` / `/bin/bash` on Linux) in a new tab using a native Windows ConPTY / POSIX PTY session inside Settings or from the Saved Profiles launcher.
- **Dual-Pane SFTP Browser**: Click `SFTP` on any connected session toolbar to open a synchronized dual-pane explorer (Local filesystem left, remote SFTP right) with double-click file transfers, `Ctrl+Click` / `Shift+Click` multi-select batch transfers, right-click recursive folder transfers, bidirectional **Sync Folder** (exact file-size comparison with confirmation listing up to 20 files before deleting extra destination files), `Edit` in local default editor, destructive `Delete File` / `Delete Folder` confirmation menus, live progress, and cancellation.
- **SFTP Profile Sync & AES-256-GCM Storage Encryption**: Set an optional storage password in Settings to encrypt profiles and managed SSH keys (`AES-256-GCM` + 600,000-iteration `PBKDF2-HMAC-SHA512`) and optionally sync your vault file with any configured SSH host over SFTP (manual `Sync Now` or automatic startup sync).
- **Segmented SFTP Downloads**: Accelerate large remote file transfers by downloading concurrent byte-range segments (similar to `lftp pget`) with configurable size threshold and segment count in Settings, live side-by-side per-segment progress bars, automatic local reassembly, and exact file-size verification.
- **GPU-Accelerated Terminal Renderer**: Direct SkiaSharp 3 cell-grid renderer supporting 16-color Campbell Dark, 256-color, 24-bit TrueColor, batched ASCII runs, pixel-aligned vector Box Drawing (`╭╮╯╰`), Block Elements, Braille graphs (`btop`), styled & colored underlines (`SGR 4:0–4:5`, `SGR 58`), DECSCUSR cursor shapes (block/underline/bar), `Ctrl+Click` OSC 8 hyperlinks, double/triple-click word/line selection, drag-to-copy selection, right-click paste, `Ctrl+Shift+F` inline scrollback search, scrollback history, and SGR/X10 mouse tracking.
- **Modern Terminal Protocols (Zellij / tmux / Neovim Ready)**: **OSC 52** clipboard copy (write enabled by default, read opt-in for security), **Synchronized Output (`DECSET 2026`)**, **Kitty Keyboard Protocol (`CSI u`)**, **Focus Reporting (`DECSET 1004`)**, live theme-accurate `OSC 10`/`11` & `DECRQM`, window size queries (`CSI 14t`/`16t`/`18t`), and dismissible `OSC 9` / `OSC 777` notifications — all configurable globally in Settings and per-profile.
- **Language-Independent Password Prompt Auto-Fill**: Multi-layer detection for interactive password prompts (`sudo`, `su`, `doas`, `ssh`, PAM, multilingual & no-echo prompts, excluding 2FA/TOTP) reveals a one-click `Fill Password` button in the top session bar to submit the active session's password.
- **Encrypted Profile & Private Key Storage**: Optional storage password in Settings encrypts profiles and managed SSH keys using built-in **AES-256-GCM** with **600,000-iteration PBKDF2-HMAC-SHA512** and prompts to unlock on startup without overwriting a locked vault.
- **Managed SSH Key Store in Settings**: Generate **Ed25519**, **RSA (2048/4096)**, and **ECDSA (P-256/384/521)** keys, import `.pem`/`.ppk`/`.bpk`/`.key` files (with or without passphrase), export public (`.pub`) or private keys (with optional encryption password), and assign keys via dropdown in profiles.
- **Shared Per-Server SSH Connection Pool**: Terminal tabs, SFTP sessions, and SSH port-forwarding tunnels targeting the same `username@host:port` share a single `SshClient` connection, staying open until all leases are released.
- **Idle Session Resilience & Auto-Reconnect**: Keeps overnight/idle sessions alive with OS kernel-level **TCP Keep-Alive (`SO_KEEPALIVE`)**, SSH keep-alives, 3-strike fault-tolerant idle health probes (with activity tracking to survive brief network blips and SSH key re-exchange), jump-host hop monitoring, network-change recovery, timestamped reconnect notices, and an optional **Prevent system idle sleep while connected** toggle (allowing the display to sleep).
- **Quick Remote Command Runner**: Execute non-interactive one-off commands (`SshClient.CreateCommand`) directly over the active shared SSH connection from an inline runner bar with exit status, timing, and one-click output copy — without disturbing your interactive shell or TUI.
- **Headless & Startup Port Forwarding**: Configure **Local (`-L`)**, **Remote (`-R`)**, and **Dynamic SOCKS5 (`-D`)** tunnels per profile, with optional automatic startup when the app launches - even without an active terminal tab.
- **Flexible Authentication & 2FA/TOTP**: Combine Password, Managed Private Key, Keyboard-Interactive, and RFC 6238 TOTP (with Base32 / `otpauth://` auto-fill or interactive prompting).
- **Full SSH.NET Profile Customization**: Configure timeouts, keep-alives, proxy (`HTTP`, `SOCKS4`, `SOCKS5`), native multi-hop **SSH Jump Host / Bastion (`ProxyJump`)** chaining (for both SSH and SFTP), PTY dimensions, explicit PTY UTF-8/Backspace modes (`IUTF8` / `VERASE`), per-profile terminal feature toggles, host key SHA-256 fingerprint verification, and drag-and-drop / `▲`/`▼` priority-ordered Encryption, KEX, Host Key, and HMAC algorithms.
- **NativeAOT & Zero-Reflection Design**: Uses compiled Avalonia XAML bindings, source-generated `System.Text.Json` (`SimpleSshJsonContext`), and static dependency wiring (`AppCompositionRoot`).

---

## Solution Structure

| Project | Target | Description |
| --- | --- | --- |
| `SimpleSSH.Core` | `net11.0` | Pure non-UI library: SSH connection pooling, SFTP transfer & profile sync services, ConPTY/POSIX local shell sessions, AES-256-GCM storage encryption, SSH key management, terminal emulator (`TerminalBuffer`, `TerminalInputEncoder`, `PasswordPromptDetector`), TOTP, validation, JSON persistence, and MVVM ViewModels. |
| `SimpleSSH` | `net11.0` | Shared Avalonia 12 UI library (`FluentTheme`, `TerminalTheme`, SkiaSharp 3 terminal viewport, dual-pane `SftpBrowserView`, key export dialog, controls, and views). |
| `SimpleSSH.Desktop` | `net11.0` | Desktop executable for Windows, macOS, and Linux (`PublishAot=true`). |
| `SimpleSSH.Android` | `net11.0-android` | Android app head (`Avalonia.Android`, Release AOT + trimming, API 24+). |

---

## Prerequisites & Running (Debug)

- **[.NET 11 SDK](https://dotnet.microsoft.com/download/dotnet/11.0)** (`11.0.100`, pinned via `global.json`).
- **VS Code** (optional): Recommended extensions are configured in `.vscode/extensions.json` (`ms-dotnettools.csharp`, `ms-dotnettools.csdevkit`, `avaloniateam.vscode-avalonia`).

> **Windows Multi-SDK Note**: If `.NET 11` is installed in `%USERPROFILE%\.dotnet` alongside an older system-wide SDK in `C:\Program Files\dotnet`, prepend it in PowerShell before running `dotnet`:
> ```powershell
> $env:DOTNET_ROOT = "$env:USERPROFILE\.dotnet"
> $env:PATH = "$env:USERPROFILE\.dotnet;$env:PATH"
> ```

```bash
# Build Desktop solution
dotnet build SimpleSSH.sln -c Debug

# Run Desktop app
dotnet run --project SimpleSSH.Desktop/SimpleSSH.Desktop.csproj -c Debug
```

---

## NativeAOT Prerequisites & Publishing

Compiling a self-contained NativeAOT executable requires the .NET 11 SDK plus a platform C/C++ compiler and linker toolchain on the target OS.

### Windows Desktop (`win-x64` / `win-arm64`)
You do **not** need the full Visual Studio IDE - you can continue using VS Code and install only **Build Tools for Visual Studio**:

- **Download Page**: https://visualstudio.microsoft.com/downloads/#build-tools-for-visual-studio-2022
- **Direct Installer (`vs_buildtools.exe`)**: https://aka.ms/vs/17/release/vs_buildtools.exe

1. Run `vs_buildtools.exe`.
2. Select the **Desktop development with C++** workload (includes MSVC C++ build tools, linker, and the Windows SDK).
3. Publish:
   ```powershell
   dotnet publish SimpleSSH.Desktop/SimpleSSH.Desktop.csproj -c Release -r win-x64
   ```

### macOS (`osx-arm64` / `osx-x64`)
Requires **Command Line Tools for Xcode** (or full Xcode):

```bash
xcode-select --install
dotnet publish SimpleSSH.Desktop/SimpleSSH.Desktop.csproj -c Release -r osx-arm64
```

### Linux Desktop (`linux-x64` / `linux-arm64`)
Requires `clang` and `zlib` development headers:

- **Ubuntu / Debian**:
  ```bash
  sudo apt-get update && sudo apt-get install -y clang zlib1g-dev
  ```
- **Fedora / RHEL**:
  ```bash
  sudo dnf install -y clang zlib-devel
  ```
- **Alpine**:
  ```bash
  sudo apk add clang build-base zlib-dev
  ```

Publish on Linux:
```bash
dotnet publish SimpleSSH.Desktop/SimpleSSH.Desktop.csproj -c Release -r linux-x64
```

### Android (`net11.0-android`)
Requires the `.NET` Android workload, **OpenJDK (JDK 17+)**, and the **Android SDK** (API 24+ / target API 36):

```bash
dotnet workload install android
```

- **Release Profiled AOT (Default in `SimpleSSH.Android.csproj`)**: Uses `RunAOTCompilation=true`, `AndroidEnableProfiledAot=true`, and `PublishTrimmed=true` out of the box:
  ```bash
  dotnet build SimpleSSH.Android/SimpleSSH.Android.csproj -c Release
  ```
- **Full NativeAOT on Android (Optional)**: Requires the **Android NDK** (`clang` / `llvm-objcopy` from the Android SDK Manager) and setting `<PublishAot>true</PublishAot>` and `<UseMonoRuntime>false</UseMonoRuntime>` with the NDK compiler/objcopy paths in `SimpleSSH.Android.csproj`.
