using System.IO.Compression;
using static StbTrueTypeSharp.StbTrueType;

namespace LFHub.ICloud;

/// <summary>
/// What one contact image shows. Colours are 0xRRGGBB.
/// </summary>
/// <param name="Primary">The card's own value; ignored when <paramref name="Stale"/>.</param>
/// <param name="Extras">The values included in the card, drawn below it joined with spaces.</param>
/// <param name="Time">The reading's local time, drawn on every image, stale or not.</param>
/// <param name="Stale">The reading is too old: the image shows dashes and the time only.</param>
public sealed record ContactFrame(
    string Primary,
    IReadOnlyList<string> Extras,
    uint Background,
    uint PrimaryColor,
    uint TextColor,
    string Time,
    bool Stale);

/// <summary>
/// Draws the 300 × 300 contact images, laid out after LoopFollow's ContactImageUpdater: the
/// card's value large, the included values below it, sized by how many there are, plus the
/// reading's time at the bottom. Text is Inter Bold (embedded, SIL OFL 1.1) rasterized with
/// StbTrueTypeSharp; the image is an 8-bit RGB PNG. Safe to call from several threads.
/// </summary>
public sealed unsafe class ContactImageRenderer : IDisposable
{
    public const int Size = 300;

    /// The grey of a stale image, on black.
    public const uint StaleGrey = 0x8E8E93;

    private const float MaxTextWidth = 264;
    /// The band the values are centred in, above the time line.
    private const float ContentTop = 24, ContentBottom = 232;
    private const float TimeCenter = 254, TimeSize = 34;
    /// Room kept inside the circle a watch face crops the image to.
    private const float CircleMargin = 10;
    private const float LineGap = 14;

    private readonly byte[] _font;
    private readonly stbtt_fontinfo _info = new();
    private readonly Lock _lock = new();

    public static readonly ContactImageRenderer Shared = new();

    private ContactImageRenderer()
    {
        using var stream = typeof(ContactImageRenderer).Assembly.GetManifestResourceStream("Inter-Bold-subset.ttf")
                           ?? throw new InvalidOperationException("the contact image font is not embedded");
        _font = GC.AllocateUninitializedArray<byte>((int)stream.Length, pinned: true);
        stream.ReadExactly(_font);
        fixed (byte* p = _font)
            if (stbtt_InitFont(_info, p, 0) == 0)
                throw new InvalidOperationException("the contact image font does not load");
    }

    public void Dispose() => _info.Dispose();

    /// <summary>Whether the font has a glyph for <paramref name="c"/>; characters without one are not drawn.</summary>
    public bool HasGlyph(char c)
    {
        lock (_lock) return stbtt_FindGlyphIndex(_info, c) != 0;
    }

    /// <summary>
    /// The image. A value with a character the font lacks is drawn as the stale image: left out,
    /// the character could turn the value into another number.
    /// </summary>
    public byte[] Png(ContactFrame frame)
    {
        var rgb = new byte[Size * Size * 3];
        lock (_lock)
        {
            if (!frame.Stale && !string.Concat(frame.Extras.Prepend(frame.Primary)).All(c => c == ' ' || stbtt_FindGlyphIndex(_info, c) != 0))
                frame = frame with { Primary = "", Extras = [], Stale = true };
            Draw(rgb, frame);
        }
        return PngEncoder.Encode(rgb, Size, Size);
    }

