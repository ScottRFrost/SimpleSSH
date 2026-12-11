# App updater design

Ports the GitHubMonitor updater to SimpleSSH: Velopack self-update on desktop (Windows, macOS, Linux), notify-only on Android and on desktop runs that are not installed. All updater code lives in a new, self-contained library; the existing app changes only at a few small integration points.

## Decisions

- Releases are published to the public GitHub repo `ScottRFrost/SimpleSSH`. No token and no proxy: the updater reads releases directly.
- Desktop keeps `PublishAot=true`. If Velopack breaks the AOT publish or `vpk pack`, stop and revisit rather than dropping AOT.
- Android cannot self-update, so it only notifies and opens the release page.
- Version source of truth is `<Version>` in `Directory.Build.props` (shared so Android compares against the same version). Each release is tagged `v<Version>`.
- Update checks are silent: any failure means no banner.
- Everything updater-related lives in one library, `SimpleSSH.Updater`. The existing projects get no new types, only the integration points listed below.

## New project: `SimpleSSH.Updater`

`net11.0` library (`IsAotCompatible`, `IsTrimmable`), references Avalonia (for the banner) and Velopack. It does not reference `SimpleSSH` or `SimpleSSH.Core`, so it can be removed by deleting the references and three integration lines.

Layout (per the repo's conventions):

- `Interfaces/IAppUpdateService`: `CurrentVersion`, `Mode`, `CheckForUpdateAsync(ct)` (null when up to date or on any failure), `ApplyAndRestartAsync(ct)` (`SelfUpdate` only).
- `Models/AppUpdateInfo` (`Version`, `ReleaseUrl`), `Models/UpdateMode` (`SelfUpdate`, `NotifyOnly`), `Models/UpdaterOptions` (repo owner/name, constants not magic strings).
- `Services/VelopackUpdateService` (internal sealed, `SelfUpdate`): wraps `UpdateManager(new GithubSource(repoUrl, null, false))`.
- `Services/GitHubReleaseUpdateService` (internal sealed, `NotifyOnly`): unauthenticated GET of `releases/latest`, compares the tag with `CurrentVersion`. Source-generated JSON context (AOT-safe), `ConfigureAwait(false)`, structured logging.
- `Services/AppUpdaterFactory` (or equivalent `Factories/` class): picks the service. Velopack when `UpdateManager.IsInstalled` on Windows/macOS/Linux; otherwise the GitHub release service (Android never constructs `UpdateManager`).
- `Controls/UpdateBanner` + `ViewModels/UpdateBannerViewModel`: self-contained Avalonia control that owns its view model, runs the check once when attached to the visual tree, and stays collapsed unless an update exists. Primary button reads "Restart & update" or "Download" by mode; a dismiss button hides it. Apply failures show an error in the banner and leave the app running.
- `ServiceRegistryExtensions` style entry point: `UpdaterBootstrap.Initialize()` wraps `VelopackApp.Build().Run()` (no-op on Android).

## Integration points in the existing app

1. `SimpleSSH.sln`: add the project.
2. `SimpleSSH.Desktop.csproj` and `SimpleSSH.csproj` (shared UI): one `ProjectReference` to `SimpleSSH.Updater` each. Android reaches it transitively through `SimpleSSH`.
2a. `Directory.Build.props`: one `<Version>` property.
3. `SimpleSSH.Desktop/Program.cs`: first line of `Main` calls `UpdaterBootstrap.Initialize()`.
4. `SimpleSSH/Views/MainView.axaml`: one `<updater:UpdateBanner Grid.Row="1" VerticalAlignment="Top" />` overlaid on the content row. No row or layout changes.

No changes to `MainViewModel`, `AppCompositionRoot` or Core.

## Publishing

NativeAOT cannot cross-compile, so each OS builds and packs its own release:

1. Bump `<Version>` and push the commit (the GitHub release tags the remote default branch HEAD, so push first).
2. On each OS run the publish script: `dotnet publish -c Release -r <rid>`, then `vpk pack` (`--packId SimpleSSH`, `--mainExe SimpleSSH.Desktop[.exe]`, icon `appicon.ico`).
3. The first platform creates the release (`gh release create v<Version>`); the others add files with `vpk upload github --merge`. Velopack keeps a feed per OS, so clients only see their own packages.
4. `vpk download github` fetches the previous release as the delta baseline (best effort, `GITHUB_PAT` optional).

`vpk pack` is run with `--skipVeloAppCheck`: vpk statically looks for `VelopackApp.Build().Run()` in the entry assembly, but the call lives in `SimpleSSH.Updater` (`UpdaterBootstrap.Initialize()`, first statement of `Main`), which that check cannot see. The factory only selects the Velopack service after that hook has run (`VelopackLocator.IsCurrentSet`), otherwise it falls back to notify-only.

`scripts/publish.ps1` is written for PowerShell 7 so it runs on Windows, macOS and Linux. The existing macOS `.app` bundle target must be reconciled with `vpk pack`'s expected bundle layout; this is verified during implementation.

## Testing

- New `SimpleSSH.Updater.UnitTests`: release-tag comparison, `GitHubReleaseUpdateService` against a fake `HttpMessageHandler`, `UpdateBannerViewModel` state with a fake `IAppUpdateService`, factory selection.
- Verify by building the solution, running an AOT publish on Windows, running `vpk pack`, and installing and updating between two local versions.
- macOS, Linux and Android pack/publish verification needs those OSes and is called out as unverified until run there.
