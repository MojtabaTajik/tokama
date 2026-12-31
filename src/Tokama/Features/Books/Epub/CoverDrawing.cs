using System.Globalization;
using SkiaSharp;

namespace Tokama.Features.Books.Epub;

/// <summary>
/// The cover of a book: its photo over the whole canvas, a dark veil, the title, and below it the logo and the date.
/// </summary>
internal static class CoverDrawing
{
    // Every measure of the design, on a canvas of 1000 x 1600 and from the bottom up.
    private const int _width = 1000;
    private const int _height = 1600;
    private const int _quality = 85;

    // The shipped photos end in a white band below this row. The part taken has the canvas's proportions.
    private const int _photoHeight = 1400;
    private static readonly SKRect _photoPart = SKRect.Create(62.5f, 0, 875, _photoHeight);

    private static readonly SKColor _dark = new(0x14, 0x13, 0x11);

    /// <summary>Alpha of the veil at a height above the title's top; from the last one it goes on to the bottom edge.</summary>
    private static readonly (float Above, float Alpha)[] _veil = [(600, 0), (330, .18f), (130, .44f), (20, .64f)];
    private const float _veilBottom = .86f;

    private const float _left = 80;
    private const float _right = 920;
    private const float _titleBottom = 1440;
    private const float _titleTracking = -.02f;
    private const float _minWidth = 420;
    private const float _narrowBy = 8;

    /// <summary>Largest first: font size, line height, and how many lines it is used for.</summary>
    private static readonly (float Size, float LineHeight, int Lines)[] _steps =
        [(112, 125, 2), (92, 103, 3), (76, 85, 4), (64, 72, 5), (56, 63, 6), (48, 54, 6), (40, 45, 6)];

    private const float _footerTop = 1484;
    private const float _footerHeight = 56;
    private const float _dateSize = 40;
    private const float _dateTracking = -.01f;
    private static readonly SKRect _markPlace = SKRect.Create(85, 1489.5f, 48, 48.5f);
    private static readonly SKRect _namePlace = SKRect.Create(148, 1495, 141.5f, 29.5f);

    // The logo, as Shared/Web/Components/Logo/_Logo.cshtml draws it; its colours are the --logo-* tokens.
    // CoverLogoTests compares both with these.
    internal static readonly (float X, float Y, float R) LogoEye = (33, 28.6f, 9.2f);
    internal static readonly (float X, float Y, float R) LogoPupil = (33.8f, 28.6f, 2.7f);
    internal const float LogoLineWidth = 1.9f;
    internal static readonly SKColor LogoBodyColour = new(0x1F, 0x5B, 0xFF);
    internal static readonly SKColor LogoEyeColour = new(0xFF, 0x6B, 0x1A);
    internal static readonly SKColor LogoPupilColour = new(0x0B, 0x0F, 0x17);
    internal static readonly SKColor LogoLineColour = new(0x08, 0x1A, 0x5C);
    internal const string LogoBody = "M57.6 36.6 C57.6 33.4 55.4 31 52 29 C49.6 27.6 47.4 26.4 45 25 C40 21.5 34 14 25 9.5 C21.5 8 16.5 9 15.5 12.5 C14 18 13.5 26 12.5 32 C12 38 11.5 42.5 12.5 46.5 C14 52 19 55 24.5 54.6 C26.5 54.5 28.3 53.7 30 53 C38 51.2 46 48.4 53 45.6 C56.4 44.2 57.6 40.4 57.6 36.6 Z";
    internal const string LogoMouth = "M57 39.8 C50 42.2 42 43.2 34 42.8 C29.5 42.6 25.5 41.2 22.5 38.8";
    internal const string LogoName = "M261 0Q216 0 189.5 -27Q163 -54 163 -99V-406H27V-493H163V-656H266V-493H413V-406H266V-117Q266 -87 294 -87H397V0Z M722 14Q648 14 590.5 -16.5Q533 -47 500 -104Q467 -161 467 -239V-254Q467 -332 500 -388.5Q533 -445 590.5 -476Q648 -507 722 -507Q796 -507 854 -476Q912 -445 945 -388.5Q978 -332 978 -254V-239Q978 -161 945 -104Q912 -47 854 -16.5Q796 14 722 14ZM722 -78Q790 -78 832.5 -121.5Q875 -165 875 -242V-251Q875 -328 833 -371.5Q791 -415 722 -415Q655 -415 612.5 -371.5Q570 -328 570 -251V-242Q570 -165 612.5 -121.5Q655 -78 722 -78Z M1081 0V-700H1184V-301H1200L1394 -493H1531L1282 -254L1539 0H1403L1200 -205H1184V0Z M1749 14Q1696 14 1654.5 -4Q1613 -22 1588.5 -57Q1564 -92 1564 -142Q1564 -193 1588.5 -226.5Q1613 -260 1655.5 -277Q1698 -294 1752 -294H1902V-326Q1902 -369 1876 -395Q1850 -421 1796 -421Q1743 -421 1715 -396Q1687 -371 1678 -331L1582 -362Q1594 -402 1620.5 -434.5Q1647 -467 1691 -487Q1735 -507 1797 -507Q1893 -507 1948 -458Q2003 -409 2003 -319V-116Q2003 -86 2031 -86H2073V0H1996Q1961 0 1939 -18Q1917 -36 1917 -67V-70H1902Q1894 -55 1878 -35Q1862 -15 1831 -0.5Q1800 14 1749 14ZM1764 -71Q1826 -71 1864 -106.5Q1902 -142 1902 -204V-214H1758Q1717 -214 1692 -196.5Q1667 -179 1667 -145Q1667 -111 1693 -91Q1719 -71 1764 -71Z M2148 0V-493H2249V-435H2265Q2279 -461 2310 -481Q2341 -501 2394 -501Q2449 -501 2482.5 -478.5Q2516 -456 2533 -421H2549Q2566 -455 2598.5 -478Q2631 -501 2691 -501Q2739 -501 2776 -481.5Q2813 -462 2835 -423.5Q2857 -385 2857 -328V0H2754V-320Q2754 -365 2729.5 -389.5Q2705 -414 2660 -414Q2612 -414 2583 -383Q2554 -352 2554 -294V0H2451V-320Q2451 -365 2426.5 -389.5Q2402 -414 2357 -414Q2309 -414 2280 -383Q2251 -352 2251 -294V0Z M3133 14Q3080 14 3038.5 -4Q2997 -22 2972.5 -57Q2948 -92 2948 -142Q2948 -193 2972.5 -226.5Q2997 -260 3039.5 -277Q3082 -294 3136 -294H3286V-326Q3286 -369 3260 -395Q3234 -421 3180 -421Q3127 -421 3099 -396Q3071 -371 3062 -331L2966 -362Q2978 -402 3004.5 -434.5Q3031 -467 3075 -487Q3119 -507 3181 -507Q3277 -507 3332 -458Q3387 -409 3387 -319V-116Q3387 -86 3415 -86H3457V0H3380Q3345 0 3323 -18Q3301 -36 3301 -67V-70H3286Q3278 -55 3262 -35Q3246 -15 3215 -0.5Q3184 14 3133 14ZM3148 -71Q3210 -71 3248 -106.5Q3286 -142 3286 -204V-214H3142Q3101 -214 3076 -196.5Q3051 -179 3051 -145Q3051 -111 3077 -91Q3103 -71 3148 -71Z";