    private void Draw(byte[] rgb, ContactFrame f)
    {
        if (f.Stale)
        {
            Fill(rgb, 0, 0, Size, Size, 0x000000);
            // Two separate dashes, so the image cannot be read as a value.
            Fill(rgb, 72, 122, 138, 140, StaleGrey);
            Fill(rgb, 162, 122, 228, 140, StaleGrey);
            DrawLine(rgb, f.Time, TimeSize, TimeCenter, StaleGrey);
            return;
        }

        Fill(rgb, 0, 0, Size, Size, f.Background);
        var extras = f.Extras.Count;
        var extraText = string.Join(' ', f.Extras);
        // ContactImageUpdater: 200 pt alone, 160 with one included value, 140 with more, less 15 pt per
        // character down to 40; included values at 90 pt, or 60 with more than one.
        float maxSize = extras >= 2 ? 140 : extras == 1 ? 160 : 200;
        var primarySize = Fit(f.Primary, Math.Max(40, maxSize - 15 * f.Primary.Length));
        var primaryInk = Ink(f.Primary, primarySize);

        if (extras == 0)
        {
            var scale = Math.Min(1f, (ContentBottom - ContentTop) / Math.Max(1, primaryInk.Height));
            primarySize *= scale;
            primaryInk = Ink(f.Primary, primarySize);
            DrawAt(rgb, f.Primary, primarySize, (ContentTop + ContentBottom) / 2 - primaryInk.Middle, f.PrimaryColor);
        }
        else
        {
            var extraSize = Fit(extraText, extras >= 2 ? 60 : 90);
            var extraInk = Ink(extraText, extraSize);
            var height = primaryInk.Height + LineGap + extraInk.Height;
            var scale = Math.Min(1f, (ContentBottom - ContentTop) / Math.Max(1, height));
            if (scale < 1)
            {
                primarySize *= scale;
                extraSize *= scale;
                primaryInk = Ink(f.Primary, primarySize);
                extraInk = Ink(extraText, extraSize);
                height = primaryInk.Height + LineGap * scale + extraInk.Height;
            }
            var top = (ContentTop + ContentBottom - height) / 2;
            DrawAt(rgb, f.Primary, primarySize, top - primaryInk.Top, f.PrimaryColor);
            DrawAt(rgb, extraText, extraSize, top + height - extraInk.Bottom, f.TextColor);
        }
        DrawLine(rgb, f.Time, TimeSize, TimeCenter, f.TextColor);
    }

    /// The size, at most <paramref name="size"/>, at which <paramref name="text"/> fits the width.
    private float Fit(string text, float size)
    {
        var width = Measure(text, size);
        return width > MaxTextWidth ? size * MaxTextWidth / width : size;
    }

    /// <summary>
    /// Draws a line of text centred on the canvas with its ink centred on <paramref name="centerY"/>,
    /// made smaller when needed so it stays inside the circle inscribed in the image.
    /// </summary>
    private void DrawLine(byte[] rgb, string text, float size, float centerY, uint color)
    {
        var ink = Ink(text, size);
        var lowest = Math.Max(Math.Abs(centerY - ink.Height / 2 - Size / 2f), Math.Abs(centerY + ink.Height / 2 - Size / 2f));
        var radius = Size / 2f - CircleMargin;
        var chord = lowest < radius ? 2 * MathF.Sqrt(radius * radius - lowest * lowest) : 0;
        var width = Measure(text, size);
        if (width > chord && width > 0) size *= chord / width;
        DrawAt(rgb, text, size, centerY - Ink(text, size).Middle, color);
    }

    /// <summary>The ink's top and bottom relative to the baseline (y down), over the characters drawn.</summary>
    private readonly record struct InkBox(float Top, float Bottom)
    {
        public float Height => Bottom - Top;
        public float Middle => (Top + Bottom) / 2;
    }

    private InkBox Ink(string text, float size)
    {
        var scale = stbtt_ScaleForMappingEmToPixels(_info, size);
        int top = int.MaxValue, bottom = int.MinValue;
        foreach (var glyph in Glyphs(text))
        {
            int x0, y0, x1, y1;
            stbtt_GetGlyphBitmapBox(_info, glyph, scale, scale, &x0, &y0, &x1, &y1);
            if (x1 <= x0 || y1 <= y0) continue;
            top = Math.Min(top, y0);
            bottom = Math.Max(bottom, y1);
        }
        return top > bottom ? new InkBox(0, 0) : new InkBox(top, bottom);
    }

    private float Measure(string text, float size)
    {
        var scale = stbtt_ScaleForMappingEmToPixels(_info, size);
        float width = 0;
        var previous = 0;
        foreach (var glyph in Glyphs(text))
        {
            if (previous != 0) width += stbtt_GetGlyphKernAdvance(_info, previous, glyph) * scale;
            int advance, bearing;
            stbtt_GetGlyphHMetrics(_info, glyph, &advance, &bearing);
            width += advance * scale;
            previous = glyph;
        }
        return width;
    }

    /// The glyphs of the characters the font has; any other character (a variation selector, a
    /// letter of a time format the font lacks) is left out.
    private List<int> Glyphs(string text)
    {
        var glyphs = new List<int>(text.Length);
        foreach (var c in text)
            if (stbtt_FindGlyphIndex(_info, c) is var glyph and not 0)
                glyphs.Add(glyph);
        return glyphs;
    }

