using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.VisualTree;
using HeronUAssetDiff.Core;

namespace HeronUAssetDiff;

public sealed class LocalThumbnail : Image
{
    private static readonly SemaphoreSlim Decoders = new(3);
    CancellationTokenSource? reading;
    Bitmap? owned;

    public LocalThumbnail()
    {
        AttachedToVisualTree += (_, _) => Refresh();
        DataContextChanged += (_, _) => Refresh();
        DetachedFromVisualTree += (_, _) => Release();
    }

    void Release()
    {
        reading?.Cancel();
        Source = null;
        owned?.Dispose();
        owned = null;
    }

    async void Refresh()
    {
        Release();
        if (!this.IsAttachedToVisualTree() || DataContext is not LocalFileRow row) return;
        Source = row.Icon;
        MaxWidth = MaxHeight = 32;
        if (!row.File.Exists || row.File.IsFolder || !P4ChangelistSource.HasPictureHistory(row.File.Path)) return;

        using var request = new CancellationTokenSource();
        reading = request;
        try
        {
            await Decoders.WaitAsync(request.Token);
            try
            {
                var thumbnail = await Task.Run(() =>
                {
                    if (P4ChangelistSource.IsUnrealPath(row.File.Path))
                        return AssetVisualSummary.DecodeThumbnail(AssetSnapshotReader.ReadThumbnail(row.File.Path, request.Token));
                    using var stream = File.Open(row.File.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    return Bitmap.DecodeToWidth(stream, 180);
                }, request.Token);
                if (thumbnail == null) return;
                if (request.IsCancellationRequested) { thumbnail.Dispose(); return; }
                MaxWidth = 156;
                MaxHeight = 120;
                Source = owned = thumbnail;
            }
            finally { Decoders.Release(); }
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            // A partially exported or unreadable image keeps its file icon.
        }
        finally { if (reading == request) reading = null; }
    }
}
