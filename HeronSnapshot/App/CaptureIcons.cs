using Avalonia;
using Avalonia.Controls;

using Avalonia.Media;
using Avalonia.Controls.Shapes;

namespace Snap;

internal enum CaptureIconKind
{
    Photo,
    Video,
    Screen,
    WindowList,
    Rectangle,
    Ellipse,
    Arrow,
    Freehand,
    Text,
    Mosaic,
    TextureFine,
    TextureCoarse,
    TextureGrain,
    Undo,
    Ocr,
    Pointer,
    Pin,
    Save,
    Close,
    Copy,
    Check,
    RecordStart,
    Play,
    Pause,
    Stop,
    Search,
    Folder,
    Timer
}

internal static class CaptureIcons
{
    private const double StrokeWidth = 1.75;

    internal static Control Create(CaptureIconKind kind, double size = 16)
    {
        var canvas = new Canvas { Width = 20, Height = 20, IsHitTestVisible = false };
        switch (kind)
        {
            case CaptureIconKind.Photo:
                AddStrokePath(canvas, "M 2.3,7 A 1.5,1.5 0 0 1 3.8,5.5 H 6.5 L 7.8,3.6 H 12.2 L 13.5,5.5 H 16.2 A 1.5,1.5 0 0 1 17.7,7 V 15 A 1.5,1.5 0 0 1 16.2,16.5 H 3.8 A 1.5,1.5 0 0 1 2.3,15 Z");
                AddStrokeEllipse(canvas, 7.1, 8.1, 5.8, 5.8);
                break;

            case CaptureIconKind.Video:
                AddStrokeRect(canvas, 2.2, 5.2, 11, 9.6, 1.8);
                AddStrokePath(canvas, "M 13.2,8.4 L 17.3,6.0 A 0.55,0.55 0 0 1 18.1,6.5 V 13.5 A 0.55,0.55 0 0 1 17.3,14.0 L 13.2,11.6");
                break;

            case CaptureIconKind.Screen:
                AddStrokeRect(canvas, 2.3, 3.6, 15.4, 10.4, 1.6);
                AddStrokePath(canvas, "M 10,14 V 16.7 M 6.2,16.7 H 13.8");
                break;

            case CaptureIconKind.WindowList:
                AddStrokePath(canvas, "M 6.5,6.2 V 4.7 A 1.3,1.3 0 0 1 7.8,3.4 H 16.3 A 1.3,1.3 0 0 1 17.6,4.7 V 11.7 A 1.3,1.3 0 0 1 16.3,13 H 14.3");
                AddStrokeRect(canvas, 2.4, 6.4, 11.8, 10.1, 1.3);
                AddStrokePath(canvas, "M 2.4,9.5 H 14.2", 1.5);
                break;

            case CaptureIconKind.Rectangle:
                AddStrokeRect(canvas, 2.5, 4.0, 15, 12, 1.6);
                break;

            case CaptureIconKind.Ellipse:
                AddStrokeEllipse(canvas, 2.5, 4.0, 15, 12);
                break;

            case CaptureIconKind.Arrow:
                AddStrokePath(canvas, "M 3.8,16.2 L 16.2,3.8 M 8.6,3.8 H 16.2 V 11.4", 1.85);
                break;

            case CaptureIconKind.Freehand:
                AddStrokePath(canvas, "M 13.3,3.2 A 1.45,1.45 0 0 1 15.4,3.2 L 16.8,4.6 A 1.45,1.45 0 0 1 16.8,6.7 L 7.0,16.5 L 3.0,17.0 L 3.5,13.0 Z", 1.65);
                AddStrokePath(canvas, "M 11.4,5.1 L 14.9,8.6", 1.55);
                break;

            case CaptureIconKind.Text:
                AddStrokePath(canvas, "M 4.2,6.2 V 4.2 H 15.8 V 6.2 M 10,4.2 V 16.2 M 7.2,16.2 H 12.8", 1.85);
                break;

            case CaptureIconKind.Mosaic:
                AddStrokeRect(canvas, 3.2, 3.2, 13.6, 13.6, 1.3, 1.55);
                AddFillRect(canvas, 3.6, 3.6, 6.4, 6.4, 0.3);
                AddFillRect(canvas, 10, 10, 6.4, 6.4, 0.3);
                break;

            case CaptureIconKind.TextureFine:
                AddStrokeRect(canvas, 3.0, 3.0, 14, 14, 1.4, 1.45);
                AddFillRect(canvas, 5.4, 5.4, 2.2, 2.2, 0.4);
                AddFillRect(canvas, 8.9, 5.4, 2.2, 2.2, 0.4);
                AddFillRect(canvas, 12.4, 5.4, 2.2, 2.2, 0.4);
                AddFillRect(canvas, 5.4, 8.9, 2.2, 2.2, 0.4);
                AddFillRect(canvas, 8.9, 8.9, 2.2, 2.2, 0.4);
                AddFillRect(canvas, 12.4, 8.9, 2.2, 2.2, 0.4);
                AddFillRect(canvas, 5.4, 12.4, 2.2, 2.2, 0.4);
                AddFillRect(canvas, 8.9, 12.4, 2.2, 2.2, 0.4);
                AddFillRect(canvas, 12.4, 12.4, 2.2, 2.2, 0.4);
                break;

            case CaptureIconKind.TextureCoarse:
                AddStrokeRect(canvas, 3.0, 3.0, 14, 14, 1.4, 1.55);
                AddStrokePath(canvas, "M 10,3.0 V 17.0 M 3.0,10 H 17.0", 1.45);
                break;

            case CaptureIconKind.TextureGrain:
                AddStrokeRect(canvas, 3.0, 3.0, 14, 14, 1.4, 1.5);
                AddFillEllipse(canvas, 5.4, 5.5, 2.2, 2.2);
                AddFillEllipse(canvas, 12.2, 6.0, 2.2, 2.2);
                AddFillEllipse(canvas, 8.9, 9.0, 2.3, 2.3);
                AddFillEllipse(canvas, 5.6, 12.2, 2.2, 2.2);
                AddFillEllipse(canvas, 12.3, 12.1, 2.2, 2.2);
                break;

            case CaptureIconKind.Undo:
                AddStrokePath(canvas, "M 7.6,4.8 L 3.4,9.0 L 7.6,13.2 M 3.8,9.0 H 12.4 A 3.9,3.9 0 0 1 12.4,16.8 H 9.2", 1.8);
                break;

            case CaptureIconKind.Ocr:
                AddStrokePath(canvas, "M 3.0,7.2 V 4.5 A 1.3,1.3 0 0 1 4.3,3.2 H 7.2 M 12.8,3.2 H 15.7 A 1.3,1.3 0 0 1 17.0,4.5 V 7.2 M 3.0,12.8 V 15.5 A 1.3,1.3 0 0 0 4.3,16.8 H 7.2 M 12.8,16.8 H 15.7 A 1.3,1.3 0 0 0 17.0,15.5 V 12.8", 1.65);
                AddStrokePath(canvas, "M 6.6,7.8 H 13.4 M 6.6,10.5 H 13.4 M 6.6,13.2 H 10.6", 1.6);
                break;

            case CaptureIconKind.Pointer:
                AddStrokePath(canvas, "M 5.2,3.0 L 5.2,15.4 L 8.6,12.3 L 11.2,17.0 L 13.4,15.9 L 10.8,11.2 L 15.2,11.0 Z", 1.6);
                break;

            case CaptureIconKind.Pin:
                AddStrokePath(canvas, "M 11.2,3.2 L 16.8,8.8 M 12.3,4.3 L 8.6,8.1 C 7.0,8.0 5.4,8.7 4.5,10.0 L 10.0,15.5 C 11.3,14.6 12.0,13.0 11.9,11.4 L 15.7,7.7 M 7.2,12.8 L 3.2,16.8", 1.65);
                break;

            case CaptureIconKind.Save:
                AddStrokePath(canvas, "M 4.4,3.2 H 13.6 L 16.8,6.4 V 15.6 A 1.1,1.1 0 0 1 15.7,16.7 H 4.4 A 1.1,1.1 0 0 1 3.3,15.6 V 4.3 A 1.1,1.1 0 0 1 4.4,3.2 Z", 1.65);
                AddStrokePath(canvas, "M 6.7,3.2 V 7.5 H 12.5 V 3.2 M 6.1,16.7 V 11.5 H 13.9 V 16.7", 1.55);
                break;

            case CaptureIconKind.Close:
                AddStrokePath(canvas, "M 5.0,5.0 L 15.0,15.0 M 15.0,5.0 L 5.0,15.0", 1.9);
                break;

            case CaptureIconKind.Copy:
                AddStrokePath(canvas, "M 7.5,6.0 V 4.3 A 1.2,1.2 0 0 1 8.7,3.1 H 15.5 A 1.2,1.2 0 0 1 16.7,4.3 V 12.3 A 1.2,1.2 0 0 1 15.5,13.5 H 13.5", 1.75);
                AddStrokeRect(canvas, 3.3, 6.4, 9.8, 10.5, 1.3, 1.75);
                break;

            case CaptureIconKind.Check:
                AddStrokePath(canvas, "M 4.0,10.5 L 8.2,14.7 L 16.2,5.5", 2.2);
                break;

            case CaptureIconKind.RecordStart:
                AddStrokeEllipse(canvas, 3.0, 3.0, 14, 14, 1.8);
                AddFillEllipse(canvas, 6.7, 6.7, 6.6, 6.6);
                break;

            case CaptureIconKind.Play:
                AddFillPath(canvas, "M 6.5,4.5 L 15.8,10 L 6.5,15.5 Z");
                break;

            case CaptureIconKind.Pause:
                AddStrokePath(canvas, "M 6.8,4.8 V 15.2 M 13.2,4.8 V 15.2", 2.4);
                break;

            case CaptureIconKind.Stop:
                AddFillRect(canvas, 5.5, 5.5, 9, 9, 1.6);
                break;

            case CaptureIconKind.Search:
                AddStrokeEllipse(canvas, 3.5, 3.5, 9.8, 9.8, 1.65);
                AddStrokePath(canvas, "M 12,12 L 16.5,16.5", 1.75);
                break;

            case CaptureIconKind.Folder:
                AddStrokePath(canvas, "M 3,5.5 A 1.2,1.2 0 0 1 4.2,4.3 H 8 L 9.6,6 H 15.8 A 1.2,1.2 0 0 1 17,7.2 V 14.8 A 1.2,1.2 0 0 1 15.8,16 H 4.2 A 1.2,1.2 0 0 1 3,14.8 Z", 1.6);
                break;

            case CaptureIconKind.Timer:
                AddStrokeEllipse(canvas, 3.8, 5.2, 12.4, 12.4, 1.65);
                AddStrokePath(canvas, "M 7.8,2.6 H 12.2 M 10,2.6 V 5.2 M 10,11.4 L 13.0,8.6", 1.65);
                break;
        }

        return new Viewbox
        {
            Width = size,
            Height = size,
            Stretch = Stretch.Uniform,
            Child = canvas,
            IsHitTestVisible = false
        };
    }