    /// Draws <paramref name="text"/> centred horizontally with its baseline at <paramref name="baseline"/>.
    private void DrawAt(byte[] rgb, string text, float size, float baseline, uint color)
    {
        var scale = stbtt_ScaleForMappingEmToPixels(_info, size);
        var x = (Size - Measure(text, size)) / 2f;
        var previous = 0;
        foreach (var glyph in Glyphs(text))
        {
            if (previous != 0) x += stbtt_GetGlyphKernAdvance(_info, previous, glyph) * scale;
            var shift = x - MathF.Floor(x);
            int x0, y0, x1, y1;
            stbtt_GetGlyphBitmapBoxSubpixel(_info, glyph, scale, scale, shift, 0, &x0, &y0, &x1, &y1);
            int w = x1 - x0, h = y1 - y0;
            if (w > 0 && h > 0)
            {
                var coverage = new byte[w * h];
                fixed (byte* c = coverage)
                    stbtt_MakeGlyphBitmapSubpixel(_info, c, w, h, w, scale, scale, shift, 0, glyph);
                Blend(rgb, coverage, w, h, (int)MathF.Floor(x) + x0, (int)MathF.Round(baseline) + y0, color);
            }
            int advance, bearing;
            stbtt_GetGlyphHMetrics(_info, glyph, &advance, &bearing);
            x += advance * scale;
            previous = glyph;
        }
    }

    private static void Blend(byte[] rgb, byte[] coverage, int w, int h, int left, int top, uint color)
    {
        int r = (byte)(color >> 16), g = (byte)(color >> 8), b = (byte)color;
        for (var y = 0; y < h; y++)
        {
            var py = top + y;
            if ((uint)py >= Size) continue;
            for (var x = 0; x < w; x++)
            {
                var px = left + x;
                if ((uint)px >= Size) continue;
                int a = coverage[y * w + x];
                if (a == 0) continue;
                var i = (py * Size + px) * 3;
                rgb[i] = (byte)((rgb[i] * (255 - a) + r * a) / 255);
                rgb[i + 1] = (byte)((rgb[i + 1] * (255 - a) + g * a) / 255);
                rgb[i + 2] = (byte)((rgb[i + 2] * (255 - a) + b * a) / 255);
            }
        }
    }

    private static void Fill(byte[] rgb, int x0, int y0, int x1, int y1, uint color)
    {
        for (var y = Math.Max(0, y0); y < Math.Min(Size, y1); y++)
            for (var x = Math.Max(0, x0); x < Math.Min(Size, x1); x++)
            {
                var i = (y * Size + x) * 3;
                rgb[i] = (byte)(color >> 16);
                rgb[i + 1] = (byte)(color >> 8);
                rgb[i + 2] = (byte)color;
            }
    }
}

/// <summary>A PNG of 8-bit RGB pixels: no filter, zlib from the BCL.</summary>
internal static class PngEncoder
{
    private static readonly uint[] CrcTable = MakeCrcTable();

    private static uint[] MakeCrcTable()
    {
        var table = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            var c = n;
            for (var k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            table[n] = c;
        }
        return table;
    }

    public static byte[] Encode(byte[] rgb, int width, int height)
    {
        using var compressed = new MemoryStream();
        using (var z = new ZLibStream(compressed, CompressionLevel.SmallestSize, leaveOpen: true))
            for (var y = 0; y < height; y++)
            {
                z.WriteByte(0);
                z.Write(rgb, y * width * 3, width * 3);
            }

        using var png = new MemoryStream();
        png.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        var header = new byte[13];
        WriteBigEndian(header, 0, (uint)width);
        WriteBigEndian(header, 4, (uint)height);
        header[8] = 8; // bit depth
        header[9] = 2; // RGB
        Chunk(png, "IHDR", header);
        Chunk(png, "IDAT", compressed.ToArray());
        Chunk(png, "IEND", []);
        return png.ToArray();
    }

    private static void Chunk(Stream stream, string type, byte[] data)
    {
        var chunk = new byte[12 + data.Length];
        WriteBigEndian(chunk, 0, (uint)data.Length);
        for (var i = 0; i < 4; i++) chunk[4 + i] = (byte)type[i];
        data.CopyTo(chunk, 8);
        var crc = 0xFFFFFFFFu;
        for (var i = 4; i < 8 + data.Length; i++) crc = CrcTable[(crc ^ chunk[i]) & 0xFF] ^ (crc >> 8);
        WriteBigEndian(chunk, 8 + data.Length, crc ^ 0xFFFFFFFFu);
        stream.Write(chunk);
    }

    private static void WriteBigEndian(byte[] buffer, int offset, uint value)
    {
        buffer[offset] = (byte)(value >> 24);
        buffer[offset + 1] = (byte)(value >> 16);
        buffer[offset + 2] = (byte)(value >> 8);
        buffer[offset + 3] = (byte)value;
    }
}
