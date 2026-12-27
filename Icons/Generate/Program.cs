using SkiaSharp;

// Run from the Nest root. Artwork is authored in 64-unit coordinates.
// Each PNG inside an ICO is drawn at its actual pixel size.
foreach (var mark in new[]
{
    new Mark("HeronSnapshot",      "HeronSnapshot/App/Assets",      "FF8B58", "F23858", "B91C55", "FFF29E", Snapshot),
    new Mark("HeronSourceControl", "HeronSourceControl/App/Assets", "47C8FA", "2373E8", "2B40B8", "9EFFE6", SourceControl),
    new Mark("OpenMind",           "OpenMind/Assets",               "CD8DFA", "9052E8", "522BB6", "FFE7A7", OpenMind),
    new Mark("SkillsManager",      "SkillsManager/Assets",          "FFC63D", "ED8111", "C44A0C", "FFF6C0", Skills),
    new Mark("SessionArchive",     "SessionArchive/Assets",         "4DDCB6", "039E93", "09636E", "ACFFE0", Archive),
    new Mark("BetterTaskManager",  "BetterTaskManager/Facade/Assets",       "536784", "293A59", "121E38", "7AF9BE", Tasks)
})
{
    if (mark.Name == "BetterTaskManager" && !File.Exists("BetterTaskManager/build.py"))
    {
        Console.WriteLine("BetterTaskManager submodule is not checked out. Skipping its icons.");
        continue;
    }
    Directory.CreateDirectory(mark.Folder);
    int[] sizes = [16, 20, 24, 32, 40, 48, 64, 96, 128, 256];
    var images = sizes.Select(size => Render(mark, size)).ToArray();
    File.WriteAllBytes(Path.Combine(mark.Folder, mark.Name + ".png"), images[^1]);
    File.WriteAllBytes(Path.Combine(mark.Folder, "navigation.png"), Render(mark, 72, navigation: true));
    using var ico = new BinaryWriter(File.Create(Path.Combine(mark.Folder, mark.Name + ".ico")));
    ico.Write((ushort)0);
    ico.Write((ushort)1);
    ico.Write((ushort)sizes.Length);
    int offset = 6 + sizes.Length * 16;
    for (int i = 0; i < sizes.Length; i++)
    {
        ico.Write((byte)(sizes[i] % 256));
        ico.Write((byte)(sizes[i] % 256));
        ico.Write((ushort)0);
        ico.Write((ushort)1);
        ico.Write((ushort)32);
        ico.Write(images[i].Length);
        ico.Write(offset);
        offset += images[i].Length;
    }
    foreach (var png in images) ico.Write(png);
}

static byte[] Render(Mark mark, int size, bool navigation = false)
{
    using var bitmap = new SKBitmap(size, navigation ? size * 2 : size, SKColorType.Bgra8888, SKAlphaType.Premul);
    using var canvas = new SKCanvas(bitmap);
    canvas.Clear(SKColors.Transparent);
    canvas.Scale(size / 64f);
    if (!navigation)
    {
        using var tile = SKPath.ParseSvgPathData(
            "M32 1.5 C16 1.5 11 1.5 6 6 C1.5 11 1.5 16 1.5 32 C1.5 48 1.5 53 6 58 C11 62.5 16 62.5 32 62.5 " +
            "C48 62.5 53 62.5 58 58 C62.5 53 62.5 48 62.5 32 C62.5 16 62.5 11 58 6 C53 1.5 48 1.5 32 1.5Z");
        using var shade = SKShader.CreateLinearGradient(new(11, 0), new(47, 64),
            [SKColor.Parse(mark.Top), SKColor.Parse(mark.Mid), SKColor.Parse(mark.Bottom)], [0, .54f, 1], SKShaderTileMode.Clamp);
        using var paint = new SKPaint { Shader = shade, IsAntialias = true };
        canvas.DrawPath(tile, paint);
        if (size >= 32)
        {
            using var edge = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = .8f, Color = SKColors.White.WithAlpha(57) };
            canvas.DrawPath(tile, edge);
        }
    }
    for (int row = 0; row < (navigation ? 2 : 1); row++)
    {
        canvas.SaveLayer();
        canvas.Translate(32, row * 64 + 32);
        float scale = navigation ? 1.32f : size <= 20 ? 1.04f : 1;
        canvas.Scale(scale);
        canvas.Translate(-32, -32);
        mark.Draw(new Pen(canvas, navigation ? SKColors.White : SKColor.Parse(mark.Accent),
            navigation ? row == 0 ? 4.0f : 6.0f : size <= 20 ? 5.1f : 4.6f, navigation && row == 0));
        canvas.Restore();
    }
    using var image = SKImage.FromBitmap(bitmap);
    using var pngData = image.Encode(SKEncodedImageFormat.Png, 100);
    return pngData.ToArray();
}

