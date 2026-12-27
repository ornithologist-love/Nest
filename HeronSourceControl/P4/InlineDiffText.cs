using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Markup.Xaml.MarkupExtensions;

namespace HeronUAssetDiff;

public sealed class InlineDiffText : TextBlock
{
    public static readonly StyledProperty<ComparisonValue?> ValueProperty =
        AvaloniaProperty.Register<InlineDiffText, ComparisonValue?>(nameof(Value));

    public ComparisonValue? Value
    {
        get => GetValue(ValueProperty);
        set => SetValue(ValueProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != ValueProperty) return;

        Inlines?.Clear();
        if (Value is not { } value) return;
        if (value.Parts.Count == 0)
        {
            Inlines?.Add(new Run(value.Display));
            return;
        }

        foreach (var part in value.Parts)
        {
            var run = new Run(part.Text);
            if (part.Changed)
            {
                var role = value.Added ? "Success" : "Danger";
                run.Bind(TextElement.ForegroundProperty, new DynamicResourceExtension(role + "FgBrush"));
                run.Bind(TextElement.BackgroundProperty, new DynamicResourceExtension(role + "BgBrush"));
            }
            Inlines?.Add(run);
        }
    }
}
