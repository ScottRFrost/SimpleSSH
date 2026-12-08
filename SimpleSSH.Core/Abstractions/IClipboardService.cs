namespace SimpleSSH.Core.Abstractions;

/// <summary>
/// Platform-agnostic system clipboard abstraction.
/// </summary>
public interface IClipboardService
{
    Task<string?> GetTextAsync();

    Task SetTextAsync(string text);
}
