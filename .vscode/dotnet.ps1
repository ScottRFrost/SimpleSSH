# .vscode/dotnet.ps1
# This script is used to find the dotnet executable and run it.

$workspaceRoot = Split-Path -Parent $PSScriptRoot

if (-not [string]::IsNullOrEmpty($env:PATH) -and $env:PATH.Contains('"')) {
    # Strip stray double quotes from PATH entries so cmd.exe/vcvarsall.bat does not
    # fail with exit code 255 during NativeAOT linking (causing bare "link" -> 9009).
    $env:PATH = $env:PATH -replace '"', ''
}

$rawCandidates = [System.Collections.Generic.List[string]]::new()
if (-not [string]::IsNullOrWhiteSpace($env:DOTNET_ROOT)) {
    $rawCandidates.Add((Join-Path $env:DOTNET_ROOT 'dotnet.exe'))
}
foreach ($cmd in (Get-Command dotnet -CommandType Application -All -ErrorAction SilentlyContinue)) {
    if (-not [string]::IsNullOrWhiteSpace($cmd.Source)) {
        $rawCandidates.Add($cmd.Source)
    }
}
if (-not [string]::IsNullOrWhiteSpace($env:USERPROFILE)) {
    $rawCandidates.Add((Join-Path $env:USERPROFILE '.dotnet\dotnet.exe'))
}
if (-not [string]::IsNullOrWhiteSpace($env:ProgramFiles)) {
    $rawCandidates.Add((Join-Path $env:ProgramFiles 'dotnet\dotnet.exe'))
}
if (-not [string]::IsNullOrWhiteSpace(${env:ProgramFiles(x86)})) {
    $rawCandidates.Add((Join-Path ${env:ProgramFiles(x86)} 'dotnet\dotnet.exe'))
}

$seen = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::OrdinalIgnoreCase)
$candidates = [System.Collections.Generic.List[string]]::new()
foreach ($raw in $rawCandidates) {
    if ([string]::IsNullOrWhiteSpace($raw)) { continue }
    $fullPath = [System.IO.Path]::GetFullPath($raw)
    if ($seen.Add($fullPath) -and (Test-Path -LiteralPath $fullPath -PathType Leaf)) {
        $candidates.Add($fullPath)
    }
}

if ($candidates.Count -eq 0) {
    [Console]::Error.WriteLine('Could not locate dotnet.exe in DOTNET_ROOT, PATH, %USERPROFILE%\.dotnet, ProgramFiles, or ProgramFiles(x86).')
    exit 1
}

$dotnetExe = $null
$origDotnetRoot = $env:DOTNET_ROOT
$origEap = $ErrorActionPreference
$ErrorActionPreference = 'Continue'
Push-Location $workspaceRoot
try {
    foreach ($candidate in $candidates) {
        $env:DOTNET_ROOT = Split-Path -Parent $candidate
        & $candidate --version *>$null
        if ($LASTEXITCODE -eq 0) {
            $dotnetExe = $candidate
            break
        }
    }
}
finally {
    Pop-Location
    $env:DOTNET_ROOT = $origDotnetRoot
    $ErrorActionPreference = $origEap
}

if (-not $dotnetExe) {
    $dotnetExe = $candidates[0]
}

$dotnetRoot = Split-Path -Parent $dotnetExe
$env:DOTNET_ROOT = $dotnetRoot
if ([string]::IsNullOrEmpty($env:PATH)) {
    $env:PATH = $dotnetRoot
}
elseif (-not $env:PATH.StartsWith("$dotnetRoot;", [System.StringComparison]::OrdinalIgnoreCase) -and -not [string]::Equals($env:PATH, $dotnetRoot, [System.StringComparison]::OrdinalIgnoreCase)) {
    $env:PATH = "$dotnetRoot;$($env:PATH)"
}

& $dotnetExe @args
$exitCode = $LASTEXITCODE

if ($exitCode -eq 0 -and ($args.Count -eq 0 -or $args[0] -ne 'clean')) {
    $envFilePath = Join-Path $workspaceRoot 'SimpleSSH.Desktop\obj\dotnet.env'
    $envDir = Split-Path -Parent $envFilePath
    if (-not (Test-Path -LiteralPath $envDir -PathType Container)) {
        New-Item -Path $envDir -ItemType Directory -Force | Out-Null
    }
    $utf8NoBom = [System.Text.UTF8Encoding]::new($false)
    [System.IO.File]::WriteAllText($envFilePath, "DOTNET_ROOT=$dotnetRoot`n", $utf8NoBom)
}

exit $exitCode
