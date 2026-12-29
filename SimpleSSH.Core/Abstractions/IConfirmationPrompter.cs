namespace SimpleSSH.Core.Abstractions;

/// <summary>
/// Prompts the user to confirm or cancel a potentially destructive action.
/// </summary>
public interface IConfirmationPrompter
{
    Task<bool> ConfirmAsync(
        string title,
        string message,
        string confirmButtonText = "Confirm",
        bool isDestructive = false,
        string cancelButtonText = "Cancel");
}
