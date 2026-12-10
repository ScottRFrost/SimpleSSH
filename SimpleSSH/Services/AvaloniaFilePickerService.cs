using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Platform.Storage;
using SimpleSSH.Core.Abstractions;

namespace SimpleSSH.Services;

/// <summary>
/// Avalonia StorageProvider-backed file and folder picker with Android content URI staging support.
/// </summary>
public sealed class AvaloniaFilePickerService : IFilePickerService
{
    private readonly IAppPathsProvider _pathsProvider;

    public AvaloniaFilePickerService(IAppPathsProvider pathsProvider)
    {
        _pathsProvider = pathsProvider;
    }

    public async Task<string?> PickFileAsync(
        string title,
        IReadOnlyList<FilePickerFilter>? filters = null,
        CancellationToken cancellationToken = default)
    {
        var storage = ResolveStorageProvider();
        if (storage is null || !storage.CanOpen)
        {
            return null;
        }

        var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = title,
            AllowMultiple = false,
            FileTypeFilter = BuildFilterList(filters)
        });

        if (files.Count == 0)
        {
            return null;
        }

        var file = files[0];
        var localPath = file.TryGetLocalPath();
        if (!string.IsNullOrWhiteSpace(localPath))
        {
            return localPath;
        }

        // Fallback for content:// URIs on Android: stage a local copy inside AppDataDirectory/imported
        var safeName = string.IsNullOrWhiteSpace(file.Name) ? $"file_{Guid.NewGuid():N}" : Path.GetFileName(file.Name);
        var importDir = Path.Combine(_pathsProvider.AppDataDirectory, "imported");
        Directory.CreateDirectory(importDir);
        var destPath = Path.Combine(importDir, safeName);

        await using var src = await file.OpenReadAsync();
        await using var dst = File.Create(destPath);
        await src.CopyToAsync(dst, cancellationToken);
        return destPath;
    }

    public async Task<string?> PickFolderAsync(string title, CancellationToken cancellationToken = default)
    {
        var storage = ResolveStorageProvider();
        if (storage is null || !storage.CanPickFolder)
        {
            return null;
        }

        var folders = await storage.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = title,
            AllowMultiple = false
        });

        if (folders.Count == 0)
        {
            return null;
        }

        return folders[0].TryGetLocalPath() ?? folders[0].Path.LocalPath;
    }

    public async Task<(string FileName, byte[] Content)?> PickAndReadFileAsync(
        string title,
        IReadOnlyList<FilePickerFilter>? filters = null,
        CancellationToken cancellationToken = default)
    {
        var storage = ResolveStorageProvider();
        if (storage is null || !storage.CanOpen)
        {
            return null;
        }

        var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = title,
            AllowMultiple = false,
            FileTypeFilter = BuildFilterList(filters)
        });

        if (files.Count == 0)
        {
            return null;
        }

        var file = files[0];
        await using var src = await file.OpenReadAsync();
        using var ms = new MemoryStream();
        await src.CopyToAsync(ms, cancellationToken);
        return (file.Name, ms.ToArray());
    }

    public async Task<string?> SaveTextFileAsync(
        string title,
        string suggestedFileName,
        string defaultExtension,
        string content,
        IReadOnlyList<FilePickerFilter>? filters = null,
        CancellationToken cancellationToken = default)
    {
        var storage = ResolveStorageProvider();
        if (storage is null || !storage.CanSave)
        {
            return null;
        }

        var file = await storage.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = title,
            SuggestedFileName = suggestedFileName,
            DefaultExtension = defaultExtension,
            FileTypeChoices = BuildFilterList(filters)
        });

        if (file is null)
        {
            return null;
        }

        await using var dst = await file.OpenWriteAsync();
        await using var writer = new StreamWriter(dst, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        await writer.WriteAsync(content.AsMemory(), cancellationToken);
        await writer.FlushAsync(cancellationToken);

        return file.TryGetLocalPath() ?? file.Name;
    }

    private static List<FilePickerFileType>? BuildFilterList(IReadOnlyList<FilePickerFilter>? filters)
    {
        if (filters is null || filters.Count == 0)
        {
            return null;
        }

        return filters.Select(f => new FilePickerFileType(f.Name)
        {
            Patterns = f.Patterns
        }).ToList();
    }

    private static IStorageProvider? ResolveStorageProvider()
    {
        var lifetime = Application.Current?.ApplicationLifetime;
        return lifetime switch
        {
            IClassicDesktopStyleApplicationLifetime desktop => desktop.MainWindow?.StorageProvider,
            ISingleViewApplicationLifetime singleView => TopLevel.GetTopLevel(singleView.MainView)?.StorageProvider,
            _ => null
        };
    }
}
