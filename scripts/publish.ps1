#!/usr/bin/env pwsh
#requires -Version 7.0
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

# Pre-flight (before any build): `gh release`/`vpk upload` tag against the remote default branch HEAD, so the local
# checkout must be clean, on that branch, and identical to its upstream.
$defaultBranch = "master"
$remoteHead = git -C $repoRoot symbolic-ref refs/remotes/origin/HEAD 2>$null
if ($LASTEXITCODE -eq 0 -and $remoteHead) { $defaultBranch = ($remoteHead -replace '^refs/remotes/origin/', '') }

$branch = git -C $repoRoot branch --show-current
if ($branch -ne $defaultBranch) { throw "Publish from '$defaultBranch' (current branch: '$branch')." }

if (git -C $repoRoot status --porcelain) { throw "Working tree is not clean; commit or stash your changes before publishing." }

git -C $repoRoot rev-parse --abbrev-ref '@{u}' 2>$null | Out-Null
if ($LASTEXITCODE -ne 0) { throw "Branch '$branch' has no upstream configured; push it with -u first." }

git -C $repoRoot fetch origin
if ($LASTEXITCODE -ne 0) { throw "git fetch origin failed with exit code $LASTEXITCODE" }

$head = git -C $repoRoot rev-parse HEAD
$upstream = git -C $repoRoot rev-parse '@{u}'
if ($head -ne $upstream) { throw "HEAD ($head) differs from upstream ($upstream): push or pull before publishing." }

$token = if ($env:GITHUB_PAT) { $env:GITHUB_PAT } else { (gh auth token) }
if ([string]::IsNullOrWhiteSpace($token)) { throw "No GitHub token: set `$env:GITHUB_PAT or run 'gh auth login'." }

Write-Host "Publishing SimpleSSH v$version for $rid"

$publishDir = Join-Path $repoRoot "publish/desktop-$rid"
$releaseDir = Join-Path $repoRoot "publish/releases-$rid"

Remove-Item $publishDir -Recurse -Force -ErrorAction SilentlyContinue
Remove-Item $releaseDir -Recurse -Force -ErrorAction SilentlyContinue

dotnet publish (Join-Path $repoRoot "SimpleSSH.Desktop/SimpleSSH.Desktop.csproj") -c Release -r $rid -o $publishDir
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed with exit code $LASTEXITCODE" }

# The csproj's macOS target drops a hand-made SimpleSSH.app into the publish dir; vpk builds its own bundle.
Remove-Item (Join-Path $publishDir "SimpleSSH.app") -Recurse -Force -ErrorAction SilentlyContinue

# Best effort: previous releases give vpk a baseline for delta packages. Failure is expected on the first release.
try {
    vpk download github --repoUrl $repoUrl --outputDir $releaseDir --token $token
    if ($LASTEXITCODE -ne 0) { Write-Warning "No previous release found; building full package only." }
} catch {
    Write-Warning "No previous release found; building full package only."
}

# --skipVeloAppCheck: vpk statically looks for VelopackApp.Build().Run() in the entry assembly, but SimpleSSH calls it
# through SimpleSSH.Updater (UpdaterBootstrap.Initialize, first statement in Program.Main), which the check cannot see.
$packArgs = @("pack", "--packId", "SimpleSSH", "--packVersion", $version, "--packDir", $publishDir, "--mainExe", $mainExe, "--outputDir", $releaseDir, "--skipVeloAppCheck")
if ($icon) { $packArgs += @("--icon", (Join-Path $repoRoot $icon)) }
vpk @packArgs
if ($LASTEXITCODE -ne 0) { throw "vpk pack failed with exit code $LASTEXITCODE" }

# --merge adds this OS's assets to the existing release when another OS already created it.
vpk upload github --repoUrl $repoUrl --outputDir $releaseDir --tag "v$version" --releaseName "SimpleSSH $version" --merge --publish --token $token
if ($LASTEXITCODE -ne 0) { throw "vpk upload failed with exit code $LASTEXITCODE" }

Write-Host "Done. SimpleSSH v$version ($rid) published."
