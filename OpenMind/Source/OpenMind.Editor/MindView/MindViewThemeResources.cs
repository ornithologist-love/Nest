using System.Globalization;
using global::Avalonia;
using global::Avalonia.Controls;
using global::Avalonia.Media;

namespace OpenMind.MindView;

internal static class MindViewThemeResources
{
    public static double GetDouble(AvaloniaObject? owner, string key, double fallback)
    {
        return TryGetResource(owner, key, out var value) ? ToDouble(value, fallback) : fallback;
    }

    public static int GetInt32(AvaloniaObject? owner, string key, int fallback)
    {
        return (int)Math.Round(GetDouble(owner, key, fallback));
    }

    public static string GetString(AvaloniaObject? owner, string key, string fallback)
    {
        return TryGetResource(owner, key, out var value) && value is not null
            ? value.ToString() ?? fallback
            : fallback;
    }

    public static IBrush GetBrush(StyledElement owner, string key) =>
        TryGetResource(owner, key, out var value) && value is IBrush brush
            ? brush : throw new InvalidOperationException($"Missing Heron brush: {key}");

    public static Thickness GetThickness(AvaloniaObject? owner, string key, Thickness fallback)
    {
        if (!TryGetResource(owner, key, out var value))
        {
            return fallback;
        }

        return value switch
        {
            Thickness thickness => thickness,
            double uniform => new Thickness(uniform),
            int uniform => new Thickness(uniform),
            string text when !string.IsNullOrWhiteSpace(text) => Thickness.Parse(text),
            _ => fallback
        };
    }

    public static CornerRadius GetCornerRadius(AvaloniaObject? owner, string key, CornerRadius fallback)
    {
        if (!TryGetResource(owner, key, out var value))
        {
            return fallback;
        }

        return value switch
        {
            CornerRadius cornerRadius => cornerRadius,
            double uniform => new CornerRadius(uniform),
            int uniform => new CornerRadius(uniform),
            string text when !string.IsNullOrWhiteSpace(text) => CornerRadius.Parse(text),
            _ => fallback
        };
    }

    public static BoxShadows GetBoxShadows(AvaloniaObject? owner, string key, string fallback)
    {
        if (TryGetResource(owner, key, out var value))
        {
            if (value is BoxShadows boxShadows)
            {
                return boxShadows;
            }

            if (value is string text && !string.IsNullOrWhiteSpace(text))
            {
                return BoxShadows.Parse(text);
            }
        }

        return BoxShadows.Parse(fallback);
    }

    private static bool TryGetResource(AvaloniaObject? owner, string key, out object? value)
    {
        if (owner is StyledElement element && element.TryFindResource(key, element.ActualThemeVariant, out value))
            return true;
        value = null;
        return Application.Current is { } app && app.TryFindResource(key, app.ActualThemeVariant, out value);
    }

    private static double ToDouble(object? value, double fallback)
    {
        return value switch
        {
            double number => number,
            float number => number,
            decimal number => (double)number,
            int number => number,
            long number => number,
            string text when double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) => number,
            _ => fallback
        };
    }
}
