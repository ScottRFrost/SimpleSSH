using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Styling;
using SimpleSSH.Core.Abstractions;
using SimpleSSH.Core.Models;
using SimpleSSH.Core.Terminal;

namespace SimpleSSH.Services;

/// <summary>
/// Applies built-in UI and terminal themes live across Avalonia DynamicResources and Skia terminal rendering.
/// </summary>
public sealed class AvaloniaThemeService : IThemeService
{
    private AppThemeDefinition _currentTheme = AppThemeCatalog.Default;

    public AppThemeDefinition CurrentTheme => _currentTheme;

    public IReadOnlyList<AppThemeDefinition> AvailableThemes => AppThemeCatalog.All;

    public void ApplyTheme(string? themeId)
    {
        var theme = AppThemeCatalog.Resolve(themeId);
        _currentTheme = theme;

        TerminalColorPalette.ApplyTheme(theme);

        var app = Application.Current;
        if (app is null)
        {
            return;
        }

        app.RequestedThemeVariant = theme.IsLight ? ThemeVariant.Light : ThemeVariant.Dark;

        var res = app.Resources;

        // Stitch Fluent Semantic Tokens
        SetBrushAndColor(res, "Surface", theme.Surface);
        SetBrushAndColor(res, "SurfaceLowest", theme.SurfaceContainerLowest);
        SetBrushAndColor(res, "SurfaceLow", theme.SurfaceContainerLow);
        SetBrushAndColor(res, "SurfaceContainer", theme.SurfaceContainer);
        SetBrushAndColor(res, "SurfaceHigh", theme.SurfaceContainerHigh);
        SetBrushAndColor(res, "SurfaceHighest", theme.SurfaceContainerHighest);
        SetBrushAndColor(res, "OnSurface", theme.OnSurface);
        SetBrushAndColor(res, "OnSurfaceVariant", theme.OnSurfaceVariant);
        SetBrushAndColor(res, "Outline", theme.Outline);
        SetBrushAndColor(res, "OutlineVariant", theme.OutlineVariant);
        SetBrushAndColor(res, "Primary", theme.Primary);
        SetBrushAndColor(res, "OnPrimary", theme.OnPrimary);
        SetBrushAndColor(res, "PrimaryContainer", theme.PrimaryContainer);
        SetBrushAndColor(res, "OnPrimaryContainer", theme.OnPrimaryContainer);
        SetBrushAndColor(res, "Success", theme.Success);
        SetBrushAndColor(res, "SuccessContainer", theme.SuccessContainer);
        SetBrushAndColor(res, "Warning", theme.Warning);
        SetBrushAndColor(res, "Error", theme.Error);
        SetBrushAndColor(res, "OnError", theme.OnError);
        SetBrushAndColor(res, "ErrorContainer", theme.ErrorContainer);
        SetBrushAndColor(res, "OnErrorContainer", theme.OnErrorContainer);

        // Legacy Terminal* Aliases
        SetBrushAndColorRaw(res, "TerminalHeaderBg", theme.SurfaceContainerLowest);
        SetBrushAndColorRaw(res, "TerminalToolbarBg", theme.SurfaceContainer);
        SetBrushAndColorRaw(res, "TerminalTabActiveBg", theme.SurfaceContainer);
        SetBrushAndColorRaw(res, "TerminalTabInactiveBg", theme.SurfaceContainerLowest);
        SetBrushAndColorRaw(res, "TerminalCanvasBg", theme.SurfaceContainerLowest);
        SetBrushAndColorRaw(res, "TerminalSurfaceBg", theme.Surface);
        SetBrushAndColorRaw(res, "TerminalCardBg", theme.SurfaceContainer);
        SetBrushAndColorRaw(res, "TerminalInputBg", theme.SurfaceContainerLow);
        SetBrushAndColorRaw(res, "TerminalBorder", theme.OutlineVariant);
        SetBrushAndColorRaw(res, "TerminalAccent", theme.Primary);
        SetBrushAndColorRaw(res, "TerminalAccentHover", theme.PrimaryContainer);
        SetBrushAndColorRaw(res, "TerminalTextPrimary", theme.OnSurface);
        SetBrushAndColorRaw(res, "TerminalTextBright", theme.OnSurface);
        SetBrushAndColorRaw(res, "TerminalTextMuted", theme.OnSurfaceVariant);
        SetBrushAndColorRaw(res, "TerminalSuccess", theme.Success);
        SetBrushAndColorRaw(res, "TerminalSuccessBg", theme.SuccessContainer);
        SetBrushAndColorRaw(res, "TerminalWarning", theme.Warning);
        SetBrushAndColorRaw(res, "TerminalError", theme.Error);
        SetBrushAndColorRaw(res, "TerminalErrorBg", theme.ErrorContainer);
    }

    private static void SetBrushAndColor(IResourceDictionary resources, string tokenName, string hex)
    {
        var color = Color.Parse(hex);
        resources[$"{tokenName}Color"] = color;
        resources[$"{tokenName}Brush"] = new SolidColorBrush(color);
    }

    private static void SetBrushAndColorRaw(IResourceDictionary resources, string key, string hex)
    {
        var color = Color.Parse(hex);
        resources[$"{key}Color"] = color;
        resources[key] = new SolidColorBrush(color);
    }
}
