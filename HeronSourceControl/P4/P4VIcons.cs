using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace HeronUAssetDiff;

internal static class P4VIcons
{
    private static readonly Lazy<Bitmap> Add = Load("file_add");
    private static readonly Lazy<Bitmap> Edit = Load("file_edit");
    private static readonly Lazy<Bitmap> Delete = Load("file_delete");
    private static readonly Lazy<Bitmap> Branch = Load("file_branch");
    private static readonly Lazy<Bitmap> Integrate = Load("file_integrate");
    private static readonly Lazy<Bitmap> Import = Load("file_import");
    private static readonly Lazy<Bitmap> File = Load("file");
    private static readonly Lazy<Bitmap> Pending = Load("pending_changelist");
    private static readonly Lazy<Bitmap> Submitted = Load("submitted_changelist");
    private static readonly Lazy<Bitmap> Shelf = Load("shelved");
    private static readonly Lazy<Bitmap> Folder = Load("folderdepot");
    private static readonly Lazy<Bitmap> FileDiff = Load("file_differs");

    internal static Bitmap FileDiffIcon => FileDiff.Value;
    internal static Bitmap PendingChangelistIcon => Pending.Value;
    internal static Bitmap SubmittedChangelistIcon => Submitted.Value;
    internal static Bitmap ShelfIcon => Shelf.Value;
    internal static Bitmap DepotFolderIcon => Folder.Value;

    internal static Bitmap ForAction(string? action, bool isAdded, bool isRemoved) =>
        action?.ToLowerInvariant() switch
        {
            "add" or "move/add" => Add.Value,
            "delete" or "move/delete" => Delete.Value,
            "branch" => Branch.Value,
            "integrate" => Integrate.Value,
            "import" => Import.Value,
            "edit" => Edit.Value,
            _ => isAdded ? Add.Value : isRemoved ? Delete.Value : File.Value,
        };

    private static Lazy<Bitmap> Load(string name) => new(() =>
    {
        using var stream = AssetLoader.Open(new Uri($"avares://{typeof(P4VIcons).Assembly.GetName().Name}/Assets/P4V/p4v_{name}.png"));
        return new Bitmap(stream);
    });
}
