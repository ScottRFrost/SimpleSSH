using SimpleSSH.Core.Models;

namespace SimpleSSH.Core.Abstractions;

public enum AppRoute
{
    Main,
    EditProfile,
    Settings,
    PortForwards,
    KeyManager
}

/// <summary>
/// Route navigation contract shared across Desktop and Android UI heads.
/// </summary>
public interface INavigationService
{
    AppRoute CurrentRoute { get; }

    void NavigateToMain();

    void NavigateToEditProfile(SshConnectionProfile? profile = null);

    void NavigateToSettings();

    void NavigateToPortForwards(SshConnectionProfile? preferredProfile = null);

    void NavigateToKeyManager();

    bool GoBack();
}
