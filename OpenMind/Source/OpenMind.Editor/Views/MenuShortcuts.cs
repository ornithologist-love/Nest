using Avalonia.Data.Converters;
using Avalonia.Input;
using Avalonia.Input.Platform;

namespace OpenMind.Views;

internal static class MenuShortcuts
{
    private static readonly KeyGestureFormatInfo Format = new(new Dictionary<Key, string>
    {
        [Key.Enter] = "Enter",
        [Key.Left] = "←",
        [Key.Right] = "→",
        [Key.OemQuestion] = "/",
        [Key.Up] = "↑",
        [Key.Down] = "↓",
        [Key.OemMinus] = "-",
        [Key.OemPlus] = "+"
    });

    public static IValueConverter Display { get; } =
        new FuncValueConverter<KeyGesture?, string?>(gesture => gesture?.ToString("p", Format));
}
