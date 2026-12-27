using System.Collections.Generic;
using Avalonia;
using Avalonia.Media.Imaging;

namespace Snap;

internal sealed record PinDocument(Bitmap Source, IReadOnlyList<CaptureMark> Marks)
{
    internal Bitmap Render()
    {
        if (Marks.Count == 0) return Source;
        var bounds = new Rect(Source.Size);
        var result = new RenderTargetBitmap(Source.PixelSize, new Vector(96, 96));
        using var dc = result.CreateDrawingContext();
        dc.DrawImage(Source, bounds);
        foreach (var mark in Marks) mark.Paint(dc, point => point, 1, 1, Source, bounds, bounds);
        return result;
    }
}