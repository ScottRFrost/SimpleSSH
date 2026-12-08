# SimpleSSH Agent & Developer Guide

## Project Summary
**SimpleSSH** is a cross-platform, multi-tabbed SSH client built with **Avalonia UI 12 (`12.2.1`) on .NET 11** and **SSH.NET (`Renci.SshNet`)**, targeting **Windows Desktop, macOS, Linux Desktop, and Android**. It features a dark-mode-by-default UI modeled after Windows Terminal, shared per-server SSH connections, headless/startup port forwarding (`Local -L`, `Remote -R`, `Dynamic -D`), multi-factor/TOTP authentication, NativeAOT compilation, and a hardware-accelerated SkiaSharp 3 terminal viewport.

---

## Tech Stack & Target Frameworks
- **SDK**: .NET 11 (`11.0.100`, pinned via `global.json`)
- **UI Framework**: Avalonia UI (`12.2.1` with `Avalonia.Themes.Fluent`, `Avalonia.Fonts.Inter`, `Avalonia.Skia`)
- **Targets**:
  - `SimpleSSH.Core`: `net11.0` pure non-UI library (`IsAotCompatible=true`, `IsTrimmable=true`)
  - `SimpleSSH`: `net11.0` shared Avalonia UI library (`AvaloniaUseCompiledBindingsByDefault=true`, `IsAotCompatible=true`)
  - `SimpleSSH.Desktop`: `net11.0` desktop executable (`Avalonia.Desktop`, `PublishAot=true`) for Windows, macOS, and Linux
  - `SimpleSSH.Android`: `net11.0-android` mobile executable (`Avalonia.Android`, Release AOT + trimming) for Android (API 24+)
- **SSH Engine**: `SSH.NET` (`2026.0.1`)
- **MVVM Toolkit**: `CommunityToolkit.Mvvm` (`8.4.2`)

---

## Build, Run & NativeAOT Publish Instructions

### Environment Note (Windows Multi-SDK Setup)
If `.NET 11` (`11.0.100`) is installed in `%USERPROFILE%\.dotnet` alongside an older system-wide `.NET` SDK in `C:\Program Files\dotnet`, prepend `%USERPROFILE%\.dotnet` before running CLI commands:
```powershell
$env:DOTNET_ROOT = "$env:USERPROFILE\.dotnet"
$env:PATH = "$env:USERPROFILE\.dotnet;$env:PATH"
```

### CLI Commands (Windows / macOS / Linux)
```powershell
# Build solution (SimpleSSH.Core, SimpleSSH UI library, SimpleSSH.Desktop)
dotnet build SimpleSSH.sln -c Debug

# Run Desktop app (Windows / macOS / Linux)
dotnet run --project SimpleSSH.Desktop/SimpleSSH.Desktop.csproj -c Debug

# NativeAOT Publish (requires platform C++ linker/SDK on target OS: MSVC C++ Build Tools on Windows, Xcode on macOS, clang/zlib on Linux)
dotnet publish SimpleSSH.Desktop/SimpleSSH.Desktop.csproj -c Release -r win-x64
dotnet publish SimpleSSH.Desktop/SimpleSSH.Desktop.csproj -c Release -r linux-x64
dotnet publish SimpleSSH.Desktop/SimpleSSH.Desktop.csproj -c Release -r osx-arm64

# Android Build (requires Android SDK & JDK installed)
dotnet build SimpleSSH.Android/SimpleSSH.Android.csproj -c Release
```

