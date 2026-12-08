namespace SimpleSSH.Core.Abstractions;

public sealed record ConnectionExportPromptRequest(
    string ProfileName,
    bool HasSavedSshKey,
    string? SshKeyLabel,
    bool HasSavedPassword,
    bool HasSavedTotpKey);

public sealed record ConnectionExportChoice(
    bool IncludeSshKey,
    bool IncludePassword,
    bool IncludeTotpKey);

/// <summary>
/// Prompts the user for which saved secrets/keys to include when exporting a connection profile.
/// </summary>
public interface IConnectionExportPrompter
{
    Task<ConnectionExportChoice?> PromptExportOptionsAsync(
        ConnectionExportPromptRequest request,
        CancellationToken cancellationToken = default);
}
