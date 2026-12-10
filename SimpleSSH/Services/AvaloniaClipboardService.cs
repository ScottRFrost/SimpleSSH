using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input.Platform;
using SimpleSSH.Core.Abstractions;

namespace SimpleSSH.Services;

/// <summary>
/// Avalonia implementation of <see cref="IClipboardService"/> supporting both Desktop and SingleView lifetimes.
/// </summary>
public sealed class AvaloniaClipboardService : IClipboardService
{
    public async Task<string?> GetTextAsync()
    {
        var clipboard = ResolveClipboard();
        if (clipboard is null)
        {
            return null;
        }

        try
        {
            return await clipboard.TryGetTextAsync();
        }
        catch
        {
            return null;
        }
    }

    public async Task SetTextAsync(string text)
    {
        var clipboard = ResolveClipboard();
        if (clipboard is null)
        {
            return;
        }

        try
        {
            await clipboard.SetTextAsync(text);
        }
        catch
        {
            // Ignore transient clipboard lock errors from OS/external processes.
        }
    }

    private static IClipboard? ResolveClipboard()
    {
        var lifetime = Application.Current?.ApplicationLifetime;
        return lifetime switch
        {
            IClassicDesktopStyleApplicationLifetime desktop => desktop.MainWindow?.Clipboard,
            ISingleViewApplicationLifetime singleView => TopLevel.GetTopLevel(singleView.MainView)?.Clipboard,
            _ => null
        };
    }
}
