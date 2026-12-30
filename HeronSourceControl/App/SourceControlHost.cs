using Avalonia.Controls.Presenters;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml.MarkupExtensions;
using GitDeck.Desktop;

namespace HeronSourceControl;

/// <summary>Public host entry point for embedding HeronSourceControl's real UI controls inside another Heron desktop host.</summary>
public static class SourceControlHost
{
    private static bool _initialized;

    public static void EnsureInitialized()
    {
        if (_initialized) return;
        _initialized = true;
        if (Application.Current is GitDeck.Desktop.App) return;

        L10n.Initialize();
        if (Application.Current is { } app)
        {
            app.Resources.TryAdd("DeckFont", 13.0);
            app.Resources.TryAdd("DeckSmallFont", 12.0);
            app.Resources.TryAdd("DeckCaptionFont", 11.0);
            app.ActualThemeVariantChanged += (_, _) => UI.Recolor();
            UI.Recolor();
        }
    }

    /// <summary>Creates HeronSourceControl's native side-by-side / unified DiffView control.</summary>
    public static Control CreateTextDiffView(string path, string beforeTitle, string afterTitle,
        string original, string current, Func<Task<string>>? copyPath = null)
    {
        EnsureInitialized();
        var diff = new DiffView(path, beforeTitle, afterTitle, original, current, null, null, null, copyPath: copyPath);
        if (Application.Current is not GitDeck.Desktop.App) AttachEmbeddedStyles(diff);

        var started = false;
        diff.AttachedToVisualTree += (_, _) =>
        {
            if (started) return;
            started = true;
            _ = Guard(diff.Compute, TopLevel.GetTopLevel(diff) as Window);
        };
        diff.AddHandler(InputElement.KeyDownEvent, (_, e) =>
        {
            if (e.Handled) return;
            var ctrl = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
            if (e.Key == Key.F && e.KeyModifiers == ctrl)
            {
                e.Handled = true;
                diff.Focused.Find(false);
            }
            else if (e.Key == Key.F7 && e.KeyModifiers is KeyModifiers.None or KeyModifiers.Shift)
            {
                e.Handled = true;
                diff.Move(e.KeyModifiers == KeyModifiers.Shift ? -1 : 1);
            }
        }, RoutingStrategies.Tunnel);
        return diff;
    }

    private static void AttachEmbeddedStyles(Control target)
    {
        target.Styles.Add(new Style(x => x.OfType<Button>().Class("deck"))
        {
            Setters =
            {
                new Setter(TemplatedControl.PaddingProperty, new Thickness(8, 3)),
                new Setter(Layoutable.MinWidthProperty, 0.0),
                new Setter(Layoutable.MinHeightProperty, 0.0),
                new Setter(Layoutable.HeightProperty, 28.0),
                new Setter(TemplatedControl.FontSizeProperty, new DynamicResourceExtension("DeckSmallFont")),
            },
        });
        target.Styles.Add(new Style(x => x.OfType<Button>().Class("flat"))
        {
            Setters =
            {
                new Setter(TemplatedControl.BorderThicknessProperty, new Thickness(0)),
                new Setter(TemplatedControl.BackgroundProperty, Brushes.Transparent),
                new Setter(TemplatedControl.ForegroundProperty, new DynamicResourceExtension("FgDefaultBrush")),
            },
        });
        target.Styles.Add(new Style(x => x.OfType<Button>().Class("flat").Class(":pointerover").Template().OfType<ContentPresenter>())
        {
            Setters = { new Setter(ContentPresenter.BackgroundProperty, new DynamicResourceExtension("BgHoverBrush")) },
        });
        target.Styles.Add(new Style(x => x.OfType<Button>().Class("flat").Class(":pressed").Template().OfType<ContentPresenter>())
        {
            Setters = { new Setter(ContentPresenter.BackgroundProperty, new DynamicResourceExtension("BgPressedBrush")) },
        });
    }
}