static void Snapshot(Pen p)
{
    p.Line("M14 24V19Q14 14 19 14H24 M40 14H45Q50 14 50 19V24 M50 40V45Q50 50 45 50H40 M24 50H19Q14 50 14 45V40");
    p.Dot(32, 32, 10.4f, cut: p.Regular ? 6.5f : 0, accent: true);
}

static void SourceControl(Pen p)
{
    p.Line("M21 18V46 M21 38C21 28 43 36 43 19");
    p.Dot(21, 17, 7, cut: 3);
    p.Dot(21, 47, 7, cut: 3);
    p.Fill("M39 10H45L51 16V24Q51 26 49 26H39Q36 26 36 23V13Q36 10 39 10Z", accent: true);
    p.Fill("M44 12L49 17H45Q44 17 44 16Z", cut: true);
}

static void OpenMind(Pen p)
{
    p.Line("M18 32H25C35 32 25 17 36 17H42 M24 32C35 32 25 47 36 47H42");
    p.Box(10, 24, 17, 16, 5, accent: true);
    p.Box(36, 11, 18, 12, 5);
    p.Box(36, 41, 18, 12, 5);
}

static void Skills(Pen p)
{
    p.Line("M14 41L29 50Q32 52 35 50L50 41");
    p.Fill("M32 9C35 21 38 24 50 27C38 30 35 33 32 45C29 33 26 30 14 27C26 24 29 21 32 9Z");
    p.Fill("M48 9Q49 15 55 16Q49 17 48 23Q47 17 41 16Q47 15 48 9Z", accent: true);
}

static void Archive(Pen p)
{
    p.Box(11, 13, 42, 9, 4, accent: true);
    p.Fill("M14 26H50V42Q50 47 45 47H32L23 54Q21 55 21 52V47H19Q14 47 14 42Z");
    if (p.Regular)
        p.Fill("M18 30H46V41Q46 43 44 43H30L25 47V43H20Q18 43 18 41Z", cut: true);
    p.Line("M27 35H37", cut: !p.Regular);
}

static void Tasks(Pen p)
{
    p.Line("M12 34H20L26 16L35 48L42 27L46 34H53", accent: true);
    p.Line("M13 49H22 M42 15H51");
}

record Mark(string Name, string Folder, string Top, string Mid, string Bottom, string Accent, Action<Pen> Draw);

sealed class Pen(SKCanvas canvas, SKColor highlight, float width, bool regular)
{
    public bool Regular => regular;
    SKPaint Paint(bool accent, bool cut, bool stroke = false) => new()
    {
        IsAntialias = true,
        Color = accent ? highlight : SKColors.White,
        BlendMode = cut ? SKBlendMode.Clear : SKBlendMode.SrcOver,
        Style = stroke ? SKPaintStyle.Stroke : SKPaintStyle.Fill,
        StrokeWidth = width, StrokeCap = SKStrokeCap.Round, StrokeJoin = SKStrokeJoin.Round
    };

    public void Line(string svg, bool accent = false, bool cut = false)
    {
        using var paint = Paint(accent, cut, true);
        using var path = SKPath.ParseSvgPathData(svg);
        canvas.DrawPath(path, paint);
    }

    public void Fill(string svg, bool accent = false, bool cut = false)
    {
        using var paint = Paint(accent, cut);
        using var path = SKPath.ParseSvgPathData(svg);
        canvas.DrawPath(path, paint);
    }

    public void Dot(float x, float y, float radius, float cut = 0, bool accent = false)
    {
        using var paint = Paint(accent, false);
        canvas.DrawCircle(x, y, radius, paint);
        if (cut <= 0) return;
        using var hole = Paint(false, true);
        canvas.DrawCircle(x, y, cut, hole);
    }

    public void Box(float x, float y, float w, float h, float r, bool accent = false)
    {
        using var paint = Paint(accent, false);
        canvas.DrawRoundRect(new SKRect(x, y, x + w, y + h), r, r, paint);
        if (!Regular || h <= width * 2) return;
        using var hole = Paint(false, true);
        canvas.DrawRoundRect(new SKRect(x + width, y + width, x + w - width, y + h - width), 2, 2, hole);
    }
}
