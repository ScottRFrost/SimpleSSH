namespace SimpleSSH.Core.Abstractions;

public sealed record KeyExportChoice(bool ExportPrivateKey, string? ExportPassword);

/// <summary>
/// Prompts the user to choose whether to export an SSH public key or private key (with optional password).
/// </summary>
public interface IKeyExportPrompter
{
    Task<KeyExportChoice?> PromptExportOptionsAsync(string keyName, CancellationToken cancellationToken = default);
}
