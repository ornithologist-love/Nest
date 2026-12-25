using System.Runtime.InteropServices;

namespace OpenMind.Thumbnail;

internal static partial class ThumbnailDrawing
{
    private static readonly uint[] Palette = [0xC26732, 0x6F8733, 0x3C87CA, 0xA75986, 0x73971F];

    internal static nint Create(ThumbnailTopic root, int side)
    {
        var dc = CreateCompatibleDC(0);
        if (dc == 0) return 0;
        nint bitmap = 0, previous = 0, font = 0, previousFont = 0;
        try
        {
            var info = new BitmapInfo { Size = 40, Width = side, Height = -side, Planes = 1, Bits = 32 };
            bitmap = CreateDIBSection(dc, in info, 0, out _, 0, 0);
            if (bitmap == 0) return 0;
            previous = SelectObject(dc, bitmap);
            if (previous == 0 || previous == -1) return 0;
            Fill(new Rect(0, 0, side, side), 0xFFFAF5);
            font = CreateFont(-Math.Max(8, side / 15), 0, 0, 0, 500, 0, 0, 0, 1, 0, 0, 5, 0, "Microsoft YaHei UI");
            if (font != 0) previousFont = SelectObject(dc, font);
            SetBkMode(dc, 1);
            var x0 = side * 6 / 100; var x1 = side * 38 / 100; var x2 = side * 69 / 100;
            var width = Math.Max(1, side * 26 / 100); var height = Math.Max(1, side * 11 / 100);
            var center = side / 2;
            var branches = root.Children;
            for (int i = 0; i < branches.Length; i++)
            {
                var y = side * 12 / 100 + (2 * i + 1) * (side * 76 / 100) / (2 * branches.Length);
                var color = Palette[i];
                Line(x0 + width, center, x1, y, color);
                for (int j = 0; j < branches[i].Children.Length; j++)
                {
                    var child = branches[i].Children[j];
                    var cy = branches[i].Children.Length == 1 ? y : y + (2 * j - 1) * Math.Max(1, side / 24);
                    Line(x1 + width, y, x2, cy, color);
                    Card(child.Title, x2, cy, width, Math.Max(1, height * 2 / 3), 0xFFFFFF, 0x382D25, color);
                }
                Card(branches[i].Title, x1, y, width, height, 0xFFFFFF, 0x382D25, color);
            }
            if (branches.Length == 0) Card(root.Title, side / 7, center, side * 5 / 7, height * 2, 0x58452B, 0xFFFFFF, 0x58452B);
            else Card(root.Title, x0, center, width, height, 0x58452B, 0xFFFFFF, 0x58452B);
            var result = bitmap;
            bitmap = 0;
            return result;
        }
        finally
        {
            if (previousFont != 0 && previousFont != -1) SelectObject(dc, previousFont);
            if (font != 0) DeleteObject(font);
            if (previous != 0 && previous != -1) SelectObject(dc, previous);
            if (bitmap != 0) DeleteObject(bitmap);
            DeleteDC(dc);
        }

        void Fill(Rect box, uint color)
        {
            var brush = CreateSolidBrush(color);
            if (brush == 0) return;
            FillRect(dc, in box, brush);
            DeleteObject(brush);
        }
        void Line(int x, int y, int endX, int endY, uint color)
        {
            var pen = CreatePen(0, Math.Max(1, side / 150), color);
            if (pen == 0) return;
            var old = SelectObject(dc, pen);
            MoveToEx(dc, x, y, 0);
            LineTo(dc, endX, endY);
            SelectObject(dc, old);
            DeleteObject(pen);
        }
        void Card(string title, int x, int y, int w, int h, uint fill, uint fg, uint border)
        {
            var rect = new Rect(x, y - h / 2, x + w, y + (h + 1) / 2);
            Fill(rect, border);
            var inset = Math.Max(1, side / 140);
            if (w > 2 * inset && h > 2 * inset)
                Fill(new Rect(rect.Left + inset, rect.Top + inset, rect.Right - inset, rect.Bottom - inset), fill);
            if (side < 80) return;
            SetTextColor(dc, fg);
            DrawText(dc, title, title.Length, ref rect, 0x0001 | 0x0004 | 0x0020 | 0x0800 | 0x8000);
        }
    }

    [StructLayout(LayoutKind.Sequential)] private record struct Rect(int Left, int Top, int Right, int Bottom);
    [StructLayout(LayoutKind.Sequential)] private struct BitmapInfo
    {
        public uint Size;
        public int Width, Height;
        public ushort Planes, Bits;
        public uint Compression, ImageSize, XResolution, YResolution, Colors, Important, ColorTable;
    }
    [LibraryImport("gdi32")] private static partial nint CreateCompatibleDC(nint dc);
    [LibraryImport("gdi32")] private static partial nint CreateDIBSection(nint dc, in BitmapInfo info, uint usage, out nint pixels, nint section, uint offset);
    [LibraryImport("gdi32")] private static partial nint SelectObject(nint dc, nint item);
    [LibraryImport("gdi32")] private static partial int DeleteObject(nint item);
    [LibraryImport("gdi32")] private static partial int DeleteDC(nint dc);
    [LibraryImport("gdi32")] private static partial nint CreateSolidBrush(uint color);
    [LibraryImport("gdi32")] private static partial nint CreatePen(int style, int width, uint color);
    [LibraryImport("gdi32")] private static partial int MoveToEx(nint dc, int x, int y, nint prior);
    [LibraryImport("gdi32")] private static partial int LineTo(nint dc, int x, int y);
    [LibraryImport("gdi32")] private static partial int SetBkMode(nint dc, int mode);
    [LibraryImport("gdi32")] private static partial uint SetTextColor(nint dc, uint color);
    [LibraryImport("gdi32", EntryPoint = "CreateFontW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint CreateFont(int height, int width, int escapement, int orientation, int weight, uint italic, uint underline,
        uint strikeout, uint charset, uint precision, uint clip, uint quality, uint family, string face);
    [LibraryImport("user32")] private static partial int FillRect(nint dc, in Rect box, nint brush);
    [LibraryImport("user32", EntryPoint = "DrawTextW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int DrawText(nint dc, string text, int length, ref Rect box, uint format);
}
