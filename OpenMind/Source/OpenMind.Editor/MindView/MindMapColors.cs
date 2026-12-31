using Avalonia;
using Avalonia.Media;

namespace OpenMind.MindView;

internal sealed record TopicInk(
    IBrush Line, IBrush Fill, IBrush Edge, IBrush Selected, IBrush Boundary,
    IBrush Text, IBrush Solid, IBrush OnSolid, BoxShadows SelectionRing);

internal sealed class MindMapColors
{
    private static readonly Color[] Rainbow = Parse("#E45260 #EF8F32 #D5A018 #44A967 #119EAA #477DE4 #8D68D9 #D4549A");
    // For small maps with only two or three main branches, use distinct warm and cool colors first, then fill in the shades between them.
    private static readonly int[] RainbowOrder = [0, 2, 3, 4, 5, 6, 7, 1];
    private static readonly Color[] Ocean = Parse("#246BD1 #079FAB #4B8ADC #41AC91 #5867BB #0088BC #709AC4 #297E93");
    private static readonly Color[] Forest = Parse("#28745B #78A24C #139888 #B99236 #669887 #4D8666 #8D9D3E #467B89");
    private static readonly Color[] Sunset = Parse("#C74A62 #DE7731 #B35A94 #E69645 #9361B9 #DB685B #B1396B #B06B45");
    private static readonly Color[] Pastel = Parse("#9978CB #D37E92 #58A895 #CC9B53 #709ED1 #C37EA8 #8AA654 #42A5BB");
    private static readonly Color[] Indigo = Parse("#545FCE #5779D8 #1F97B8 #548CC7 #8061B9 #4073A0 #409C98 #784FAF");
    private static readonly Color[] Clay = Parse("#B65C43 #AA803F #7D9460 #748895 #A86789 #BF674B #7772A2 #639484");
    private static readonly Color Gray = Color.Parse("#748295");

    private readonly Dictionary<Color, TopicInk> _inks = [];
    private readonly Color _surface;
    private readonly Color _text;
    private readonly Color _brand;
    private readonly bool _dark;

    public MindMapColors(StyledElement owner)
    {
        Color Token(string key) => ((ISolidColorBrush)MindViewThemeResources.GetBrush(owner, key)).Color;
        _surface = Token(MindViewStyleKeys.CanvasBackgroundBrushResource);
        _text = Token(MindViewStyleKeys.PrimaryTextBrushResource);
        _brand = Token(MindViewStyleKeys.BrandBrushResource);
        _dark = Luminance(_surface) < 0.35;
    }

    public TopicInk Resolve(MindMapNode node, TopicInk? parent, int level, MapPalette palette)
    {
        var style = node.Layout.Style;
        var basis = style.Tone != TopicTone.Auto ? Tone(style.Tone)
            : level == 1 || parent is null ? Center(palette)
            : level == 2 ? Branch(palette, node.Layout.BranchSlot) : parent;
        if (style.Visual is not { } visual) return basis;
        var fill = Brush(visual.Fill);
        var line = Brush(visual.LineColor) ?? (fill is { Color.A: > 0 } ? fill : null);
        var ink = line == null ? basis : Ink(line.Color);
        var text = Brush(visual.Text);
        var contrast = fill is { Color.A: > 0 }
            ? Luminance(fill.Color) > 0.28 ? Brushes.Black : Brushes.White : null;
        return ink with
        {
            Line = line ?? ink.Line,
            Fill = fill ?? ink.Fill,
            Solid = fill ?? ink.Solid,
            Text = text ?? contrast ?? ink.Text,
            OnSolid = text ?? contrast ?? ink.OnSolid,
            Edge = Brush(visual.Border) ?? line ?? ink.Edge,
            Selected = fill ?? ink.Selected
        };
    }

    // Use a neutral color for the center of the rainbow theme to avoid favoring any branch. Other color templates use their own primary colors.
    public TopicInk Center(MapPalette palette) => Ink(palette switch
    {
        MapPalette.Rainbow => _dark ? Gray : Mix(_text, Gray, 0.24),
        MapPalette.Monochrome => _brand,
        _ => Mix(BranchColors(palette)[0], _text, _dark ? 0.10 : 0.25)
    });

