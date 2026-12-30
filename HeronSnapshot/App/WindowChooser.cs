using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Snap.Capture;

namespace Snap;

internal sealed class WindowChooser : Border, IDisposable
{
    private static readonly SemaphoreSlim PreviewWorker = new(1, 1);
    private readonly CancellationTokenSource pending = new();
    private readonly Dictionary<nint, Task<Bitmap?>> previews = [];
    private readonly IReadOnlyList<WindowInfo> windows;
    private readonly TextBox filter;
    private readonly ListBox list;

    internal event EventHandler<WindowInfo>? Picked;

    internal WindowChooser(IReadOnlyList<WindowInfo> windows)
    {
        this.windows = windows;
        Background = CaptureUi.PanelSurface;
        BorderBrush = CaptureUi.PanelEdge;
        BorderThickness = new Thickness(1);
        CornerRadius = new CornerRadius(CaptureUi.Metrics.PanelRadius);
        Padding = new Thickness(8);
        BoxShadow = CaptureUi.PanelShadow();
        var root = new DockPanel();
        filter = new TextBox { PlaceholderText = Tr("overlay.searchWindows"), Margin = new Thickness(0, 0, 0, 8) };
        AutomationProperties.SetName(filter, Tr("overlay.searchWindowsAutomation"));
        DockPanel.SetDock(filter, Dock.Top);
        root.Children.Add(filter);
        list = new ListBox
        {
            Background = Brushes.Transparent,
            ItemTemplate = new FuncDataTemplate<WindowInfo>((window, _) => BuildRow(window!), true),
            ItemsSource = windows
        };
        root.Children.Add(list);
        Child = root;
        filter.TextChanged += (_, _) => Filter();
        filter.KeyDown += OnKey;
        list.KeyDown += OnKey;
        list.DoubleTapped += (_, _) => PickSelected();
        if (windows.Count > 0) list.SelectedIndex = 0;
    }

    internal void FocusFilter() => filter.Focus();

    private void Filter()
    {
        var text = filter.Text?.Trim() ?? "";
        list.ItemsSource = windows.Where(window => window.Title.Contains(text, StringComparison.CurrentCultureIgnoreCase)).ToArray();
        if (list.ItemCount > 0) list.SelectedIndex = 0;
    }

    private void OnKey(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { e.Handled = true; PickSelected(); }
        else if (e.Key == Key.Down && sender == filter)
        {
            list.Focus();
            e.Handled = true;
        }
    }

    private void PickSelected()
    {
        if (list.SelectedItem is WindowInfo target) Picked?.Invoke(this, target);
    }

    private Control BuildRow(WindowInfo window)
    {
        var row = new DockPanel { Margin = new Thickness(3) };
        var image = new Image { Width = 110, Height = 62, Margin = new Thickness(0, 0, 10, 0) };
        DockPanel.SetDock(image, Dock.Left);
        row.Children.Add(image);
        row.Children.Add(new TextBlock
        {
            Text = window.Title, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center
        });
        image.AttachedToVisualTree += async (_, _) =>
        {
            if (pending.IsCancellationRequested) return;
            if (!previews.TryGetValue(window.Handle, out var preview))
            {
                preview = CapturePreviewAsync(window, pending.Token);
                previews.Add(window.Handle, preview);
            }

            try { if (await preview is { } bitmap && !pending.IsCancellationRequested) image.Source = bitmap; }
            catch (OperationCanceledException) { }
        };
        return row;
    }

    private static async Task<Bitmap?> CapturePreviewAsync(WindowInfo window, CancellationToken token)
    {
        await PreviewWorker.WaitAsync(token);
        try
        {
            return await Task.Run(() =>
            {
                if (!DesktopCapture.TryCaptureWindow(window, out var image)) return null;
                double scale = Math.Min(1, Math.Min(240.0 / image.PixelSize.Width, 136.0 / image.PixelSize.Height));
                if (scale == 1) return image;
                using (image)
                    return image.CreateScaledBitmap(new PixelSize(Math.Max(1, (int)(image.PixelSize.Width * scale)),
                        Math.Max(1, (int)(image.PixelSize.Height * scale))), BitmapInterpolationMode.MediumQuality);
            }, token);
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { return null; }
        finally { PreviewWorker.Release(); }
    }

    public void Dispose()
    {
        pending.Cancel();
        foreach (var preview in previews.Values)
            _ = preview.ContinueWith(task => { if (task.IsCompletedSuccessfully) task.Result?.Dispose(); }, TaskScheduler.Default);
        pending.Dispose();
    }
}
