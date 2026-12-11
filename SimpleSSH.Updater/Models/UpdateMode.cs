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
