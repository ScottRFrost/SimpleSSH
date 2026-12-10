namespace SimpleSSH.Core.Models;

/// <summary>
/// Parameters describing an interactive prompt shown during SSH auth, vault unlock, or SFTP folder/rename actions.
/// </summary>
public sealed record AuthPromptRequest(
    string Title,
    string Endpoint,
    string? Instruction,
    string PromptText,
    bool IsSecret,
    bool IsTotp,
    string? InitialValue = null,
    string? SubmitButtonText = null);
