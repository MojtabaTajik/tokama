using SkiaSharp;
using Tokama.Features.Books.Epub;

namespace Tokama.Tests.Features.Books;

/// <summary>No stored picture to compare with: each system draws the letters a little differently.</summary>
public sealed class CoverDrawingTests
{
    private static readonly DateOnly _date = new(2027, 1, 3);

    private static byte[] Draw(string title, string photo = "sand-dune-ridge.jpg") =>
        CoverDrawing.Draw(BookFiles.Cover(photo)!.Jpeg.Span, title, _date);

    /// <summary>Whether something white is written somewhere in a box.</summary>
    private static bool White(SKBitmap cover, SKRectI box) => Enumerable.Range(box.Left, box.Width)
        .Any(x => Enumerable.Range(box.Top, box.Height).Any(y => cover.GetPixel(x, y) is { Red: > 240, Green: > 240 }));

    /// <summary>Where the date stands beside the logo.</summary>
    private static readonly SKRectI _footerDate = new(700, 1495, 920, 1535);

    /// <summary>Where the first letters of a title of one line stand.</summary>
    private static readonly SKRectI _oneLine = new(80, 1340, 160, 1420);

    [Fact]
    public void Only_the_photo_above_the_band_is_taken_and_it_fills_the_cover()
    {
        // Red where the photo is taken, blue beside that, and a white band below, as in the shipped files.
        using var photo = new SKBitmap(1000, 1600);
        using (var canvas = new SKCanvas(photo))
        using (var paint = new SKPaint())
        {
            canvas.Clear(SKColors.Blue);
            paint.Color = SKColors.Red;
            canvas.DrawRect(new SKRect(56, 0, 944, 1400), paint);
            paint.Color = SKColors.White;
            canvas.DrawRect(new SKRect(0, 1400, 1000, 1600), paint);
        }

        using var jpeg = photo.Encode(SKEncodedImageFormat.Jpeg, 95);

        using var drawn = SKBitmap.Decode(CoverDrawing.Draw(jpeg.AsSpan(), "A", _date));

        Assert.Equal((1000, 1600), (drawn.Width, drawn.Height));
        foreach (var (x, y) in new[] { (2, 100), (997, 100), (500, 100) })
        {
            Assert.InRange(drawn.GetPixel(x, y).Red, 240, 255);
            Assert.InRange(drawn.GetPixel(x, y).Blue, 0, 20);
        }

        // Under the veil the bottom edge is still reddish: white would have made it grey.
        var bottom = drawn.GetPixel(500, 1597);
        Assert.True(bottom.Red - bottom.Green > 20, bottom.ToString());
    }

    /// <summary>On a light photo, what is white on the cover needs the veil to be read.</summary>
    private static SKBitmap OnALightPhoto()
    {
        using var photo = new SKBitmap(1000, 1600);
        photo.Erase(new SKColor(230, 230, 230));
        using var jpeg = photo.Encode(SKEncodedImageFormat.Jpeg, 95);
        return SKBitmap.Decode(CoverDrawing.Draw(jpeg.AsSpan(), "A", _date));
    }

    [Fact]
    public void A_veil_darkens_a_light_photo_where_the_title_stands()
    {
        using var drawn = OnALightPhoto();

        // Beside a short title, in its line; and high up, the photo as it is.
        Assert.InRange(drawn.GetPixel(900, 1380).Red, 0, 110);
        Assert.InRange(drawn.GetPixel(900, 100).Red, 220, 240);
    }

    [Fact]
    public void The_logo_mark_is_left_of_the_date()
    {
        using var drawn = OnALightPhoto();

        Assert.Contains(Enumerable.Range(85, 48), x => Enumerable.Range(1490, 48)
            .Any(y => drawn.GetPixel(x, y) is { Blue: > 200, Red: < 80 }));
    }

    [Fact]
    public void The_title_is_on_the_cover_and_the_date_below_it()
    {
        var cover = Draw("Slow bread wins");

        using var drawn = SKBitmap.Decode(cover);
        Assert.True(White(drawn, _oneLine));
        Assert.True(White(drawn, _footerDate));
        Assert.Equal(cover, Draw("Slow bread wins"));
        Assert.NotEqual(cover, Draw("Slow bread wine"));
    }

    [Fact]
    public void A_title_in_a_script_the_font_lacks_leaves_the_date_in_its_place()
    {
        var persian = Draw("چرا قطارهای شبانه برمی‌گردند");

        Assert.Equal(persian, Draw("自転車で通勤した冬"));
        using var drawn = SKBitmap.Decode(persian);
        Assert.True(White(drawn, _oneLine));
        Assert.False(White(drawn, _footerDate));
    }

    [Theory]
    [InlineData("Η Ευρώπη και τα νυχτερινά τρένα")]
    [InlineData("Ночные поезда")]
    [InlineData("Tiếng Việt")]
    public void The_fonts_have_the_letters(string title) => Assert.NotEqual(Draw("چرا"), Draw(title));
}
