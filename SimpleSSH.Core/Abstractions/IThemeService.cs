using SimpleSSH.Core.Models;

namespace SimpleSSH.Core.Abstractions;

/// <summary>
/// Manages active application and terminal color themes.
/// </summary>
public interface IThemeService
{
    AppThemeDefinition CurrentTheme { get; }

    IReadOnlyList<AppThemeDefinition> AvailableThemes { get; }

    void ApplyTheme(string? themeId);
}