    // The Display cuts: what a browser takes from the variable Inter at these sizes, as the design was drawn.
    private static readonly Lazy<SKTypeface> _bold = new(() => Font("InterDisplay-Bold.ttf"));
    private static readonly Lazy<SKTypeface> _medium = new(() => Font("InterDisplay-Medium.ttf"));

    /// <returns>A JPEG of 1000 x 1600. The same photo, title and date give the same bytes.</returns>
    public static byte[] Draw(ReadOnlySpan<byte> photo, string title, DateOnly date)
    {
        using var jpeg = SKData.CreateCopy(photo);
        using var source = SKImage.FromEncodedData(jpeg) ?? throw new InvalidDataException("The photo can't be read.");
        // Cut off first, so that no filter reads a white row.
        using var trimmed = source.Subset(SKRectI.Create(source.Width, _photoHeight))
            ?? throw new InvalidDataException("The photo is smaller than a cover photo.");
        using var surface = SKSurface.Create(new SKImageInfo(_width, _height))
            ?? throw new InvalidOperationException("No surface to draw on.");
        var canvas = surface.Canvas;
        canvas.DrawImage(trimmed, _photoPart, SKRect.Create(_width, _height), new SKSamplingOptions(SKCubicResampler.Mitchell));

        var written = date.ToString("d MMMM yyyy", CultureInfo.InvariantCulture);
        using var titles = Sized(_bold.Value, _steps[0].Size);
        var text = CoverText.Drawable(title, titles.ContainsGlyph);
        // Without a title that can be drawn, the date stands in its place, and not a second time below.
        var dateIsTitle = text.Length == 0;
        var (step, lines) = CoverText.Fit(
            dateIsTitle ? written : text,
            [.. _steps.Select(s => s.Lines)],
            _right - _left,
            _minWidth,
            _narrowBy,
            (i, t) =>
            {
                titles.Size = _steps[i].Size;
                return Width(titles, t, _titleTracking);
            });

        var (size, lineHeight, _) = _steps[step];
        var top = _titleBottom - lines.Count * lineHeight;
        Veil(canvas, top);

        using var white = new SKPaint { Color = SKColors.White, IsAntialias = true };
        titles.Size = size;
        for (var i = 0; i < lines.Count; i++)
        {
            Write(canvas, lines[i], _left, top + i * lineHeight, lineHeight, titles, _titleTracking, white);
        }

        Logo(canvas, white);
        if (!dateIsTitle)
        {
            using var dates = Sized(_medium.Value, _dateSize);
            Write(canvas, written, _right - Width(dates, written, _dateTracking), _footerTop, _footerHeight, dates, _dateTracking, white);
        }

        using var drawn = surface.Snapshot();
        using var encoded = drawn.Encode(SKEncodedImageFormat.Jpeg, _quality)
            ?? throw new InvalidOperationException("The cover can't be written as a JPEG.");
        return encoded.ToArray();
    }