    public TopicInk Tone(TopicTone tone) => Ink(tone switch
    {
        TopicTone.Gray => Gray,
        >= TopicTone.Red and <= TopicTone.Pink => Rainbow[(int)tone - 1],
        _ => throw new ArgumentOutOfRangeException(nameof(tone))
    });

    private static Color[] BranchColors(MapPalette palette) => palette switch
    {
        MapPalette.Ocean => Ocean,
        MapPalette.Forest => Forest,
        MapPalette.Sunset => Sunset,
        MapPalette.Pastel => Pastel,
        MapPalette.Indigo => Indigo,
        MapPalette.Clay => Clay,
        _ => Rainbow
    };

    public TopicInk Branch(MapPalette palette, int slot)
    {
        if (palette == MapPalette.Monochrome) return Center(palette);
        var colors = BranchColors(palette);
        var index = Math.Max(0, slot - 1) % colors.Length;
        return Ink(colors[palette == MapPalette.Rainbow ? RainbowOrder[index] : index]);
    }

    private TopicInk Ink(Color color)
    {
        if (_inks.TryGetValue(color, out var ink)) return ink;
        var line = Mix(color, _text, _dark ? 0.20 : 0.04);
        line = EnsureContrast(line, _surface, _dark ? Colors.White : Colors.Black, 2.6);
        var edge = Mix(_surface, line, _dark ? 0.64 : 0.50);
        var fill = Mix(_surface, line, _dark ? 0.18 : 0.105);
        var selected = Mix(_surface, line, _dark ? 0.33 : 0.205);
        var text = EnsureContrast(Mix(_text, line, _dark ? 0.36 : 0.30),
            selected, _dark ? Colors.White : Colors.Black, 4.5);
        // Use white text for all solid-color nodes. Darken bright colors to achieve at least 4.5:1 contrast with white.
        var solid = EnsureContrast(color, Colors.White, Colors.Black, 4.5);
        ink = new TopicInk(new SolidColorBrush(line), new SolidColorBrush(fill),
            new SolidColorBrush(edge), new SolidColorBrush(selected), new SolidColorBrush(line, 0.055),
            new SolidColorBrush(text), new SolidColorBrush(solid), Brushes.White,
            BoxShadows.Parse($"0 0 0 2 {Mix(_surface, line, 0.46)}"));
        _inks[color] = ink;
        return ink;
    }

    internal static SolidColorBrush? Brush(string? value) =>
        value is { Length: > 0 and < 64 } && Color.TryParse(value, out var color) ? new SolidColorBrush(color) : null;

    private static Color[] Parse(string hex) => hex.Split(' ').Select(s => Color.Parse(s)).ToArray();

    private static Color Mix(Color a, Color b, double t)
    {
        byte Blend(byte x, byte y) => (byte)Math.Round(x + (y - x) * t);
        return Color.FromRgb(Blend(a.R, b.R), Blend(a.G, b.G), Blend(a.B, b.B));
    }

    private static Color EnsureContrast(Color color, Color background, Color target, double minimum)
    {
        var surface = Luminance(background);
        bool Meets(Color c)
        {
            var light = Luminance(c);
            return Math.Max(light, surface) + 0.05 >= minimum * (Math.Min(light, surface) + 0.05);
        }
        if (Meets(color)) return color;
        double low = 0, high = 1;
        for (var i = 0; i < 9; i++)
        {
            var mid = (low + high) / 2;
            if (Meets(Mix(color, target, mid))) high = mid;
            else low = mid;
        }
        return Mix(color, target, high);
    }

    private static double Luminance(Color color)
    {
        static double Linear(double v) => v <= 0.04045 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4);
        return 0.2126 * Linear(color.R / 255d) + 0.7152 * Linear(color.G / 255d) + 0.0722 * Linear(color.B / 255d);
    }
}
