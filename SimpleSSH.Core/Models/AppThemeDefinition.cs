namespace SimpleSSH.Core.Models;

/// <summary>
/// Immutable definition of an application UI + terminal color theme.
/// </summary>
public sealed record AppThemeDefinition(
    string Id,
    string Name,
    string Description,
    bool IsLight,
    string Surface,
    string SurfaceContainerLowest,
    string SurfaceContainerLow,
    string SurfaceContainer,
    string SurfaceContainerHigh,
    string SurfaceContainerHighest,
    string OnSurface,
    string OnSurfaceVariant,
    string Outline,
    string OutlineVariant,
    string Primary,
    string OnPrimary,
    string PrimaryContainer,
    string OnPrimaryContainer,
    string Success,
    string SuccessContainer,
    string Warning,
    string Error,
    string OnError,
    string ErrorContainer,
    string OnErrorContainer,
    uint TerminalBackground,
    uint TerminalForeground,
    uint TerminalBoldForeground,
    uint TerminalCursor,
    uint TerminalSelectionArgb,
    uint[] Ansi16)
{
    public string SwatchBg => SurfaceContainerLowest;
    public string SwatchSurface => SurfaceContainer;
    public string SwatchAccent => Primary;
    public string SwatchSuccess => Success;
    public string SwatchError => Error;
    public string ModeBadge => IsLight ? "Light" : "Dark";
}