### VS Code
- Open `c:\src\SimpleSSH` in VS Code (recommended extension: `avaloniateam.vscode-avalonia` alongside C# / C# Dev Kit).
- Use **Terminal > Run Build Task...** (`build`) or press **F5** with **`Debug SimpleSSH`** (`coreclr`).

---

## Directory Structure & Clean Architecture

```text
c:\src\SimpleSSH\
├── Directory.Build.props                         # Shared LangVersion=preview, Nullable=enable, ImplicitUsings=enable, AvaloniaVersion=12.2.1
├── global.json                                   # Pins .NET 11 SDK (11.0.100)
├── SimpleSSH.sln                                 # Solution file (4 projects)
├── agents.md                                     # Project guide for AI agents & contributors
├── .vscode/                                      # Cross-platform Avalonia tasks & coreclr/dotnet launch configs
├── SimpleSSH.Core/                               # Pure .NET 11 non-UI class library (SSH.NET + CommunityToolkit.Mvvm only)
│   ├── Abstractions/                             # IUiDispatcher, IAppPathsProvider, IInteractiveAuthPrompter, IKeyExportPrompter, IConfirmationPrompter, IFilePickerService, IClipboardService, INavigationService
│   ├── Models/                                   # AppSettings, AuthPromptRequest, EncryptedProfileEnvelope, FileBrowserEntry, ManagedSshKey, ProfileStorageDocument, SessionState, SelectableAlgorithmItem, SshConnectionProfile, SshPortForwardRule, TransferProgressInfo
│   ├── Serialization/                            # SimpleSshJsonContext ([JsonSerializable] source-generated STJ for NativeAOT)
│   ├── Security/                                 # OpenSshBcryptPbkdf, ProfileEncryptionService (AES-256-GCM), SshAlgorithmCatalog, SshKeyService, TotpGenerator (RFC 6238 / 4226)
│   ├── Terminal/                                 # AnsiStripper, PasswordPromptDetector, TerminalBuffer, TerminalColorPalette, TerminalInputEncoder
│   ├── Services/                                 # AppSettingsService, LocalPtyProcess, LocalShellDefaults, LocalTerminalSession, ProfileStorageService, ProfileSyncService, ProfileValidator, SftpTransferService, SshConnectionManager, SshTerminalSession
│   └── ViewModels/                               # MainViewModel (also INavigationService), SshTabViewModel, SftpSessionViewModel, EditProfileViewModel, SettingsViewModel, PortForwardsViewModel
├── SimpleSSH/                                    # Shared Avalonia 12 UI library (compiled bindings, NativeAOT-ready)
│   ├── App.axaml / App.axaml.cs                  # Dark theme root; ClassicDesktop (MainWindow) & SingleView (MainView) lifetimes
│   ├── AppCompositionRoot.cs                     # Zero-reflection static wiring of services & ViewModels
│   ├── Assets/                                   # appicon.ico & appicon.png
│   ├── Converters/                               # HexBrushConverter
│   ├── Services/                                 # AvaloniaUiDispatcher, AvaloniaClipboardService, AvaloniaConfirmationService, AvaloniaFilePickerService, AvaloniaAuthPromptService, AvaloniaKeyExportPrompter
│   ├── Themes/                                   # TerminalTheme.axaml
│   ├── Controls/
│   │   ├── TerminalSkiaRenderer.cs               # Direct SkiaSharp 3 (SKFont + SKPaint + SKCanvas) cell-grid, Braille/Block/Box vector renderer
│   │   ├── TerminalViewportControl.cs            # ICustomDrawOperation + ISkiaSharpApiLeaseFeature viewport, mouse/selection/IME/keyboard
│   │   └── ReorderableChecklistControl.axaml/.cs # Avalonia 12 DataTransfer drag-drop + ▲/▼ ordered algorithm checklist
│   └── Views/                                    # MainWindow, MainView, SftpBrowserView, EditProfileView, SettingsView, PortForwardsView, AuthPromptDialog, ConfirmDialog, KeyExportDialog
├── SimpleSSH.Desktop/                            # Cross-platform Desktop entry point (Windows, macOS, Linux; PublishAot=true)
└── SimpleSSH.Android/                            # Android entry point (AvaloniaAndroidApplication<App> + AvaloniaMainActivity)
```

---

## Key Architecture & Runtime Conventions
- **Zero-Reflection / NativeAOT Readiness**:
  - `SimpleSshJsonContext` provides source-generated `System.Text.Json` serialization for `AppSettings`, `EncryptedProfileEnvelope`, `ProfileStorageDocument`, `ManagedSshKey`, `SshConnectionProfile`, and `SshPortForwardRule`.
  - `AppCompositionRoot` performs static dependency wiring instead of runtime reflection-heavy DI containers.
  - `AvaloniaUseCompiledBindingsByDefault=true` and `x:DataType` compiled bindings are enforced across all `.axaml` views.
- **Core Separation**: All SSH/SFTP session management (`SshTerminalSession`, `SshConnectionManager`, `SftpTransferService`), terminal emulation (`TerminalBuffer`, `TerminalInputEncoder`, `TerminalColorPalette`, `PasswordPromptDetector`), storage/key cryptography (`ProfileEncryptionService`, `SshKeyService`, `OpenSshBcryptPbkdf`), TOTP, validation (`ProfileValidator`), persistence, and ViewModels live in `SimpleSSH.Core` with zero UI-framework dependency.
- **Shared Per-Server SSH Connection Pool**: `SshConnectionManager` keys `SharedSshConnection` instances by `username@host:port` across terminal tabs (`ShellStream` leases), SFTP sessions (`SftpClient` leases), and active port forwards (`ForwardedPort` leases). Connections stay open until all leases are released.
- **UI Threading**: Background `SshConnectionManager` and `SshTerminalSession` callbacks marshal observable state updates onto the UI thread through `IUiDispatcher` (`AvaloniaUiDispatcher`).
- **Window Title & Icon**: `MainWindow` binds `Title` to `MainViewModel.WindowTitle` (`SimpleSSH - {numConnected} terminal connections - {numPortForwards} port forwards`) and loads `avares://SimpleSSH/Assets/appicon.ico`.
