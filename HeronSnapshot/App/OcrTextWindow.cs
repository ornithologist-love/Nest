using System;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Snap.Capture;
using Snap.Interop;

namespace Snap;

internal sealed class OcrTextWindow : Window
{
    internal OcrTextWindow(string recognized, CaptureRect workArea)
    {
        Title = Tr("ocr.title");
        Width = 540;
        Height = 340;
        MinWidth = 320;
        MinHeight = 230;
        WindowStartupLocation = WindowStartupLocation.Manual;

        ShowInTaskbar = false;
        Topmost = true;
        Background = CaptureUi.Surface;

        var root = new DockPanel { Margin = new Thickness(14) };
        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 10, 0, 0)
        };
        DockPanel.SetDock(row, Dock.Bottom);
        root.Children.Add(row);

        var selected = CaptureUi.TextButton(Tr("ocr.copySelected"), CaptureIconKind.Copy);
        var all = CaptureUi.TextButton(Tr("ocr.copyAll"), CaptureIconKind.Copy, tone: ButtonTone.Accent);
        CaptureUi.Highlight(all, true, primary: true, tone: ButtonTone.Accent);
        all.Margin = new Thickness(6, 0, 6, 0);
        var close = CaptureUi.TextButton(Tr("ocr.close"), CaptureIconKind.Close, tone: ButtonTone.Danger);
        row.Children.Add(selected);
        row.Children.Add(all);
        row.Children.Add(close);

        var text = new TextBox
        {
            Text = recognized,
            IsReadOnly = true,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            Background = Brushes.Transparent,
            Foreground = CaptureUi.Text,
            BorderThickness = new Thickness(0),
            SelectionBrush = CaptureUi.Accent,

            FontSize = 15,
            Padding = new Thickness(10)

        };
        AutomationProperties.SetName(text, Tr("ocr.result"));
        root.Children.Add(new Border
        {
            Background = CaptureUi.Field,
            BorderBrush = CaptureUi.PanelEdge,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(CaptureUi.Metrics.ControlRadius),
            Child = text
        });
        Content = root;

        selected.IsEnabled = false;
        text.PropertyChanged += (_, e) => { if (e.Property == TextBox.SelectionStartProperty || e.Property == TextBox.SelectionEndProperty) selected.IsEnabled = text.SelectionStart != text.SelectionEnd; };
        selected.Click += async (_, _) => await CopyAsync(text.SelectedText);
        all.Click += async (_, _) => await CopyAsync(text.Text);
        close.Click += (_, _) => Close();
        AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key != Key.Escape) return;
            e.Handled = true;
            Close();
        }, RoutingStrategies.Tunnel);
        Opened += (_, _) =>
        {

            int width = Math.Min(workArea.Width, (int)Math.Round(Width * RenderScaling));
            int height = Math.Min(workArea.Height, (int)Math.Round(Height * RenderScaling));
            NativeMethods.SetWindowPos((TryGetPlatformHandle()?.Handle ?? 0), 0,
                workArea.X + (workArea.Width - width) / 2, workArea.Y + (workArea.Height - height) / 2,
                width, height, 0x0004);
            text.Focus();
        };

        async System.Threading.Tasks.Task CopyAsync(string? value)
        {
            if (!await Output.CopyTextAsync(value ?? "") && IsVisible)
                CaptureDialog.Show(Tr("ocr.clipboardBusy"), Title ?? Tr("ocr.title"), this);
        }
    }
}