    internal static Control ColorSwatch(IBrush ink, double size = 13, bool selected = false)
    {
        var grid = new Grid { Width = size + 4, Height = size + 4, IsHitTestVisible = false };
        var ring = new Ellipse
        {
            Width = size + 4,
            Height = size + 4,
            Stroke = selected ? CaptureUi.Text : CaptureUi.Edge,
            StrokeThickness = selected ? 1.8 : 1.0,
            Fill = Brushes.Transparent
        };
        var dot = new Ellipse
        {
            Width = size - 1,
            Height = size - 1,
            Fill = ink,
            Stroke = ink == Brushes.Black ? CaptureUi.Edge : ink == Brushes.White ? CaptureUi.Surface : null,
            StrokeThickness = ink == Brushes.Black || ink == Brushes.White ? 1 : 0
        };
        grid.Children.Add(ring);
        grid.Children.Add(dot);
        return grid;
    }

    private static void AddStrokePath(Canvas canvas, string data, double thickness = StrokeWidth)
    {
        var path = new Path
        {
            Data = Geometry.Parse(data),
            StrokeThickness = thickness,
            StrokeLineCap = PenLineCap.Round
        };
        path.Stroke = CaptureUi.Text;
        canvas.Children.Add(path);
    }

    private static void AddFillPath(Canvas canvas, string data)
    {
        var path = new Path { Data = Geometry.Parse(data) };
        path.Fill = CaptureUi.Text;
        canvas.Children.Add(path);
    }

