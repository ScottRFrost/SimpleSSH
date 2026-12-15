namespace SimpleSSH.Updater.Models;

/// <summary>
/// An update that is available to install.
/// </summary>
/// <param name="Version">The new version without a leading "v" (for example <c>1.2.0</c>).</param>
/// <param name="ReleaseUrl">The GitHub release page for that version.</param>
public sealed record AppUpdateInfo(string Version, string ReleaseUrl);
