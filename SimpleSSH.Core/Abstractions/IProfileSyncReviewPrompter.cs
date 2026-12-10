using SimpleSSH.Core.Models;

namespace SimpleSSH.Core.Abstractions;

/// <summary>
/// Prompts the user to review and confirm pending profile modifications, conflicts, or deletions during SFTP sync.
/// </summary>
public interface IProfileSyncReviewPrompter
{
    Task<ProfileSyncReviewResponse?> ReviewChangesAsync(
        ProfileSyncReviewRequest request,
        CancellationToken cancellationToken = default);
}
