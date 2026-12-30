using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using ShapePath = Avalonia.Controls.Shapes.Path;

namespace OpenMind.MindView.Controls;

public partial class MindMapEditor
{
    private Control ArrangementPicker(Flyout menu)
    {
        var grid = new UniformGrid { Columns = 3, Width = 318 };
        string[] names = [Tr("map.arrange.right"), Tr("map.arrange.left"), Tr("map.arrange.bothSides"), Tr("map.arrange.down"), Tr("map.arrange.up"), Tr("map.arrange.bothVertical")];
        foreach (var template in Enum.GetValues<MapArrangement>())
        {
            var name = names[(int)template];
            var active = template == Design.Arrangement;
            var caption = Label(name, 12);
            caption.HorizontalAlignment = HorizontalAlignment.Center;
            var content = new StackPanel { Spacing = 5, VerticalAlignment = VerticalAlignment.Center };
            content.Children.Add(ArrangementSample(template, compact: false));
            content.Children.Add(caption);
            var card = new Grid
            {
                Children =
                {
                    new Border
                    {
                        Child = content, CornerRadius = new CornerRadius(6),
                        BorderThickness = new Thickness(1.5),
                        BorderBrush = active ? GetSelectionBrush() : Brushes.Transparent,
                        Background = active ? GetResourceBrush("BgSelectedBrush") : Brushes.Transparent
                    }
                }
            };
            var button = Choice(menu, name, card, active, () =>
            {
                Commands.SetArrangement(template);
                FrameMap();
            });
            button.Margin = new Thickness(2);
            button.Padding = new Thickness(0);
            button.Height = 86;
            button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            button.VerticalContentAlignment = VerticalAlignment.Stretch;
            grid.Children.Add(button);
        }
        return grid;
    }

    private Canvas ArrangementSample(MapArrangement template, bool compact, MapPalette? previewPalette = null, BranchLine? previewLine = null)
    {
        var palette = previewPalette ?? Design.Palette;
        var line = previewLine ?? Design.Line;
        var primary = template.Primary();
        var vertical = primary.IsVertical();
        var split = template.IsSplit();
        var canvas = new Canvas
        {
            Width = compact ? 20 : 82, Height = compact ? 16 : 46,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false
        };
        var mid = new Point(canvas.Width / 2, canvas.Height / 2);
        var reach = vertical ? mid.Y - (compact ? 2 : 5) : mid.X - (compact ? 2.5 : 9);
        var origin = split ? mid : mid - primary.Unit() * reach;
        var cross = vertical ? new Vector(1, 0) : new Vector(0, 1);
        var step = vertical ? (compact ? 6 : 29) : (compact ? 5 : 17);
        var count = split ? 2 : 3;

        void Topic(Point position, IBrush brush, bool center = false)
        {
            var w = compact ? (center ? 5 : 3.5) : (center ? 17 : 12);
            var h = compact ? (center ? 4 : 3) : (center ? 10 : 6);
            var node = new Border { Background = brush, CornerRadius = new CornerRadius(compact ? 1 : 2) };
            PlaceRectangle(node, new Rect(position.X - w / 2, position.Y - h / 2, w, h));
            canvas.Children.Add(node);
        }

        void Line(Point from, Point to, IBrush brush)
        {
            canvas.Children.Add(new ShapePath
            {
                Data = BranchGeometry.Create(from, to, line, vertical),
                Stroke = brush, StrokeThickness = compact ? 1.05 : 1.45,
                StrokeDashArray = line == BranchLine.Dashed && !compact ? new global::Avalonia.Collections.AvaloniaList<double> { 2.5, 1.5 } : null,
                StrokeLineCap = PenLineCap.Round, StrokeJoin = PenLineJoin.Round
            });
        }

        for (var side = 0; side < (split ? 2 : 1); side++)
        {
            var forward = (side == 0 ? primary : primary.Opposite()).Unit();
            for (var i = 0; i < count; i++)
            {
                var tip = origin + forward * (split ? reach : 2 * reach)
                    + cross * (step * (split ? i * 1.6 - 0.8 : i - 1));
                var brush = compact ? GetSecondaryTextBrush() : PaletteColors.Branch(palette, 1 + (split ? i * 2 + side : i)).Line;
                if (!compact && !split)
                {
                    var branch = tip - forward * (reach * 0.95);
                    Line(origin, branch, brush);
                    Line(branch, tip, brush);
                    Topic(branch, brush);
                }
                else Line(origin, tip, brush);
                Topic(tip, brush);
            }
        }
        Topic(origin, compact ? GetSecondaryTextBrush() : PaletteColors.Center(palette).Solid, true);
        return canvas;
    }
}
