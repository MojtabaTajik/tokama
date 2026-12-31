using Tokama.Features.Books.Epub;

namespace Tokama.Tests.Features.Books;

public sealed class CoverTextTests
{
    /// <summary>A font with Latin, Greek and Cyrillic letters, the usual punctuation and nothing else.</summary>
    private static bool Latin(int c) => c is < 0x0530 or (>= 0x2010 and <= 0x2030);

    [Theory]
    [InlineData("  Slow\tbread \n wins  ", "Slow bread wins")]
    [InlineData("Cafe\u0301 life", "Café life")] // the accent joins its letter before the font is asked
    [InlineData("Trains 🚆 are back", "Trains are back")]
    [InlineData("Trains ❤️ are back 👩‍👩‍👧 👍🏽", "Trains are back")]
    [InlineData("🚆🚆", "")]
    [InlineData("Step 1️⃣", "Step 1")]
    [InlineData("A\u00ADB\u200Fc\u0007", "ABc")]
    [InlineData("10\u00A0km", "10\u00A0km")]
    [InlineData("چرا قطارها", "")]
    [InlineData("自転車で通勤した冬", "")]
    [InlineData("The word for bread is 面包", "")]
    [InlineData("Room ١٢", "")] // digits of another script
    [InlineData("Say q\u0301 again", "")] // no one character holds both, though the font has each
    [InlineData("Vowels a\u20DD", "")]
    [InlineData("🚆!", "")]
    [InlineData("\u00A0", "")]
    [InlineData("… – !", "")]
    public void Only_what_the_font_has_is_drawn(string title, string drawn) =>
        Assert.Equal(drawn, CoverText.Drawable(title, Latin));

    [Theory]
    [InlineData("short", "short")]
    [InlineData("aaa bbb", "aaa bbb")] // fits the first size
    [InlineData("aaaaaa bb cc", "aaaaaa|bb cc")] // evened out: not "aaaaaa bb|cc"
    [InlineData("aaaaaaaaaaaaaaaaaaaaaaa", "aaaaaaaa|aaaaaaaa|aaaaaaa", 1)] // the word breaks at the second size, evenly
    [InlineData("to abcdefghijklm", "to|abcdefg|hijklm", 1)] // the long word starts its own line
    [InlineData("aaaaaaaaa bb cc", "aaaaaaaaa|bb cc")] // evening out stops before it would cut a word
    [InlineData("aaaaaaaaa bbbbbbbbb ccccccccc ddddddddd", "aaaaaaaaa|bbbbbbbbb|ccccccccc|ddddddddd", 1)] // the last size takes more lines
    public void A_title_is_wrapped_at_the_first_size_it_fits(string text, string lines, int step = 0)
    {
        // 100 wide holds 10 characters at the first size, and 10 at the second only because it is half as wide.
        var fitted = CoverText.Fit(text, [2, 2], 100, 40, 2, (i, t) => t.Length * (i == 0 && text.Length > 20 ? 20 : 10));

        Assert.Equal((step, lines), (fitted.Step, string.Join('|', fitted.Lines)));
    }
}
