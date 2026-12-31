using System.Globalization;
using System.Text.RegularExpressions;

namespace Tokama.Tests.Architecture;

/// <summary>WCAG 2 contrast of the colour pairs the design system relies on, in every theme file.</summary>
public sealed partial class StyleRulesTests
{
    [global::Xunit.Theory]
    [global::Xunit.InlineData("dark", "--color-text", "--color-bg", 4.5)]
    [global::Xunit.InlineData("dark", "--color-text", "--color-surface", 4.5)]
    [global::Xunit.InlineData("dark", "--color-text-secondary", "--color-bg", 4.5)]
    [global::Xunit.InlineData("dark", "--color-text-secondary", "--color-surface", 4.5)]
    [global::Xunit.InlineData("dark", "--color-text-muted", "--color-bg", 4.5)]
    [global::Xunit.InlineData("dark", "--color-text-muted", "--color-surface", 4.5)]
    [global::Xunit.InlineData("dark", "--color-on-primary", "--color-primary", 4.5)]
    [global::Xunit.InlineData("dark", "--color-primary", "--color-bg", 3)] // the current page's icon on a phone
    [global::Xunit.InlineData("dark", "--color-on-primary", "--color-primary-hover", 4.5)]
    [global::Xunit.InlineData("dark", "--color-on-primary", "--color-primary-active", 4.5)]
    [global::Xunit.InlineData("dark", "--color-ok", "--color-bg", 4.5)]
    [global::Xunit.InlineData("dark", "--color-border-control", "--color-bg", 3)]
    [global::Xunit.InlineData("dark", "--color-border-control", "--color-surface", 3)]
    [global::Xunit.InlineData("light", "--color-text", "--color-bg", 4.5)]
    [global::Xunit.InlineData("light", "--color-text", "--color-surface", 4.5)]
    [global::Xunit.InlineData("light", "--color-text-secondary", "--color-bg", 4.5)]
    [global::Xunit.InlineData("light", "--color-text-secondary", "--color-surface", 4.5)]
    [global::Xunit.InlineData("light", "--color-text-muted", "--color-bg", 4.5)]
    [global::Xunit.InlineData("light", "--color-text-muted", "--color-surface", 4.5)]
    [global::Xunit.InlineData("light", "--color-on-primary", "--color-primary", 4.5)]
    [global::Xunit.InlineData("light", "--color-primary", "--color-bg", 3)] // the current page's icon on a phone
    [global::Xunit.InlineData("light", "--color-on-primary", "--color-primary-hover", 4.5)]
    [global::Xunit.InlineData("light", "--color-on-primary", "--color-primary-active", 4.5)]
    [global::Xunit.InlineData("light", "--color-ok", "--color-bg", 4.5)]
    [global::Xunit.InlineData("light", "--color-border-control", "--color-bg", 3)]
    [global::Xunit.InlineData("light", "--color-border-control", "--color-surface", 3)]
    [global::Xunit.InlineData("light", "--color-text-muted", "--color-surface-2", 4.5)] // the letter of a feed without an icon
    [global::Xunit.InlineData("dark", "--color-text-muted", "--color-surface-2", 4.5)]
    [global::Xunit.InlineData("dark", "--color-focus", "--color-bg", 3)]
    [global::Xunit.InlineData("dark", "--color-topic-1", "--color-topic-1-wash", 4.5)]
    [global::Xunit.InlineData("dark", "--color-topic-2", "--color-topic-2-wash", 4.5)]
    [global::Xunit.InlineData("dark", "--color-topic-3", "--color-topic-3-wash", 4.5)]
    [global::Xunit.InlineData("dark", "--color-topic-4", "--color-topic-4-wash", 4.5)]
    [global::Xunit.InlineData("dark", "--color-topic-5", "--color-topic-5-wash", 4.5)]
    [global::Xunit.InlineData("dark", "--color-topic-6", "--color-topic-6-wash", 4.5)]
    [global::Xunit.InlineData("dark", "--color-tag", "--color-tag-wash", 4.5)]
    [global::Xunit.InlineData("light", "--color-focus", "--color-bg", 3)]
    [global::Xunit.InlineData("light", "--color-topic-1", "--color-topic-1-wash", 4.5)]
    [global::Xunit.InlineData("light", "--color-topic-2", "--color-topic-2-wash", 4.5)]
    [global::Xunit.InlineData("light", "--color-topic-3", "--color-topic-3-wash", 4.5)]
    [global::Xunit.InlineData("light", "--color-topic-4", "--color-topic-4-wash", 4.5)]
    [global::Xunit.InlineData("light", "--color-topic-5", "--color-topic-5-wash", 4.5)]
    [global::Xunit.InlineData("light", "--color-topic-6", "--color-topic-6-wash", 4.5)]
    [global::Xunit.InlineData("light", "--color-tag", "--color-tag-wash", 4.5)]
    public void Theme_colour_pairs_meet_their_contrast(string theme, string foreground, string background, double minimum)
    {
        var text = Read($"src/Tokama/Styles/Shared/Tokens/Themes/{theme}.css");

        var ratio = Contrast(Colour(text, foreground), Colour(text, background));

        global::Xunit.Assert.True(ratio >= minimum,
            $"{theme}: {foreground} on {background} is {ratio:0.00}:1, below {minimum}:1");
    }

    [global::Xunit.Fact]
    public void Contrast_formula_matches_the_wcag_threshold()
    {
        global::Xunit.Assert.True(Contrast("#767676", "#FFFFFF") >= 4.5);
        global::Xunit.Assert.True(Contrast("#777777", "#FFFFFF") < 4.5);
    }

    private static string Colour(string themeCss, string property)
    {
        var match = Regex.Match(themeCss, Regex.Escape(property) + @":\s*(#[0-9A-Fa-f]{6})\b");
        global::Xunit.Assert.True(match.Success, $"{property} has no 6-digit hex value in the theme file");
        return match.Groups[1].Value;
    }

    private static double Contrast(string a, string b)
    {
        var (la, lb) = (Luminance(a), Luminance(b));
        return (Math.Max(la, lb) + 0.05) / (Math.Min(la, lb) + 0.05);
    }

    private static double Luminance(string hex)
    {
        double Channel(int start)
        {
            var c = int.Parse(hex.AsSpan(start, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture) / 255.0;
            return c <= 0.03928 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
        }

        return (0.2126 * Channel(1)) + (0.7152 * Channel(3)) + (0.0722 * Channel(5));
    }
}
