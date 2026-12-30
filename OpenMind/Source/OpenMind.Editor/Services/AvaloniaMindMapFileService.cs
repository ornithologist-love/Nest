using System.Text;
using System.Globalization;
using global::Avalonia.Controls;
using global::Avalonia.Platform.Storage;
using OpenMind.MindView;
using OpenMind.Views;

namespace OpenMind.Services;

public sealed class AvaloniaMindMapFileService(Control anchor) : IMindMapFileService
{

    private static readonly UTF8Encoding Utf8NoBom = new(false);
    private Window Owner => TopLevel.GetTopLevel(anchor) as Window ?? throw new InvalidOperationException(Tr("error.noHostWindow"));

    internal string? LastOpenDirectory { get; set; }

    public async Task<IReadOnlyList<string>> PickDocumentPathsAsync(bool import)
    {
        var storage = Owner.StorageProvider;
        using var start = LastOpenDirectory is { } folder && Directory.Exists(folder)
            ? await storage.TryGetFolderFromPathAsync(folder) : null;
        var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = import ? Tr("files.import") : Tr("files.open"),
            SuggestedStartLocation = start,
            AllowMultiple = true,
            FileTypeFilter = GetImportFileTypes()
        });
        var paths = new List<string>(files.Count);
        foreach (var file in files)
        {
            using (file) paths.Add(GetLocalPath(file));
        }
        return paths;
    }

    public async Task<string?> OpenTextAsync(
        MindMapFileFormat format,
        CancellationToken cancellationToken = default)
    {
        var file = await OpenFileAsync(format);
        if (file is null)
        {
            return null;
        }

        await using var stream = await file.OpenReadAsync();
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return await reader.ReadToEndAsync(cancellationToken);
    }

    public async Task<byte[]?> OpenBinaryAsync(
        MindMapFileFormat format,
        CancellationToken cancellationToken = default)
    {
        var file = await OpenFileAsync(format);
        if (file is null)
        {
            return null;
        }

        await using var stream = await file.OpenReadAsync();
        using var memory = new MemoryStream();
        await stream.CopyToAsync(memory, cancellationToken);
        return memory.ToArray();
    }

    public async Task<string?> PickFolderAsync(CancellationToken cancellationToken = default)
    {
        var folders = await Owner.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = Tr("files.openFolder"),
            AllowMultiple = false
        });

        return folders.Count == 0 ? null : GetLocalPath(folders[0]);
    }

    public async Task<MindMapFileSaveTarget?> PickSaveTargetAsync(
        MindMapFileFormat suggestedFormat,
        string suggestedFileName,
        CancellationToken cancellationToken = default)
    {
        const MindMapFileFormat format = MindMapFileFormat.OpenMind;
        var fileType = GetFileType(format);
        using var file = await Owner.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = Tr("files.saveAsOpenMind"),
            DefaultExtension = "omind",
            FileTypeChoices = [fileType],
            SuggestedFileType = fileType,
            SuggestedFileName = suggestedFileName,
            ShowOverwritePrompt = true
        });
        if (file is null) return null;
        var path = GetLocalPath(file);
        if (!MindMapFileFormatRegistry.IsNativeDocument(path))
        {
            path += ".omind";
            if (File.Exists(path)) throw new IOException(Tr("error.sameName"));
        }
        return new MindMapFileSaveTarget(path, format);
    }

    public async Task SaveTextAsync(
        MindMapFileFormat format,
        string content,
        CancellationToken cancellationToken = default)
    {
        var file = await SaveFileAsync(format);
        if (file is null)
        {
            return;
        }

        using (file)
        {
            var path = GetLocalPath(file);
            ValidateExportPath(path);
            await Task.Run(() => DocumentFileStore.Save(path, DocumentFileStore.GetVersion(path),
                stream => stream.Write(Utf8NoBom.GetBytes(content))), cancellationToken);
        }
    }

    public async Task SaveBinaryAsync(
        MindMapFileFormat format,
        byte[] content,
        CancellationToken cancellationToken = default)
    {
        var file = await SaveFileAsync(format);
        if (file is null)
        {
            return;
        }

        using (file)
        {
            var path = GetLocalPath(file);
            ValidateExportPath(path);
            await Task.Run(() => DocumentFileStore.Save(path, DocumentFileStore.GetVersion(path),
                stream => stream.Write(content)), cancellationToken);
        }
    }

    public async Task<MindMapSaveChangesDecision> ConfirmSaveChangesAsync(
        string documentName,
        CancellationToken cancellationToken = default)
    {
        var dialog = new SaveChangesWindow(documentName);
        return await dialog.ShowDialog<MindMapSaveChangesDecision>(Owner);
    }

    private async Task<IStorageFile?> OpenFileAsync(MindMapFileFormat format)
    {
        var fileType = GetFileType(format);
        var files = await Owner.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = string.Format(L10n.Catalog.FormatCulture, Tr("files.importFormat"), MindMapFileFormatRegistry.GetDisplayName(format)),
            AllowMultiple = false,
            FileTypeFilter = [fileType],
            SuggestedFileType = fileType
        });

        return files.Count == 0 ? null : files[0];
    }

    private async Task<IStorageFile?> SaveFileAsync(MindMapFileFormat format)
    {
        var fileType = GetFileType(format);
        return await Owner.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = string.Format(L10n.Catalog.FormatCulture, Tr("files.exportFormat"), MindMapFileFormatRegistry.GetDisplayName(format)),
            DefaultExtension = MindMapFileFormatRegistry.GetDefaultExtension(format),
            FileTypeChoices = [fileType],
            SuggestedFileType = fileType,
            SuggestedFileName = Tr("defaults.untitledFile", MindMapFileFormatRegistry.GetDefaultExtension(format)),
            ShowOverwritePrompt = true
        });
    }

    private static FilePickerFileType GetFileType(MindMapFileFormat format)
    {
        var descriptor = MindMapFileFormatRegistry.GetDescriptor(format);
        var fileType = new FilePickerFileType(descriptor.DisplayName)
        {
            Patterns = descriptor.Patterns
        };
        if (descriptor.MimeTypes.Count > 0)
        {
            fileType.MimeTypes = descriptor.MimeTypes;
        }

        return fileType;
    }

    private static IReadOnlyList<FilePickerFileType> GetImportFileTypes()
    {
        return
        [
            new FilePickerFileType(Tr("files.allSupported"))
            {
                Patterns = MindMapFileFormatRegistry.ReadablePatterns,
                MimeTypes = MindMapFileFormatRegistry.ReadableMimeTypes
            },
            ..MindMapFileFormatRegistry.ReadableFormats.Select(descriptor => GetFileType(descriptor.Format))
        ];
    }

    private void ValidateExportPath(string path)
    {
        if (MindMapFileFormatRegistry.IsNativeDocument(path))
            throw new IOException(Tr("error.exportNative"));
        if (anchor.DataContext is OpenMind.ViewModels.MainWindowViewModel model && model.DocumentTabs.Any(tab =>
                string.Equals(tab.FilePath, Path.GetFullPath(path), OperatingSystem.IsWindows()
                    ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)))
            throw new IOException(Tr("error.exportOpen"));
    }

    private static string GetLocalPath(IStorageItem item)
    {
        return item.Path.LocalPath;
    }
}
