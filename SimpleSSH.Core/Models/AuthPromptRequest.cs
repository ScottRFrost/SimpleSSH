namespace SimpleSSH.Core.Models;

public sealed record AuthPromptRequest(
    string Title,
    string Endpoint,
    string? Instruction,
    string PromptText,
    bool IsSecret,
    bool IsTotp,
    string? InitialValue = null,
    string? SubmitButtonText = null);