    private static SKTypeface Font(string file)
    {
        using var data = SKData.CreateCopy(BookFiles.Read($"Epub.Fonts.{file}"));
        return SKTypeface.FromData(data) ?? throw new InvalidOperationException("A font of the cover can't be read.");
    }

    // Unhinted and subpixel, so that a line is as wide as the font says on every system.
    private static SKFont Sized(SKTypeface typeface, float size) => new(typeface, size)
    {
        Edging = SKFontEdging.Antialias,
        Hinting = SKFontHinting.None,
        Subpixel = true,
        LinearMetrics = true,
    };

    private static float Width(SKFont font, string text, float tracking) =>
        font.GetGlyphWidths(font.GetGlyphs(text)).Sum(advance => advance + tracking * font.Size);

    /// <summary>Writes a line in the middle of a box that starts at <paramref name="top"/>.</summary>
    private static void Write(
        SKCanvas canvas, string line, float left, float top, float height, SKFont font, float tracking, SKPaint paint)
    {
        var glyphs = font.GetGlyphs(line);
        var advances = font.GetGlyphWidths(glyphs);
        var positions = new float[glyphs.Length];
        for (var i = 1; i < positions.Length; i++)
        {
            positions[i] = positions[i - 1] + advances[i - 1] + tracking * font.Size;
        }

        var metrics = font.Metrics;
        var baseline = top + (height - (metrics.Descent - metrics.Ascent)) / 2 - metrics.Ascent;
        using var builder = new SKTextBlobBuilder();
        builder.AddHorizontalRun(glyphs, font, positions, 0);
        using var blob = builder.Build();
        if (blob is not null)
        {
            canvas.DrawText(blob, left, baseline, paint);
        }
    }

    private static void Veil(SKCanvas canvas, float titleTop)
    {
        var from = titleTop - _veil[0].Above;
        var stops = _veil.Select(s => (Y: titleTop - s.Above, s.Alpha)).Append((Y: _height, Alpha: _veilBottom)).ToList();
        using var shader = SKShader.CreateLinearGradient(
            new SKPoint(0, from),
            new SKPoint(0, _height),
            [.. stops.Select(s => _dark.WithAlpha((byte)MathF.Round(s.Alpha * 255)))],
            [.. stops.Select(s => (s.Y - from) / (_height - from))],
            SKShaderTileMode.Clamp);
        using var paint = new SKPaint { Shader = shader, IsDither = true };
        canvas.DrawRect(SKRect.Create(_width, _height), paint);
    }

    private static void Logo(SKCanvas canvas, SKPaint white)
    {
        using var name = SKPath.ParseSvgPathData(LogoName);
        using (new SKAutoCanvasRestore(canvas))
        {
            Place(canvas, name.TightBounds, _namePlace);
            canvas.DrawPath(name, white);
        }

        using var body = SKPath.ParseSvgPathData(LogoBody);
        using var mouth = SKPath.ParseSvgPathData(LogoMouth);
        using var fill = new SKPaint { IsAntialias = true };
        using var line = new SKPaint
        {
            IsAntialias = true,
            Style = SKPaintStyle.Stroke,
            StrokeWidth = LogoLineWidth,
            StrokeCap = SKStrokeCap.Round,
            Color = LogoLineColour,
        };
        using (new SKAutoCanvasRestore(canvas))
        {
            Place(canvas, body.TightBounds, _markPlace);
            fill.Color = LogoBodyColour;
            canvas.DrawPath(body, fill);
            fill.Color = LogoEyeColour;
            canvas.DrawCircle(LogoEye.X, LogoEye.Y, LogoEye.R, fill);
            fill.Color = LogoPupilColour;
            canvas.DrawCircle(LogoPupil.X, LogoPupil.Y, LogoPupil.R, fill);
            canvas.DrawPath(mouth, line);
        }
    }

    /// <summary>What is drawn next in the coordinates of <paramref name="from"/> fills <paramref name="to"/>.</summary>
    private static void Place(SKCanvas canvas, SKRect from, SKRect to)
    {
        canvas.Translate(to.Left, to.Top);
        canvas.Scale(to.Width / from.Width, to.Height / from.Height);
        canvas.Translate(-from.Left, -from.Top);
    }
}
