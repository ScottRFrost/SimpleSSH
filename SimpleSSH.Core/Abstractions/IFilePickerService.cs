namespace SimpleSSH.Core.Abstractions;

public sealed record FilePickerFilter(string Name, IReadOnlyList<string> Patterns);

/// <summary>
/// Platform-agnostic file and folder picker abstraction.
/// </summary>
public interface IFilePickerService
{
    Task<string?> PickFileAsync(
        string title,
        IReadOnlyList<FilePickerFilter>? filters = null,
        CancellationToken cancellationToken = default);

    Task<string?> PickFolderAsync(
        string title,
        CancellationToken cancellationToken = default);

    Task<(string FileName, byte[] Content)?> PickAndReadFileAsync(
        string title,
        IReadOnlyList<FilePickerFilter>? filters = null,
        CancellationToken cancellationToken = default);

    Task<string?> SaveTextFileAsync(
        string title,
        string suggestedFileName,
        string defaultExtension,
        string content,
        IReadOnlyList<FilePickerFilter>? filters = null,
        CancellationToken cancellationToken = default);
}
