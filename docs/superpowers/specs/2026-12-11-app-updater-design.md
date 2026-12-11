# App updater design

Ports the GitHubMonitor updater to SimpleSSH: Velopack self-update on desktop (Windows, macOS, Linux), notify-only on Android and on desktop runs that are not installed.

## Decisions

- Releases are published to the public GitHub repo `ScottRFrost/SimpleSSH`. No token and no proxy: the updater reads releases directly.
- Desktop keeps `PublishAot=true`. If Velopack breaks the AOT publish or `vpk pack`, stop and revisit rather than dropping AOT.
- Android cannot self-update, so it only notifies and opens the release page.
- Version source of truth is `<Version>` in `SimpleSSH.Desktop.csproj`. Each release is tagged `v<Version>`.
- Update checks are silent: any failure means no banner.

## Components

### SimpleSSH.Core (no Velopack dependency)

- `Abstractions/IAppUpdateService`
  - `string? CurrentVersion`
  - `UpdateMode Mode` (`SelfUpdate` or `NotifyOnly`)
  - `Task<AppUpdateInfo?> CheckForUpdateAsync(CancellationToken)`: null when up to date or on any failure.
  - `Task ApplyAndRestartAsync(CancellationToken)`: `SelfUpdate` only.
- `Models/AppUpdateInfo`: `Version`, `ReleaseUrl`.
- `Models/UpdateMode`: enum.
- `Services/GitHubReleaseUpdateService` (internal sealed, `NotifyOnly`): unauthenticated GET of `releases/latest`, compares the tag with `CurrentVersion`. Uses a source-generated JSON context (AOT-safe), `ConfigureAwait(false)`, structured logging.
- Repo owner/name live in named constants, not magic strings.

### SimpleSSH.Desktop

- `Services/VelopackUpdateService` (internal sealed, `SelfUpdate`): wraps `UpdateManager(new GithubSource(repoUrl, null, false))`. `CheckForUpdateAsync` returns null when `!IsInstalled`.
- `Program.Main` calls `VelopackApp.Build().Run()` before anything else.
- Registration: the installed app uses `VelopackUpdateService`; an app that is not installed (IDE run, loose folder) uses `GitHubReleaseUpdateService`.
- Velopack is referenced only here, so the shared UI library and Android do not depend on it.

### SimpleSSH.Android

- Registers `GitHubReleaseUpdateService`.

### SimpleSSH (UI library)

- `MainViewModel` gains `IsUpdateAvailable`, `UpdateText`, `ApplyUpdateCommand` (self-update when `Mode` is `SelfUpdate`, otherwise opens `ReleaseUrl`) and `DismissUpdateCommand`.
- The check runs once in the background after startup.
- `MainView` shows a banner. The primary button reads "Restart & update" or "Download" by mode.

## Publishing

NativeAOT cannot cross-compile, so each OS builds and packs its own release:

1. Bump `<Version>` and push the commit (the GitHub release tags the remote default branch HEAD, so push first).
2. On each OS run the publish script: `dotnet publish -c Release -r <rid>`, then `vpk pack` (`--packId SimpleSSH`, `--mainExe SimpleSSH.Desktop[.exe]`, icon `appicon.ico`).
3. The first platform creates the release (`gh release create v<Version>`); the others add files with `vpk upload github --merge`. Velopack keeps a feed per OS, so clients only see their own packages.
4. `vpk download github` fetches the previous release as the delta baseline (best effort, `GITHUB_PAT` optional).

`scripts/publish.ps1` is written for PowerShell 7 so it runs on Windows, macOS and Linux. The existing macOS `.app` bundle target must be reconciled with `vpk pack`'s expected bundle layout; this is verified during implementation.

## Error handling

- Check failures (offline, rate limit, bad JSON) are swallowed and logged; no banner.
- `ApplyAndRestartAsync` failures show an error in the banner and leave the app running.

## Testing

- The repo has no test project. Add `SimpleSSH.Core.UnitTests` covering the release-tag comparison and `GitHubReleaseUpdateService` against a fake `HttpMessageHandler`, plus the `MainViewModel` update state with a fake `IAppUpdateService`.
- Verify by building the solution, running an AOT publish on Windows, running `vpk pack`, and installing and updating between two local versions.
- macOS, Linux and Android pack/publish verification needs those OSes and is called out as unverified until run there.