    private static void AddStrokeRect(Canvas canvas, double left, double top, double width, double height, double radius = 0, double thickness = StrokeWidth)
    {
        var rect = new Rectangle
        {
            Width = width,
            Height = height,
            RadiusX = radius,
            RadiusY = radius,
            StrokeThickness = thickness
        };
        rect.Stroke = CaptureUi.Text;
        Canvas.SetLeft(rect, left);
        Canvas.SetTop(rect, top);
        canvas.Children.Add(rect);
    }

    private static void AddFillRect(Canvas canvas, double left, double top, double width, double height, double radius = 0)
    {
        var rect = new Rectangle
        {
            Width = width,
            Height = height,
            RadiusX = radius,
            RadiusY = radius
        };
        rect.Fill = CaptureUi.Text;
        Canvas.SetLeft(rect, left);
        Canvas.SetTop(rect, top);
        canvas.Children.Add(rect);
    }

    private static void AddStrokeEllipse(Canvas canvas, double left, double top, double width, double height, double thickness = StrokeWidth)
    {
        var ellipse = new Ellipse
        {
            Width = width,
            Height = height,
            StrokeThickness = thickness
        };
        ellipse.Stroke = CaptureUi.Text;
        Canvas.SetLeft(ellipse, left);
        Canvas.SetTop(ellipse, top);
        canvas.Children.Add(ellipse);
    }

    private static void AddFillEllipse(Canvas canvas, double left, double top, double width, double height)
    {
        var ellipse = new Ellipse { Width = width, Height = height };
        ellipse.Fill = CaptureUi.Text;
        Canvas.SetLeft(ellipse, left);
        Canvas.SetTop(ellipse, top);
        canvas.Children.Add(ellipse);
    }
}
