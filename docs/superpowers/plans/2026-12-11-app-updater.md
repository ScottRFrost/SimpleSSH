# App Updater Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Add a self-contained `SimpleSSH.Updater` library giving SimpleSSH Velopack self-update on Windows/macOS/Linux and a notify-only update banner on Android and non-installed desktop runs.

**Architecture:** One new library holds the interface, two implementations (Velopack, GitHub-release checker), a factory that picks between them, and a code-only Avalonia `UpdateBanner` control that owns its view model and runs its own check. The existing app changes in four places only (solution, project references, `Program.Main`, one element in `MainView.axaml`) plus a `<Version>` in `Directory.Build.props`.

**Tech Stack:** .NET 11, Avalonia 12.2.1, Velopack 1.2.0 (same as GitHubMonitor), `Microsoft.Extensions.Logging.Abstractions`, xunit, NativeAOT.

**Spec:** `docs/superpowers/specs/2026-12-11-app-updater-design.md`

**Conventions (from the user's C# standard — apply to every file below):** file-scoped namespaces; `sealed`, `internal` by default; one type per file; namespaces mirror folders; braces on every block; a blank line after every statement inside a body (not after the last statement before `}`); XML doc comments on every type and member; every async method takes a `CancellationToken` and uses `ConfigureAwait(false)` on awaits; structured logging; per-project `GlobalUsings.cs`; tests named `Method_Scenario_Expected` with helpers at the bottom.

**Branch:** work happens on `feature/velopack-updater` in `D:\source\repos\SimpleSSH`. Run `git branch --show-current` before every commit. Commit trailer on every commit: `Co-Authored-By: Claude Sonnet 5.5 <noreply@anthropic.com>`.

**Environment note:** if `dotnet --version` is not `11.0.1xx`, run first: `$env:DOTNET_ROOT = "$env:USERPROFILE\.dotnet"; $env:PATH = "$env:USERPROFILE\.dotnet;$env:PATH"` (PowerShell) — see `agents.md`.

## File Structure

New project `SimpleSSH.Updater/` (does **not** reference `SimpleSSH` or `SimpleSSH.Core`):

| File | Responsibility |
|---|---|
| `SimpleSSH.Updater.csproj` | Project, Avalonia + Velopack + logging refs, `InternalsVisibleTo` |
| `GlobalUsings.cs` | Global usings |
| `Interfaces/IAppUpdateService.cs` | Update capability contract |
| `Models/UpdateMode.cs` | `SelfUpdate` / `NotifyOnly` |
| `Models/AppUpdateInfo.cs` | Available update (version + release URL) |
| `Models/UpdaterOptions.cs` | Repo owner/name and derived URLs |
| `Models/GitHubReleaseDto.cs` | `releases/latest` JSON shape |
| `Serialization/UpdaterJsonContext.cs` | Source-generated JSON (AOT-safe) |
| `Versioning/ReleaseVersion.cs` | Tag/version parsing and comparison |
| `Versioning/AppVersion.cs` | Current app version from the entry assembly |
| `Services/GitHubReleaseUpdateService.cs` | Notify-only implementation |
| `Services/VelopackUpdateService.cs` | Self-update implementation |
| `Factories/AppUpdaterFactory.cs` | Chooses the implementation |
| `ViewModels/UpdateBannerViewModel.cs` | Banner state + actions (UI-framework-free) |
| `Controls/UpdateBanner.cs` | Code-only Avalonia banner control |
| `UpdaterBootstrap.cs` | `Initialize()` → Velopack startup hook |

New project `SimpleSSH.Updater.UnitTests/` mirroring the folders above.

Modified existing files: `SimpleSSH.sln`, `Directory.Build.props`, `SimpleSSH/SimpleSSH.csproj`, `SimpleSSH.Desktop/SimpleSSH.Desktop.csproj`, `SimpleSSH.Desktop/Program.cs`, `SimpleSSH/Views/MainView.axaml`. New: `scripts/publish.ps1`.

---

### Task 1: Scaffold the library and test projects

**Files:**
- Create: `SimpleSSH.Updater/SimpleSSH.Updater.csproj`, `SimpleSSH.Updater/GlobalUsings.cs`
- Create: `SimpleSSH.Updater.UnitTests/SimpleSSH.Updater.UnitTests.csproj`, `SimpleSSH.Updater.UnitTests/GlobalUsings.cs`
- Modify: `SimpleSSH.sln`

- [ ] **Step 1: Create the library csproj**

`SimpleSSH.Updater/SimpleSSH.Updater.csproj`:

```xml
<Project Sdk="Microsoft.NET.Sdk">

  <PropertyGroup>
    <TargetFramework>net11.0</TargetFramework>
    <RootNamespace>SimpleSSH.Updater</RootNamespace>
    <IsAotCompatible>true</IsAotCompatible>
    <IsTrimmable>true</IsTrimmable>
    <EnableAotAnalyzer>true</EnableAotAnalyzer>
    <EnableTrimAnalyzer>true</EnableTrimAnalyzer>
    <AvaloniaUseCompiledBindingsByDefault>true</AvaloniaUseCompiledBindingsByDefault>
    <TreatWarningsAsErrors>true</TreatWarningsAsErrors>
  </PropertyGroup>

  <ItemGroup>
    <PackageReference Include="Avalonia" Version="$(AvaloniaVersion)" />
    <PackageReference Include="Velopack" Version="1.2.0" />
    <PackageReference Include="Microsoft.Extensions.Logging.Abstractions" Version="10.0.0" />
  </ItemGroup>

  <ItemGroup>
    <InternalsVisibleTo Include="SimpleSSH.Updater.UnitTests" />
  </ItemGroup>

</Project>
```

Note: if restore reports a newer `Microsoft.Extensions.Logging.Abstractions` is required (NU1605 or a version error), bump to the version it names. If `TreatWarningsAsErrors` makes Velopack's AOT/trim warnings fail the build in Task 4, record the warning IDs and suppress only those with `<NoWarn>` rather than removing the setting.

- [ ] **Step 2: Create the library global usings**

`SimpleSSH.Updater/GlobalUsings.cs`:

```csharp
global using System.Text.Json;
global using System.Text.Json.Serialization;
global using Microsoft.Extensions.Logging;
global using Microsoft.Extensions.Logging.Abstractions;
global using SimpleSSH.Updater.Interfaces;
global using SimpleSSH.Updater.Models;
```

(`System`, `System.Net.Http`, `System.Threading`, `System.Threading.Tasks` come from `ImplicitUsings` in `Directory.Build.props`.)

- [ ] **Step 3: Create the test csproj**

`SimpleSSH.Updater.UnitTests/SimpleSSH.Updater.UnitTests.csproj`:

```xml
<Project Sdk="Microsoft.NET.Sdk">

  <PropertyGroup>
    <TargetFramework>net11.0</TargetFramework>
    <IsPackable>false</IsPackable>
    <TreatWarningsAsErrors>true</TreatWarningsAsErrors>
  </PropertyGroup>

  <ItemGroup>
    <ProjectReference Include="..\SimpleSSH.Updater\SimpleSSH.Updater.csproj" />
  </ItemGroup>

</Project>
```

Then add test packages (latest compatible versions are resolved by the CLI):

```bash
cd D:/source/repos/SimpleSSH
dotnet add SimpleSSH.Updater.UnitTests package Microsoft.NET.Test.Sdk
dotnet add SimpleSSH.Updater.UnitTests package xunit
dotnet add SimpleSSH.Updater.UnitTests package xunit.runner.visualstudio
```

- [ ] **Step 4: Test global usings**

`SimpleSSH.Updater.UnitTests/GlobalUsings.cs`:

```csharp
global using Microsoft.Extensions.Logging.Abstractions;
global using SimpleSSH.Updater.Interfaces;
global using SimpleSSH.Updater.Models;
global using Xunit;
```

- [ ] **Step 5: Add both projects to the solution and build**

```bash
cd D:/source/repos/SimpleSSH
dotnet sln SimpleSSH.sln add SimpleSSH.Updater/SimpleSSH.Updater.csproj SimpleSSH.Updater.UnitTests/SimpleSSH.Updater.UnitTests.csproj
dotnet build SimpleSSH.Updater -c Debug
```

Expected: the build fails only because `Interfaces`/`Models` namespaces don't exist yet (CS0234 on the global usings). That is expected; Task 2 creates them. If it fails for any other reason (restore, SDK), fix before continuing.

- [ ] **Step 6: Commit**

```bash
git branch --show-current
git add SimpleSSH.Updater SimpleSSH.Updater.UnitTests SimpleSSH.sln
git commit -m "build: scaffold SimpleSSH.Updater and its unit-test project

Co-Authored-By: Claude Sonnet 5.5 <noreply@anthropic.com>"
```

---

### Task 2: Models, interface, version comparison (TDD)

**Files:**
- Create: `SimpleSSH.Updater/Models/UpdateMode.cs`, `Models/AppUpdateInfo.cs`, `Models/UpdaterOptions.cs`, `Interfaces/IAppUpdateService.cs`, `Versioning/ReleaseVersion.cs`, `Versioning/AppVersion.cs`
- Test: `SimpleSSH.Updater.UnitTests/Versioning/ReleaseVersionTests.cs`, `SimpleSSH.Updater.UnitTests/Models/UpdaterOptionsTests.cs`

- [ ] **Step 1: Create the models and interface**

`SimpleSSH.Updater/Models/UpdateMode.cs`:

```csharp
namespace SimpleSSH.Updater.Models;

/// <summary>
/// How the host applies an available update.
/// </summary>
public enum UpdateMode
{
    /// <summary>The app downloads, installs and restarts itself.</summary>
    SelfUpdate,

    /// <summary>The app only tells the user and opens the release page.</summary>
    NotifyOnly,
}
```

`SimpleSSH.Updater/Models/AppUpdateInfo.cs`:

```csharp
namespace SimpleSSH.Updater.Models;

/// <summary>
/// An update that is available to install.
/// </summary>
/// <param name="Version">The new version without a leading "v" (for example <c>1.2.0</c>).</param>
/// <param name="ReleaseUrl">The GitHub release page for that version.</param>
public sealed record AppUpdateInfo(string Version, string ReleaseUrl);
```

`SimpleSSH.Updater/Models/UpdaterOptions.cs`:

```csharp
namespace SimpleSSH.Updater.Models;

/// <summary>
/// Identifies the public GitHub repository that hosts SimpleSSH releases.
/// </summary>
/// <param name="Owner">The repository owner.</param>
/// <param name="Repository">The repository name.</param>
public sealed record UpdaterOptions(string Owner, string Repository)
{
    /// <summary>The release source used by the shipped app.</summary>
    public static UpdaterOptions Default { get; } = new("ScottRFrost", "SimpleSSH");

    /// <summary>The repository web URL, as expected by Velopack's GitHub source.</summary>
    public string RepositoryUrl => $"https://github.com/{Owner}/{Repository}";

    /// <summary>The unauthenticated "latest release" API endpoint.</summary>
    public string LatestReleaseApiUrl => $"https://api.github.com/repos/{Owner}/{Repository}/releases/latest";

    /// <summary>Builds the release page URL for a version (a leading "v" on the tag is added here).</summary>
    /// <param name="version">The version without a leading "v".</param>
    /// <returns>The release page URL.</returns>
    public string GetReleasePageUrl(string version) => $"{RepositoryUrl}/releases/tag/v{version}";
}
```

`SimpleSSH.Updater/Interfaces/IAppUpdateService.cs`:

```csharp
namespace SimpleSSH.Updater.Interfaces;

/// <summary>
/// Host-specific update capability: self-update on installed desktop builds, notify-only elsewhere.
/// </summary>
internal interface IAppUpdateService
{
    /// <summary>The running app version, or null if it cannot be determined.</summary>
    string? CurrentVersion { get; }

    /// <summary>How an available update is applied.</summary>
    UpdateMode Mode { get; }

    /// <summary>Checks for a newer release. Returns null when up to date or when the check fails.</summary>
    /// <param name="cancellationToken">Cancels the check.</param>
    /// <returns>The available update, or null.</returns>
    Task<AppUpdateInfo?> CheckForUpdateAsync(CancellationToken cancellationToken);

    /// <summary>Downloads, installs and restarts the app. Only valid for <see cref="UpdateMode.SelfUpdate"/>.</summary>
    /// <param name="cancellationToken">Cancels the download.</param>
    /// <returns>A task that completes if the restart did not happen; throws on failure.</returns>
    Task ApplyAndRestartAsync(CancellationToken cancellationToken);
}
```

- [ ] **Step 2: Write the failing version tests**

`SimpleSSH.Updater.UnitTests/Versioning/ReleaseVersionTests.cs`:

```csharp
using SimpleSSH.Updater.Versioning;

namespace SimpleSSH.Updater.UnitTests.Versioning;

/// <summary>
/// Tests for <see cref="ReleaseVersion"/> parsing and comparison.
/// </summary>
public sealed class ReleaseVersionTests
{
    [Theory]
    [InlineData("v1.2.4", "1.2.3", true)]
    [InlineData("1.2.3", "1.2.3", false)]
    [InlineData("v1.2.2", "1.2.3", false)]
    [InlineData("v1.10.0", "1.9.0", true)]
    [InlineData("v1.3.0-beta.1", "1.2.0+abc123", true)]
    [InlineData("garbage", "1.0.0", false)]
    [InlineData("v1.0.1", null, false)]
    [InlineData(null, "1.0.0", false)]
    public void IsNewer_VariousInputs_ReturnsExpected(string? candidate, string? current, bool expected)
    {
        var result = ReleaseVersion.IsNewer(candidate, current);

        Assert.Equal(expected, result);
    }

    [Theory]
    [InlineData("v1.2.3", "1.2.3")]
    [InlineData("V2.0", "2.0")]
    [InlineData("1.2.3", "1.2.3")]
    public void Normalize_TagWithOptionalPrefix_StripsPrefix(string tag, string expected)
    {
        var result = ReleaseVersion.Normalize(tag);

        Assert.Equal(expected, result);
    }
}
```

`SimpleSSH.Updater.UnitTests/Models/UpdaterOptionsTests.cs`:

```csharp
namespace SimpleSSH.Updater.UnitTests.Models;

/// <summary>
/// Tests for <see cref="UpdaterOptions"/> URL construction.
/// </summary>
public sealed class UpdaterOptionsTests
{
    [Fact]
    public void Urls_DefaultOptions_PointAtTheRepository()
    {
        var options = UpdaterOptions.Default;

        Assert.Equal("https://github.com/ScottRFrost/SimpleSSH", options.RepositoryUrl);

        Assert.Equal("https://api.github.com/repos/ScottRFrost/SimpleSSH/releases/latest", options.LatestReleaseApiUrl);

        Assert.Equal("https://github.com/ScottRFrost/SimpleSSH/releases/tag/v1.2.0", options.GetReleasePageUrl("1.2.0"));
    }
}
```

- [ ] **Step 3: Run tests to verify they fail**

Run: `dotnet test SimpleSSH.Updater.UnitTests -v q --nologo`
Expected: build FAIL — `ReleaseVersion` does not exist (CS0103/CS0246).

- [ ] **Step 4: Implement `ReleaseVersion` and `AppVersion`**

`SimpleSSH.Updater/Versioning/ReleaseVersion.cs`:

```csharp
namespace SimpleSSH.Updater.Versioning;

/// <summary>
/// Parses and compares release tags and app versions (<c>v1.2.3</c>, <c>1.2.3+hash</c>, <c>1.3.0-beta.1</c>).
/// </summary>
internal static class ReleaseVersion
{
    private static readonly char[] SuffixSeparators = ['-', '+'];

    /// <summary>Removes a leading "v"/"V" from a release tag.</summary>
    /// <param name="tag">The release tag.</param>
    /// <returns>The tag without the prefix.</returns>
    public static string Normalize(string tag)
    {
        return tag.Trim().TrimStart('v', 'V');
    }

    /// <summary>Returns true when <paramref name="candidate"/> is a strictly higher version than <paramref name="current"/>.</summary>
    /// <param name="candidate">The candidate version or tag (for example a release tag).</param>
    /// <param name="current">The running version.</param>
    /// <returns>True only if both parse and the candidate is newer; pre-release/build suffixes are ignored.</returns>
    public static bool IsNewer(string? candidate, string? current)
    {
        if (!TryParse(candidate, out var candidateVersion))
        {
            return false;
        }

        if (!TryParse(current, out var currentVersion))
        {
            return false;
        }

        return candidateVersion > currentVersion;
    }

    private static bool TryParse(string? text, out Version version)
    {
        version = new Version();

        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var normalized = Normalize(text);

        var suffixIndex = normalized.IndexOfAny(SuffixSeparators);

        if (suffixIndex >= 0)
        {
            normalized = normalized[..suffixIndex];
        }

        return Version.TryParse(normalized, out version!);
    }
}
```

`SimpleSSH.Updater/Versioning/AppVersion.cs`:

```csharp
using System.Reflection;

namespace SimpleSSH.Updater.Versioning;

/// <summary>
/// Reads the running app's version from the entry assembly.
/// </summary>
internal static class AppVersion
{
    /// <summary>Gets the informational version (build metadata stripped), falling back to the assembly version.</summary>
    /// <returns>The version string, or null if there is no entry assembly.</returns>
    public static string? Current()
    {
        var assembly = Assembly.GetEntryAssembly();

        if (assembly is null)
        {
            return null;
        }

        var informational = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;

        if (!string.IsNullOrWhiteSpace(informational))
        {
            var plusIndex = informational.IndexOf('+');

            return plusIndex >= 0 ? informational[..plusIndex] : informational;
        }

        return assembly.GetName().Version?.ToString(3);
    }
}
```

- [ ] **Step 5: Run tests to verify they pass**

Run: `dotnet test SimpleSSH.Updater.UnitTests -v q --nologo`
Expected: PASS (ReleaseVersionTests 11 cases, UpdaterOptionsTests 1).

- [ ] **Step 6: Commit**

```bash
git branch --show-current
git add SimpleSSH.Updater SimpleSSH.Updater.UnitTests
git commit -m "feat(updater): add update models, interface and version comparison

Co-Authored-By: Claude Sonnet 5.5 <noreply@anthropic.com>"
```

---

### Task 3: GitHub release (notify-only) service (TDD)

**Files:**
- Create: `SimpleSSH.Updater/Models/GitHubReleaseDto.cs`, `Serialization/UpdaterJsonContext.cs`, `Services/GitHubReleaseUpdateService.cs`
- Test: `SimpleSSH.Updater.UnitTests/Services/GitHubReleaseUpdateServiceTests.cs`

- [ ] **Step 1: Write the failing tests**

`SimpleSSH.Updater.UnitTests/Services/GitHubReleaseUpdateServiceTests.cs`:

```csharp
using System.Net;
using SimpleSSH.Updater.Services;

namespace SimpleSSH.Updater.UnitTests.Services;

/// <summary>
/// Tests for <see cref="GitHubReleaseUpdateService"/> against a stubbed HTTP handler.
/// </summary>
public sealed class GitHubReleaseUpdateServiceTests
{
    private const string ReleaseJson = """{"tag_name":"v1.2.0","html_url":"https://github.com/ScottRFrost/SimpleSSH/releases/tag/v1.2.0"}""";

    [Fact]
    public async Task CheckForUpdateAsync_NewerRelease_ReturnsUpdate()
    {
        var service = CreateService("1.1.0", _ => Json(ReleaseJson));

        var update = await service.CheckForUpdateAsync(CancellationToken.None);

        Assert.NotNull(update);

        Assert.Equal("1.2.0", update.Version);

        Assert.Equal("https://github.com/ScottRFrost/SimpleSSH/releases/tag/v1.2.0", update.ReleaseUrl);
    }

    [Fact]
    public async Task CheckForUpdateAsync_SameVersion_ReturnsNull()
    {
        var service = CreateService("1.2.0", _ => Json(ReleaseJson));

        var update = await service.CheckForUpdateAsync(CancellationToken.None);

        Assert.Null(update);
    }

    [Fact]
    public async Task CheckForUpdateAsync_HttpError_ReturnsNull()
    {
        var service = CreateService("1.1.0", _ => new HttpResponseMessage(HttpStatusCode.Forbidden));

        var update = await service.CheckForUpdateAsync(CancellationToken.None);

        Assert.Null(update);
    }

    [Fact]
    public async Task CheckForUpdateAsync_MalformedJson_ReturnsNull()
    {
        var service = CreateService("1.1.0", _ => Json("not json"));

        var update = await service.CheckForUpdateAsync(CancellationToken.None);

        Assert.Null(update);
    }

    [Fact]
    public async Task CheckForUpdateAsync_HandlerThrows_ReturnsNull()
    {
        var service = CreateService("1.1.0", _ => throw new HttpRequestException("offline"));

        var update = await service.CheckForUpdateAsync(CancellationToken.None);

        Assert.Null(update);
    }

    [Fact]
    public async Task CheckForUpdateAsync_CancelledToken_Throws()
    {
        var service = CreateService("1.1.0", _ => Json(ReleaseJson));

        using var cts = new CancellationTokenSource();

        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.CheckForUpdateAsync(cts.Token));
    }

    [Fact]
    public async Task ApplyAndRestartAsync_Always_ThrowsNotSupported()
    {
        var service = CreateService("1.1.0", _ => Json(ReleaseJson));

        await Assert.ThrowsAsync<NotSupportedException>(() => service.ApplyAndRestartAsync(CancellationToken.None));
    }

    [Fact]
    public void Mode_Always_IsNotifyOnly()
    {
        var service = CreateService("1.1.0", _ => Json(ReleaseJson));

        Assert.Equal(UpdateMode.NotifyOnly, service.Mode);
    }

    private static GitHubReleaseUpdateService CreateService(string currentVersion, Func<HttpRequestMessage, HttpResponseMessage> respond)
    {
        var client = new HttpClient(new StubHandler(respond));

        return new GitHubReleaseUpdateService(
            client,
            UpdaterOptions.Default,
            currentVersion,
            NullLogger<GitHubReleaseUpdateService>.Instance);
    }

    private static HttpResponseMessage Json(string body)
    {
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(body),
        };
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();

            return Task.FromResult(respond(request));
        }
    }
}
```

- [ ] **Step 2: Run tests to verify they fail**

Run: `dotnet test SimpleSSH.Updater.UnitTests -v q --nologo`
Expected: build FAIL — `GitHubReleaseUpdateService` does not exist.

- [ ] **Step 3: Implement the DTO, JSON context and service**

`SimpleSSH.Updater/Models/GitHubReleaseDto.cs`:

```csharp
namespace SimpleSSH.Updater.Models;

/// <summary>
/// The subset of GitHub's <c>releases/latest</c> response the updater reads.
/// </summary>
internal sealed class GitHubReleaseDto
{
    /// <summary>The release tag (for example <c>v1.2.0</c>).</summary>
    [JsonPropertyName("tag_name")]
    public string? TagName { get; set; }

    /// <summary>The release page URL.</summary>
    [JsonPropertyName("html_url")]
    public string? HtmlUrl { get; set; }
}
```

`SimpleSSH.Updater/Serialization/UpdaterJsonContext.cs`:

```csharp
namespace SimpleSSH.Updater.Serialization;

/// <summary>
/// Source-generated JSON metadata so deserialization is trimming/NativeAOT safe.
/// </summary>
[JsonSerializable(typeof(GitHubReleaseDto))]
internal sealed partial class UpdaterJsonContext : JsonSerializerContext
{
}
```

`SimpleSSH.Updater/Services/GitHubReleaseUpdateService.cs`:

```csharp
using SimpleSSH.Updater.Serialization;
using SimpleSSH.Updater.Versioning;

namespace SimpleSSH.Updater.Services;

/// <summary>
/// Notify-only updater: reads the public "latest release" from GitHub and reports it when newer than the running app.
/// </summary>
internal sealed class GitHubReleaseUpdateService(
    HttpClient httpClient,
    UpdaterOptions options,
    string? currentVersion,
    ILogger<GitHubReleaseUpdateService> logger) : IAppUpdateService
{
    private const string UserAgent = "SimpleSSH-Updater";

    private const string AcceptHeader = "application/vnd.github+json";

    /// <inheritdoc />
    public string? CurrentVersion => currentVersion;

    /// <inheritdoc />
    public UpdateMode Mode => UpdateMode.NotifyOnly;

    /// <inheritdoc />
    public async Task<AppUpdateInfo?> CheckForUpdateAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, options.LatestReleaseApiUrl);

            request.Headers.UserAgent.ParseAdd(UserAgent);

            request.Headers.Accept.ParseAdd(AcceptHeader);

            using var response = await httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning("Update check failed with status {StatusCode}", (int)response.StatusCode);

                return null;
            }

            var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);

            await using (stream.ConfigureAwait(false))
            {
                var release = await JsonSerializer.DeserializeAsync(stream, UpdaterJsonContext.Default.GitHubReleaseDto, cancellationToken).ConfigureAwait(false);

                if (release?.TagName is null || !ReleaseVersion.IsNewer(release.TagName, currentVersion))
                {
                    return null;
                }

                var version = ReleaseVersion.Normalize(release.TagName);

                return new AppUpdateInfo(version, release.HtmlUrl ?? options.GetReleasePageUrl(version));
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Update check failed");

            return null;
        }
    }

    /// <inheritdoc />
    public Task ApplyAndRestartAsync(CancellationToken cancellationToken)
    {
        throw new NotSupportedException("This build cannot update itself; open the release page instead.");
    }
}
```

- [ ] **Step 4: Run tests to verify they pass**

Run: `dotnet test SimpleSSH.Updater.UnitTests -v q --nologo`
Expected: PASS (all Task 2 and 3 tests).

- [ ] **Step 5: Commit**

```bash
git branch --show-current
git add SimpleSSH.Updater SimpleSSH.Updater.UnitTests
git commit -m "feat(updater): add notify-only GitHub release update service

Co-Authored-By: Claude Sonnet 5.5 <noreply@anthropic.com>"
```

---

### Task 4: Velopack service, factory, bootstrap

**Files:**
- Create: `SimpleSSH.Updater/Services/VelopackUpdateService.cs`, `Factories/AppUpdaterFactory.cs`, `UpdaterBootstrap.cs`
- Test: `SimpleSSH.Updater.UnitTests/Factories/AppUpdaterFactoryTests.cs`

`UpdateManager` cannot be exercised without an installed app, so the Velopack service itself is verified by building and by the manual install/update check in Task 8. The factory *is* testable: in a test run the app is not installed, so it must fall back to notify-only.

- [ ] **Step 1: Write the failing factory test**

`SimpleSSH.Updater.UnitTests/Factories/AppUpdaterFactoryTests.cs`:

```csharp
using SimpleSSH.Updater.Factories;

namespace SimpleSSH.Updater.UnitTests.Factories;

/// <summary>
/// Tests for <see cref="AppUpdaterFactory"/> service selection.
/// </summary>
public sealed class AppUpdaterFactoryTests
{
    [Fact]
    public void Create_AppNotInstalled_ReturnsNotifyOnlyService()
    {
        var service = AppUpdaterFactory.Create(UpdaterOptions.Default, NullLoggerFactory.Instance);

        Assert.Equal(UpdateMode.NotifyOnly, service.Mode);
    }
}
```

- [ ] **Step 2: Run to verify it fails**

Run: `dotnet test SimpleSSH.Updater.UnitTests -v q --nologo`
Expected: build FAIL — `AppUpdaterFactory` does not exist.

- [ ] **Step 3: Implement the Velopack service**

`SimpleSSH.Updater/Services/VelopackUpdateService.cs`:

```csharp
using Velopack;
using Velopack.Sources;

namespace SimpleSSH.Updater.Services;

/// <summary>
/// Self-updating implementation backed by Velopack, reading packages straight from the public GitHub releases.
/// </summary>
internal sealed class VelopackUpdateService : IAppUpdateService
{
    private readonly UpdaterOptions _options;

    private readonly ILogger<VelopackUpdateService> _logger;

    private readonly UpdateManager _manager;

    private UpdateInfo? _pendingUpdate;

    /// <summary>Creates the service for the given release source.</summary>
    /// <param name="options">The repository that hosts releases.</param>
    /// <param name="logger">Logger for check failures.</param>
    public VelopackUpdateService(UpdaterOptions options, ILogger<VelopackUpdateService> logger)
    {
        _options = options;

        _logger = logger;

        _manager = new UpdateManager(new GithubSource(options.RepositoryUrl, null, false));
    }

    /// <summary>True when the app was installed by Velopack (false for IDE runs and loose-folder runs).</summary>
    public bool IsInstalled => _manager.IsInstalled;

    /// <inheritdoc />
    public string? CurrentVersion => _manager.CurrentVersion?.ToString();

    /// <inheritdoc />
    public UpdateMode Mode => UpdateMode.SelfUpdate;

    /// <inheritdoc />
    public async Task<AppUpdateInfo?> CheckForUpdateAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        try
        {
            // Velopack's check API does not accept a cancellation token.
            var update = await _manager.CheckForUpdatesAsync().ConfigureAwait(false);

            if (update is null)
            {
                return null;
            }

            _pendingUpdate = update;

            var version = update.TargetFullRelease.Version.ToString();

            return new AppUpdateInfo(version, _options.GetReleasePageUrl(version));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Update check failed");

            return null;
        }
    }

    /// <inheritdoc />
    public async Task ApplyAndRestartAsync(CancellationToken cancellationToken)
    {
        var update = _pendingUpdate ?? throw new InvalidOperationException("No update has been found; call CheckForUpdateAsync first.");

        await _manager.DownloadUpdatesAsync(update, cancelToken: cancellationToken).ConfigureAwait(false);

        _manager.ApplyUpdatesAndRestart(update);
    }
}
```

If the compiler reports a different member name (for example `CurrentVersion` type, or the `GithubSource` constructor arity) for Velopack 1.2.0, adjust to what the compiler/IntelliSense shows — GitHubMonitor's `DesktopUpdateService.cs` uses the same `UpdateManager`, `CheckForUpdatesAsync`, `DownloadUpdatesAsync(info, cancelToken:)` and `ApplyUpdatesAndRestart(info)` calls.

- [ ] **Step 4: Implement the factory**

`SimpleSSH.Updater/Factories/AppUpdaterFactory.cs`:

```csharp
using SimpleSSH.Updater.Services;
using SimpleSSH.Updater.Versioning;

namespace SimpleSSH.Updater.Factories;

/// <summary>
/// Chooses between the Velopack self-updater and the notify-only release checker.
/// </summary>
internal static class AppUpdaterFactory
{
    private static readonly Lazy<HttpClient> SharedHttpClient = new(() => new HttpClient { Timeout = TimeSpan.FromSeconds(15) });

    /// <summary>Creates the update service appropriate for the current platform and install state.</summary>
    /// <param name="options">The repository that hosts releases.</param>
    /// <param name="loggerFactory">Source of loggers for the created service.</param>
    /// <returns>A Velopack service when installed on a desktop OS; otherwise the notify-only service.</returns>
    public static IAppUpdateService Create(UpdaterOptions options, ILoggerFactory loggerFactory)
    {
        if (SupportsVelopack())
        {
            var velopack = new VelopackUpdateService(options, loggerFactory.CreateLogger<VelopackUpdateService>());

            if (velopack.IsInstalled)
            {
                return velopack;
            }
        }

        return new GitHubReleaseUpdateService(
            SharedHttpClient.Value,
            options,
            AppVersion.Current(),
            loggerFactory.CreateLogger<GitHubReleaseUpdateService>());
    }

    private static bool SupportsVelopack()
    {
        return OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() || OperatingSystem.IsLinux();
    }
}
```

`OperatingSystem.IsLinux()` is false on Android, so Android never constructs `UpdateManager`.

- [ ] **Step 5: Implement the bootstrap**

`SimpleSSH.Updater/UpdaterBootstrap.cs`:

```csharp
using Velopack;

namespace SimpleSSH.Updater;

/// <summary>
/// Startup hook that lets Velopack handle install/uninstall/update command lines.
/// </summary>
public static class UpdaterBootstrap
{
    /// <summary>
    /// Runs Velopack's startup hooks. Call this first in <c>Main</c>, before any UI is created. No-op on platforms without Velopack.
    /// </summary>
    public static void Initialize()
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsMacOS() && !OperatingSystem.IsLinux())
        {
            return;
        }

        VelopackApp.Build().Run();
    }
}
```

- [ ] **Step 6: Run tests and build**

Run: `dotnet test SimpleSSH.Updater.UnitTests -v q --nologo`
Expected: PASS, including `Create_AppNotInstalled_ReturnsNotifyOnlyService`. Also confirm there are no warnings promoted to errors; if Velopack produces AOT/trim warnings, add narrowly scoped `<NoWarn>` entries to the library csproj (see Task 1 note) and re-run.

- [ ] **Step 7: Commit**

```bash
git branch --show-current
git add SimpleSSH.Updater SimpleSSH.Updater.UnitTests
git commit -m "feat(updater): add Velopack service, factory and startup bootstrap

Co-Authored-By: Claude Sonnet 5.5 <noreply@anthropic.com>"
```

---

### Task 5: Banner view model (TDD)

**Files:**
- Create: `SimpleSSH.Updater/ViewModels/UpdateBannerViewModel.cs`
- Test: `SimpleSSH.Updater.UnitTests/ViewModels/UpdateBannerViewModelTests.cs`

- [ ] **Step 1: Write the failing tests**

`SimpleSSH.Updater.UnitTests/ViewModels/UpdateBannerViewModelTests.cs`:

```csharp
using SimpleSSH.Updater.ViewModels;

namespace SimpleSSH.Updater.UnitTests.ViewModels;

/// <summary>
/// Tests for <see cref="UpdateBannerViewModel"/> state transitions.
/// </summary>
public sealed class UpdateBannerViewModelTests
{
    private static readonly AppUpdateInfo Update = new("1.2.0", "https://example.test/releases/v1.2.0");

    [Fact]
    public async Task CheckAsync_NoUpdate_StaysHidden()
    {
        var service = new FakeUpdateService(UpdateMode.SelfUpdate, null);

        var viewModel = new UpdateBannerViewModel(service, (_, _) => Task.CompletedTask);

        await viewModel.CheckAsync(CancellationToken.None);

        Assert.False(viewModel.IsVisible);
    }

    [Fact]
    public async Task CheckAsync_UpdateInSelfUpdateMode_ShowsRestartAction()
    {
        var service = new FakeUpdateService(UpdateMode.SelfUpdate, Update);

        var viewModel = new UpdateBannerViewModel(service, (_, _) => Task.CompletedTask);

        await viewModel.CheckAsync(CancellationToken.None);

        Assert.True(viewModel.IsVisible);

        Assert.Equal("Restart & update", viewModel.ActionText);

        Assert.Contains("1.2.0", viewModel.Message);
    }

    [Fact]
    public async Task CheckAsync_UpdateInNotifyOnlyMode_ShowsDownloadAction()
    {
        var service = new FakeUpdateService(UpdateMode.NotifyOnly, Update);

        var viewModel = new UpdateBannerViewModel(service, (_, _) => Task.CompletedTask);

        await viewModel.CheckAsync(CancellationToken.None);

        Assert.Equal("Download", viewModel.ActionText);
    }

    [Fact]
    public async Task ActAsync_SelfUpdate_AppliesUpdate()
    {
        var service = new FakeUpdateService(UpdateMode.SelfUpdate, Update);

        var viewModel = new UpdateBannerViewModel(service, (_, _) => Task.CompletedTask);

        await viewModel.CheckAsync(CancellationToken.None);

        await viewModel.ActAsync(CancellationToken.None);

        Assert.Equal(1, service.ApplyCalls);

        Assert.False(viewModel.IsBusy);
    }

    [Fact]
    public async Task ActAsync_NotifyOnly_OpensReleaseUrlWithoutApplying()
    {
        var service = new FakeUpdateService(UpdateMode.NotifyOnly, Update);

        string? opened = null;

        var viewModel = new UpdateBannerViewModel(service, (url, _) =>
        {
            opened = url;

            return Task.CompletedTask;
        });

        await viewModel.CheckAsync(CancellationToken.None);

        await viewModel.ActAsync(CancellationToken.None);

        Assert.Equal(Update.ReleaseUrl, opened);

        Assert.Equal(0, service.ApplyCalls);
    }

    [Fact]
    public async Task ActAsync_ApplyThrows_ShowsErrorAndKeepsBannerVisible()
    {
        var service = new FakeUpdateService(UpdateMode.SelfUpdate, Update)
        {
            ApplyException = new InvalidOperationException("disk full"),
        };

        var viewModel = new UpdateBannerViewModel(service, (_, _) => Task.CompletedTask);

        await viewModel.CheckAsync(CancellationToken.None);

        await viewModel.ActAsync(CancellationToken.None);

        Assert.True(viewModel.IsVisible);

        Assert.False(viewModel.IsBusy);

        Assert.Contains("disk full", viewModel.ErrorText);
    }

    [Fact]
    public async Task Dismiss_AfterUpdateFound_HidesBanner()
    {
        var service = new FakeUpdateService(UpdateMode.SelfUpdate, Update);

        var viewModel = new UpdateBannerViewModel(service, (_, _) => Task.CompletedTask);

        await viewModel.CheckAsync(CancellationToken.None);

        viewModel.Dismiss();

        Assert.False(viewModel.IsVisible);
    }

    [Fact]
    public async Task CheckAsync_UpdateFound_RaisesChanged()
    {
        var service = new FakeUpdateService(UpdateMode.SelfUpdate, Update);

        var viewModel = new UpdateBannerViewModel(service, (_, _) => Task.CompletedTask);

        var raised = 0;

        viewModel.Changed += (_, _) => raised++;

        await viewModel.CheckAsync(CancellationToken.None);

        Assert.True(raised > 0);
    }

    private sealed class FakeUpdateService(UpdateMode mode, AppUpdateInfo? update) : IAppUpdateService
    {
        public int ApplyCalls { get; private set; }

        public Exception? ApplyException { get; init; }

        public string? CurrentVersion => "1.0.0";

        public UpdateMode Mode => mode;

        public Task<AppUpdateInfo?> CheckForUpdateAsync(CancellationToken cancellationToken)
        {
            return Task.FromResult(update);
        }

        public Task ApplyAndRestartAsync(CancellationToken cancellationToken)
        {
            ApplyCalls++;

            return ApplyException is null ? Task.CompletedTask : Task.FromException(ApplyException);
        }
    }
}
```

- [ ] **Step 2: Run to verify failure**

Run: `dotnet test SimpleSSH.Updater.UnitTests -v q --nologo`
Expected: build FAIL — `UpdateBannerViewModel` does not exist.

- [ ] **Step 3: Implement the view model**

`SimpleSSH.Updater/ViewModels/UpdateBannerViewModel.cs`:

```csharp
namespace SimpleSSH.Updater.ViewModels;

/// <summary>
/// State and actions behind the update banner. Independent of any UI framework; the control re-renders on <see cref="Changed"/>.
/// </summary>
internal sealed class UpdateBannerViewModel(
    IAppUpdateService updateService,
    Func<string, CancellationToken, Task> openUrlAsync)
{
    private const string SelfUpdateActionText = "Restart & update";

    private const string NotifyOnlyActionText = "Download";

    private AppUpdateInfo? _update;

    /// <summary>Raised after any state change. May be raised from a background thread.</summary>
    public event EventHandler? Changed;

    /// <summary>True while an update is available and the banner has not been dismissed.</summary>
    public bool IsVisible { get; private set; }

    /// <summary>True while an update is being downloaded and applied.</summary>
    public bool IsBusy { get; private set; }

    /// <summary>The banner text.</summary>
    public string Message { get; private set; } = string.Empty;

    /// <summary>The primary button label.</summary>
    public string ActionText { get; private set; } = string.Empty;

    /// <summary>The last apply error, or null.</summary>
    public string? ErrorText { get; private set; }

    /// <summary>Checks for an update and shows the banner if one exists.</summary>
    /// <param name="cancellationToken">Cancels the check.</param>
    /// <returns>A task that completes when the check finishes.</returns>
    public async Task CheckAsync(CancellationToken cancellationToken)
    {
        var update = await updateService.CheckForUpdateAsync(cancellationToken).ConfigureAwait(false);

        if (update is null)
        {
            return;
        }

        _update = update;

        Message = $"SimpleSSH {update.Version} is available.";

        ActionText = updateService.Mode == UpdateMode.SelfUpdate ? SelfUpdateActionText : NotifyOnlyActionText;

        IsVisible = true;

        RaiseChanged();
    }

    /// <summary>Runs the primary action: apply and restart, or open the release page.</summary>
    /// <param name="cancellationToken">Cancels the action.</param>
    /// <returns>A task that completes when the action finishes (a successful self-update restarts the app).</returns>
    public async Task ActAsync(CancellationToken cancellationToken)
    {
        if (_update is null || IsBusy)
        {
            return;
        }

        if (updateService.Mode == UpdateMode.NotifyOnly)
        {
            await openUrlAsync(_update.ReleaseUrl, cancellationToken).ConfigureAwait(false);

            return;
        }

        IsBusy = true;

        ErrorText = null;

        RaiseChanged();

        try
        {
            await updateService.ApplyAndRestartAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ErrorText = $"Update failed: {ex.Message}";
        }
        finally
        {
            IsBusy = false;

            RaiseChanged();
        }
    }

    /// <summary>Hides the banner for this session.</summary>
    public void Dismiss()
    {
        IsVisible = false;

        RaiseChanged();
    }

    private void RaiseChanged()
    {
        Changed?.Invoke(this, EventArgs.Empty);
    }
}
```

- [ ] **Step 4: Run tests to verify they pass**

Run: `dotnet test SimpleSSH.Updater.UnitTests -v q --nologo`
Expected: PASS (all tests).

- [ ] **Step 5: Commit**

```bash
git branch --show-current
git add SimpleSSH.Updater SimpleSSH.Updater.UnitTests
git commit -m "feat(updater): add update banner view model

Co-Authored-By: Claude Sonnet 5.5 <noreply@anthropic.com>"
```

---

### Task 6: Banner control

**Files:**
- Create: `SimpleSSH.Updater/Controls/UpdateBanner.cs`

The control is code-only (no `.axaml`, no bindings) so it has no dependency on the host's data context or theme resources, and is AOT-safe by construction.

- [ ] **Step 1: Implement the control**

`SimpleSSH.Updater/Controls/UpdateBanner.cs`:

```csharp
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using SimpleSSH.Updater.Factories;
using SimpleSSH.Updater.ViewModels;

namespace SimpleSSH.Updater.Controls;

/// <summary>
/// Self-contained "update available" banner. Place it anywhere; it checks once when attached and stays collapsed unless an update exists.
/// </summary>
public sealed class UpdateBanner : UserControl
{
    private readonly UpdateBannerViewModel _viewModel;

    private readonly TextBlock _messageText = new() { VerticalAlignment = VerticalAlignment.Center };

    private readonly TextBlock _errorText = new() { Foreground = Brushes.Salmon, IsVisible = false };

    private readonly Button _actionButton = new() { VerticalAlignment = VerticalAlignment.Center };

    private readonly Button _dismissButton = new() { Content = "Later", VerticalAlignment = VerticalAlignment.Center };

    private readonly CancellationTokenSource _lifetime = new();

    private bool _checkStarted;

    /// <summary>Creates a banner using the platform-appropriate update service for the shipped repository.</summary>
    public UpdateBanner()
        : this(AppUpdaterFactory.Create(UpdaterOptions.Default, NullLoggerFactory.Instance))
    {
    }

    internal UpdateBanner(IAppUpdateService updateService)
    {
        _viewModel = new UpdateBannerViewModel(updateService, OpenUrlAsync);

        _viewModel.Changed += (_, _) => Dispatcher.UIThread.Post(Render);

        _actionButton.Click += async (_, _) => await _viewModel.ActAsync(_lifetime.Token).ConfigureAwait(true);

        _dismissButton.Click += (_, _) => _viewModel.Dismiss();

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            Children = { _messageText, _actionButton, _dismissButton },
        };

        Content = new Border
        {
            Background = new SolidColorBrush(Color.Parse("#1F3A5F")),
            BorderBrush = new SolidColorBrush(Color.Parse("#3C6BA8")),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(12, 8),
            Child = new StackPanel
            {
                Spacing = 4,
                Children = { buttons, _errorText },
            },
        };

        IsVisible = false;
    }

    /// <inheritdoc />
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);

        if (_checkStarted)
        {
            return;
        }

        _checkStarted = true;

        _ = Task.Run(() => _viewModel.CheckAsync(_lifetime.Token));
    }

    private void Render()
    {
        IsVisible = _viewModel.IsVisible;

        _messageText.Text = _viewModel.Message;

        _actionButton.Content = _viewModel.ActionText;

        _actionButton.IsEnabled = !_viewModel.IsBusy;

        _errorText.Text = _viewModel.ErrorText;

        _errorText.IsVisible = !string.IsNullOrEmpty(_viewModel.ErrorText);
    }

    private async Task OpenUrlAsync(string url, CancellationToken cancellationToken)
    {
        var topLevel = await Dispatcher.UIThread.InvokeAsync(() => TopLevel.GetTopLevel(this)).ConfigureAwait(false);

        if (topLevel is null)
        {
            return;
        }

        await Dispatcher.UIThread.InvokeAsync(() => topLevel.Launcher.LaunchUriAsync(new Uri(url))).ConfigureAwait(false);
    }
}
```

If `topLevel.Launcher.LaunchUriAsync` does not exist in Avalonia 12.2.1, use the compiler error to find the current launcher API (`TopLevel.Launcher` returns an `ILauncher`); the intent is "open this URL in the system browser".

An unhandled exception in the fire-and-forget `Task.Run` would be unobserved; `CheckAsync` only throws on cancellation, which is intended and harmless.

- [ ] **Step 2: Build**

Run: `dotnet build SimpleSSH.Updater -c Debug --nologo -v q`
Expected: Build succeeded, 0 warnings, 0 errors.

- [ ] **Step 3: Commit**

```bash
git branch --show-current
git add SimpleSSH.Updater
git commit -m "feat(updater): add self-contained UpdateBanner control

Co-Authored-By: Claude Sonnet 5.5 <noreply@anthropic.com>"
```

---

### Task 7: Integrate into the existing app

**Files:**
- Modify: `Directory.Build.props`, `SimpleSSH/SimpleSSH.csproj`, `SimpleSSH.Desktop/SimpleSSH.Desktop.csproj`, `SimpleSSH.Desktop/Program.cs`, `SimpleSSH/Views/MainView.axaml`

- [ ] **Step 1: Add the single version source**

In `Directory.Build.props`, add inside the first `<PropertyGroup>` (after `<AvaloniaVersion>`):

```xml
    <!-- Single source of truth for the app version; releases are tagged v<Version>. -->
    <Version>1.0.0</Version>
```

(Deviation from the spec, which put `<Version>` in the Desktop csproj: Android also needs the same version for its notify-only comparison, so one shared property avoids two sources of truth. `scripts/publish.ps1` reads it from here.)

- [ ] **Step 2: Add project references**

In `SimpleSSH/SimpleSSH.csproj`, extend the `ProjectReference` ItemGroup:

```xml
    <ProjectReference Include="..\SimpleSSH.Core\SimpleSSH.Core.csproj" />
    <ProjectReference Include="..\SimpleSSH.Updater\SimpleSSH.Updater.csproj" />
```

In `SimpleSSH.Desktop/SimpleSSH.Desktop.csproj`, extend its `ProjectReference` ItemGroup:

```xml
    <ProjectReference Include="..\SimpleSSH\SimpleSSH.csproj" />
    <ProjectReference Include="..\SimpleSSH.Updater\SimpleSSH.Updater.csproj" />
```

(`SimpleSSH.Android` gets the updater transitively through `SimpleSSH`; no change needed.)

- [ ] **Step 3: Call the bootstrap first in `Main`**

In `SimpleSSH.Desktop/Program.cs` replace the `Main` method and add the using:

```csharp
using System;
using Avalonia;
using SimpleSSH.Updater;

namespace SimpleSSH.Desktop;

/// <summary>
/// Cross-platform desktop entry point for SimpleSSH (Windows, macOS, Linux).
/// </summary>
internal static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        UpdaterBootstrap.Initialize();

        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();
}
```

- [ ] **Step 4: Overlay the banner on the main content row**

In `SimpleSSH/Views/MainView.axaml`, add the namespace to the root element's attributes (next to `xmlns:views`):

```xml
             xmlns:updater="using:SimpleSSH.Updater.Controls"
```

and insert this element as the **last child** of the `<Grid Grid.Row="1">` (i.e. immediately before its closing `</Grid>` — the second-to-last `</Grid>` in the file, right above the final `    </Grid>` and `</UserControl>`), so it overlays the content without changing any row definitions:

```xml
            <updater:UpdateBanner HorizontalAlignment="Right"
                                  VerticalAlignment="Top"
                                  Margin="0,8,12,0" />
```

- [ ] **Step 5: Build the whole solution and run tests**

```bash
dotnet build SimpleSSH.sln -c Debug --nologo -v q
dotnet test SimpleSSH.Updater.UnitTests -v q --nologo
```

Expected: build succeeds (the Android project may need the Android workload; if it was not buildable before this change, that is pre-existing — confirm with `git stash` only if in doubt), tests PASS.

- [ ] **Step 6: Smoke-run the desktop app**

Run: `dotnet run --project SimpleSSH.Desktop/SimpleSSH.Desktop.csproj -c Debug`
Expected: the app starts and looks unchanged (no banner: running from the IDE is "not installed", and the notify-only check finds no newer release than `1.0.0` or the repo has no releases yet). Close the app.

- [ ] **Step 7: Commit**

```bash
git branch --show-current
git add Directory.Build.props SimpleSSH SimpleSSH.Desktop
git commit -m "feat(updater): wire SimpleSSH.Updater into the desktop app

Co-Authored-By: Claude Sonnet 5.5 <noreply@anthropic.com>"
```

---

### Task 8: Publish script and AOT/pack verification

**Files:**
- Create: `scripts/publish.ps1`

- [ ] **Step 1: Write the publish script**

`scripts/publish.ps1` (PowerShell 7; runs on Windows, macOS and Linux):

```powershell
#!/usr/bin/env pwsh
# Publishes this OS's SimpleSSH Velopack release and merges it into the GitHub release v<Version>.
# Run it once on each OS you ship (NativeAOT cannot cross-compile): Windows, macOS, Linux.
# Prereqs: PowerShell 7, .NET 11 SDK, gh CLI (authenticated), vpk (dotnet tool install -g vpk — same
#          version as the Velopack NuGet package), platform C++ toolchain for NativeAOT.
# Flow: bump <Version> in Directory.Build.props, commit AND PUSH, then run this script.
$ErrorActionPreference = "Stop"

$repoRoot = Split-Path $PSScriptRoot -Parent
$repoUrl = "https://github.com/ScottRFrost/SimpleSSH"
$propsPath = Join-Path $repoRoot "Directory.Build.props"
$version = ([xml](Get-Content $propsPath)).Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1

if (-not $version) { throw "No <Version> found in $propsPath" }

if ($IsWindows) { $rid = "win-x64"; $mainExe = "SimpleSSH.Desktop.exe"; $icon = "SimpleSSH/Assets/appicon.ico" }
elseif ($IsMacOS) { $rid = "osx-arm64"; $mainExe = "SimpleSSH.Desktop"; $icon = $null }
elseif ($IsLinux) { $rid = "linux-x64"; $mainExe = "SimpleSSH.Desktop"; $icon = "SimpleSSH/Assets/appicon.png" }
else { throw "Unsupported OS" }

# `gh release`/`vpk upload` tag against the remote default branch HEAD; unpushed commits would be mistagged.
$unpushed = git -C $repoRoot rev-list "@{u}..HEAD" --count
if ($LASTEXITCODE -ne 0 -or [int]$unpushed -gt 0) { throw "Push your commits before publishing (unpushed: $unpushed)." }

Write-Host "Publishing SimpleSSH v$version for $rid"

$publishDir = Join-Path $repoRoot "publish/desktop-$rid"
$releaseDir = Join-Path $repoRoot "publish/releases-$rid"

Remove-Item $publishDir -Recurse -Force -ErrorAction SilentlyContinue
Remove-Item $releaseDir -Recurse -Force -ErrorAction SilentlyContinue

dotnet publish (Join-Path $repoRoot "SimpleSSH.Desktop/SimpleSSH.Desktop.csproj") -c Release -r $rid -o $publishDir
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed with exit code $LASTEXITCODE" }

# The csproj's macOS target drops a hand-made SimpleSSH.app into the publish dir; vpk builds its own bundle.
Remove-Item (Join-Path $publishDir "SimpleSSH.app") -Recurse -Force -ErrorAction SilentlyContinue

$token = if ($env:GITHUB_PAT) { $env:GITHUB_PAT } else { (gh auth token) }

# Best effort: previous releases give vpk a baseline for delta packages. Failure is expected on the first release.
try {
    vpk download github --repoUrl $repoUrl --outputDir $releaseDir --token $token
    if ($LASTEXITCODE -ne 0) { Write-Warning "No previous release found; building full package only." }
} catch {
    Write-Warning "No previous release found; building full package only."
}

$packArgs = @("pack", "--packId", "SimpleSSH", "--packVersion", $version, "--packDir", $publishDir, "--mainExe", $mainExe, "--outputDir", $releaseDir)
if ($icon) { $packArgs += @("--icon", (Join-Path $repoRoot $icon)) }
vpk @packArgs
if ($LASTEXITCODE -ne 0) { throw "vpk pack failed with exit code $LASTEXITCODE" }

# --merge adds this OS's assets to the existing release when another OS already created it.
vpk upload github --repoUrl $repoUrl --outputDir $releaseDir --tag "v$version" --releaseName "SimpleSSH $version" --merge --publish --token $token
if ($LASTEXITCODE -ne 0) { throw "vpk upload failed with exit code $LASTEXITCODE" }

Write-Host "Done. SimpleSSH v$version ($rid) published."
```

The `vpk` flag names above follow GitHubMonitor's working script and Velopack's documented `download github` / `upload github` commands; before the first real publish run `vpk upload github -h` and `vpk pack -h` and correct any flag the installed `vpk` spells differently.

- [ ] **Step 2: AOT publish check (Windows)**

```powershell
dotnet publish SimpleSSH.Desktop/SimpleSSH.Desktop.csproj -c Release -r win-x64 -o publish/aot-check
```

Expected: succeeds with no new trim/AOT warnings attributable to `SimpleSSH.Updater` or Velopack, and `publish/aot-check/SimpleSSH.Desktop.exe` exists. If it fails or warns, **stop and report to the user** (spec: do not silently drop AOT). Then run `publish/aot-check/SimpleSSH.Desktop.exe` once to confirm the app starts.

- [ ] **Step 3: Pack check without uploading (Windows)**

```powershell
vpk pack --packId SimpleSSH --packVersion 1.0.0 --packDir publish/aot-check --mainExe SimpleSSH.Desktop.exe --outputDir publish/pack-check --icon SimpleSSH/Assets/appicon.ico
```

Expected: `publish/pack-check` contains `SimpleSSH-win-Setup.exe`, a `-full.nupkg`, `RELEASES`/`releases.win.json`. Clean up: `Remove-Item publish/aot-check, publish/pack-check -Recurse -Force` (both are under the gitignored `publish/`).

- [ ] **Step 4: Commit**

```bash
git branch --show-current
git add scripts/publish.ps1
git commit -m "build: add cross-platform Velopack publish script

Co-Authored-By: Claude Sonnet 5.5 <noreply@anthropic.com>"
```

---

### Task 9: Spec amendment and handoff notes

**Files:**
- Modify: `docs/superpowers/specs/2026-12-11-app-updater-design.md`

- [ ] **Step 1: Align the spec with what was built**

In the spec: change "Version source of truth is `<Version>` in `SimpleSSH.Desktop.csproj`" to "`<Version>` in `Directory.Build.props` (shared so Android compares against the same version)"; in "Integration points" item 2 drop the Android csproj reference ("reached transitively through `SimpleSSH`") and add `Directory.Build.props` as a modified file.

- [ ] **Step 2: Commit**

```bash
git branch --show-current
git add docs
git commit -m "docs: align updater spec with implementation

Co-Authored-By: Claude Sonnet 5.5 <noreply@anthropic.com>"
```

- [ ] **Step 3: Report what is and is not verified**

Report to the user, plainly:
- Verified here: solution build, unit tests, Windows AOT publish, `vpk pack` output.
- **Not verified** until run on those systems: macOS and Linux publish/pack (including how `vpk` treats the bundle layout), Android build and banner, and the real install → update loop (needs a first published release, then a second release with a higher version, installed from the first).
- The log output is currently a `NullLoggerFactory`; update-check failures are silent by design and not visible anywhere until the app has a logger to pass in.

---

## Self-review

- **Spec coverage:** separate library with no `SimpleSSH`/`Core` references (Task 1); interface/models/options (2); notify-only service with AOT-safe JSON (3); Velopack service, factory and Android guard, bootstrap (4); banner VM and control with Download/Restart modes, dismiss, error display, check-once (5, 6); four integration points (7); cross-platform publish with per-OS builds, `--merge`, delta baseline, unpushed-commit guard, macOS bundle reconciliation (8); AOT check with stop-and-report (8); tests per spec list (2–5); unverified platforms called out (9). Deviation recorded: version in `Directory.Build.props`, Android reference transitive.
- **Placeholders:** none; the only conditional guidance is API-name drift in Velopack/Avalonia and `vpk` flags, which can only be settled against the real packages and are flagged with how to resolve them.
- **Type consistency:** `IAppUpdateService` (`CurrentVersion`, `Mode`, `CheckForUpdateAsync(ct)`, `ApplyAndRestartAsync(ct)`), `AppUpdateInfo(Version, ReleaseUrl)`, `UpdaterOptions(Owner, Repository)` with `Default`/`RepositoryUrl`/`LatestReleaseApiUrl`/`GetReleasePageUrl`, `ReleaseVersion.IsNewer/Normalize`, `AppVersion.Current()`, `AppUpdaterFactory.Create(options, loggerFactory)`, `UpdateBannerViewModel(service, openUrlAsync)` with `CheckAsync/ActAsync/Dismiss/Changed` are used identically across tasks.
