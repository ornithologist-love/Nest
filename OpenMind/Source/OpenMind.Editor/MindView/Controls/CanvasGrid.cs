using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace OpenMind.MindView.Controls;

internal sealed class CanvasGrid : Control
{
    private IBrush? _foreground;

    internal IBrush? Foreground
    {
        set { _foreground = value; InvalidateVisual(); }
    }

    public override void Render(DrawingContext context)
    {
        if (_foreground is not ISolidColorBrush source) return;
        var brush = new SolidColorBrush(source.Color, 0.26);
        const int pitch = 22;
        for (var y = 11; y < Bounds.Height; y += pitch)
            for (var x = 11; x < Bounds.Width; x += pitch)
                context.DrawEllipse(brush, null, new Point(x, y), 0.72, 0.72);
    }
}
