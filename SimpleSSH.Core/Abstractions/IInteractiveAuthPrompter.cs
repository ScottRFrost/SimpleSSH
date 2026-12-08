using SimpleSSH.Core.Models;

namespace SimpleSSH.Core.Abstractions;

/// <summary>
/// Displays interactive authentication prompts (passwords, keyboard-interactive, 2FA TOTP) when connecting headlessly.
/// </summary>
public interface IInteractiveAuthPrompter
{
    Task<string?> PromptAsync(AuthPromptRequest request, CancellationToken cancellationToken = default);
}
