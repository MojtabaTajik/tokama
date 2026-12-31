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
    // Where a pair is on a see-through colour: the layers from the top one down to the page, which is opaque.
    [global::Xunit.InlineData("light", "--color-current", "--color-bg", 3)]
    [global::Xunit.InlineData("light", "--color-current", "--color-selected/--color-side/--color-bg", 3)]
    [global::Xunit.InlineData("light", "--color-text", "--color-side/--color-bg", 4.5)]
    [global::Xunit.InlineData("light", "--color-text", "--color-selected/--color-side/--color-bg", 4.5)]
    [global::Xunit.InlineData("light", "--color-text", "--color-selected/--color-bg", 4.5)]
    [global::Xunit.InlineData("light", "--color-text-muted", "--color-side/--color-bg", 4.5)]
    [global::Xunit.InlineData("light", "--color-text", "--color-card/--color-bg", 4.5)]
    [global::Xunit.InlineData("light", "--color-text", "--color-box/--color-bg", 4.5)]
    [global::Xunit.InlineData("light", "--color-text", "--color-box/--color-card/--color-bg", 4.5)]
    [global::Xunit.InlineData("light", "--color-text-secondary", "--color-card/--color-bg", 4.5)]
    [global::Xunit.InlineData("light", "--color-text-secondary", "--color-box/--color-bg", 4.5)]
    [global::Xunit.InlineData("light", "--color-text-secondary", "--color-box/--color-card/--color-bg", 4.5)]
    [global::Xunit.InlineData("light", "--color-text-muted", "--color-card/--color-bg", 4.5)]
    [global::Xunit.InlineData("light", "--color-text-muted", "--color-box/--color-bg", 4.5)]
    [global::Xunit.InlineData("light", "--color-text-muted", "--color-box/--color-card/--color-bg", 4.5)]
    [global::Xunit.InlineData("light", "--color-text", "--color-accent-wash/--color-bg", 4.5)]
    [global::Xunit.InlineData("light", "--color-text", "--color-accent-wash/--color-card/--color-bg", 4.5)]
    [global::Xunit.InlineData("light", "--color-text-secondary", "--color-accent-wash/--color-bg", 4.5)]
    [global::Xunit.InlineData("light", "--color-text-secondary", "--color-accent-wash/--color-card/--color-bg", 4.5)]
    [global::Xunit.InlineData("light", "--color-text-muted", "--color-accent-wash/--color-bg", 4.5)]
    [global::Xunit.InlineData("light", "--color-text-muted", "--color-accent-wash/--color-card/--color-bg", 4.5)]
    [global::Xunit.InlineData("light", "--color-accent", "--color-accent-wash/--color-bg", 4.5)]
    [global::Xunit.InlineData("light", "--color-accent", "--color-accent-wash/--color-card/--color-bg", 4.5)]
    [global::Xunit.InlineData("light", "--color-accent", "--color-bg", 4.5)]
    [global::Xunit.InlineData("light", "--color-accent", "--color-card/--color-bg", 4.5)]
    [global::Xunit.InlineData("light", "--color-border-control", "--color-card/--color-bg", 3)]
    [global::Xunit.InlineData("light", "--color-border-control", "--color-box/--color-bg", 3)]
    [global::Xunit.InlineData("light", "--color-focus", "--color-card/--color-bg", 3)]
    [global::Xunit.InlineData("light", "--color-focus", "--color-side/--color-bg", 3)]
    [global::Xunit.InlineData("light", "--color-ok", "--color-card/--color-bg", 4.5)]
    [global::Xunit.InlineData("light", "--color-warn", "--color-card/--color-bg", 4.5)]
    [global::Xunit.InlineData("light", "--color-danger", "--color-card/--color-bg", 4.5)]
    [global::Xunit.InlineData("light", "--color-warn", "--color-bg", 4.5)]
    [global::Xunit.InlineData("light", "--color-danger", "--color-bg", 4.5)]
    [global::Xunit.InlineData("light", "--color-warn", "--color-warn-wash", 4.5)]
    [global::Xunit.InlineData("light", "--color-text", "--color-warn-wash", 4.5)]
    [global::Xunit.InlineData("light", "--color-text-secondary", "--color-warn-wash", 4.5)]
    [global::Xunit.InlineData("light", "--color-urgent", "--color-urgent-wash/--color-bg", 4.5)]
    [global::Xunit.InlineData("light", "--color-urgent", "--color-urgent-wash/--color-card/--color-bg", 4.5)]
    [global::Xunit.InlineData("dark", "--color-current", "--color-bg", 3)]
    [global::Xunit.InlineData("dark", "--color-current", "--color-selected/--color-side/--color-bg", 3)]
    [global::Xunit.InlineData("dark", "--color-text", "--color-side/--color-bg", 4.5)]
    [global::Xunit.InlineData("dark", "--color-text", "--color-selected/--color-side/--color-bg", 4.5)]
    [global::Xunit.InlineData("dark", "--color-text", "--color-selected/--color-bg", 4.5)]
    [global::Xunit.InlineData("dark", "--color-text-muted", "--color-side/--color-bg", 4.5)]
    [global::Xunit.InlineData("dark", "--color-text", "--color-card/--color-bg", 4.5)]
    [global::Xunit.InlineData("dark", "--color-text", "--color-box/--color-bg", 4.5)]
    [global::Xunit.InlineData("dark", "--color-text", "--color-box/--color-card/--color-bg", 4.5)]
    [global::Xunit.InlineData("dark", "--color-text-secondary", "--color-card/--color-bg", 4.5)]
    [global::Xunit.InlineData("dark", "--color-text-secondary", "--color-box/--color-bg", 4.5)]
    [global::Xunit.InlineData("dark", "--color-text-secondary", "--color-box/--color-card/--color-bg", 4.5)]
    [global::Xunit.InlineData("dark", "--color-text-muted", "--color-card/--color-bg", 4.5)]
    [global::Xunit.InlineData("dark", "--color-text-muted", "--color-box/--color-bg", 4.5)]
    [global::Xunit.InlineData("dark", "--color-text-muted", "--color-box/--color-card/--color-bg", 4.5)]
    [global::Xunit.InlineData("dark", "--color-text", "--color-accent-wash/--color-bg", 4.5)]
    [global::Xunit.InlineData("dark", "--color-text", "--color-accent-wash/--color-card/--color-bg", 4.5)]
    [global::Xunit.InlineData("dark", "--color-text-secondary", "--color-accent-wash/--color-bg", 4.5)]
    [global::Xunit.InlineData("dark", "--color-text-secondary", "--color-accent-wash/--color-card/--color-bg", 4.5)]
    [global::Xunit.InlineData("dark", "--color-text-muted", "--color-accent-wash/--color-bg", 4.5)]
    [global::Xunit.InlineData("dark", "--color-text-muted", "--color-accent-wash/--color-card/--color-bg", 4.5)]
    [global::Xunit.InlineData("dark", "--color-accent", "--color-accent-wash/--color-bg", 4.5)]
    [global::Xunit.InlineData("dark", "--color-accent", "--color-accent-wash/--color-card/--color-bg", 4.5)]
    [global::Xunit.InlineData("dark", "--color-accent", "--color-bg", 4.5)]
    [global::Xunit.InlineData("dark", "--color-accent", "--color-card/--color-bg", 4.5)]
    [global::Xunit.InlineData("dark", "--color-border-control", "--color-card/--color-bg", 3)]
    [global::Xunit.InlineData("dark", "--color-border-control", "--color-box/--color-bg", 3)]
    [global::Xunit.InlineData("dark", "--color-focus", "--color-card/--color-bg", 3)]
    [global::Xunit.InlineData("dark", "--color-focus", "--color-side/--color-bg", 3)]
    [global::Xunit.InlineData("dark", "--color-ok", "--color-card/--color-bg", 4.5)]
    [global::Xunit.InlineData("dark", "--color-warn", "--color-card/--color-bg", 4.5)]
    [global::Xunit.InlineData("dark", "--color-danger", "--color-card/--color-bg", 4.5)]
    [global::Xunit.InlineData("dark", "--color-warn", "--color-bg", 4.5)]
    [global::Xunit.InlineData("dark", "--color-danger", "--color-bg", 4.5)]
    [global::Xunit.InlineData("dark", "--color-warn", "--color-warn-wash", 4.5)]
    [global::Xunit.InlineData("dark", "--color-text", "--color-warn-wash", 4.5)]
    [global::Xunit.InlineData("dark", "--color-text-secondary", "--color-warn-wash", 4.5)]
    [global::Xunit.InlineData("dark", "--color-urgent", "--color-urgent-wash/--color-bg", 4.5)]
    [global::Xunit.InlineData("dark", "--color-urgent", "--color-urgent-wash/--color-card/--color-bg", 4.5)]
    [global::Xunit.InlineData("light", "--color-ok", "--color-ok-wash/--color-bg", 4.5)]
    [global::Xunit.InlineData("light", "--color-ok", "--color-ok-wash/--color-card/--color-bg", 4.5)]
    [global::Xunit.InlineData("light", "--color-ok", "--color-ok-wash/--color-selected/--color-side/--color-bg", 4.5)]
    [global::Xunit.InlineData("light", "--color-danger", "--color-danger-wash/--color-bg", 4.5)]
    [global::Xunit.InlineData("light", "--color-danger", "--color-danger-wash/--color-card/--color-bg", 4.5)]
    [global::Xunit.InlineData("dark", "--color-ok", "--color-ok-wash/--color-bg", 4.5)]
    [global::Xunit.InlineData("dark", "--color-ok", "--color-ok-wash/--color-card/--color-bg", 4.5)]
    [global::Xunit.InlineData("dark", "--color-ok", "--color-ok-wash/--color-selected/--color-side/--color-bg", 4.5)]
    [global::Xunit.InlineData("dark", "--color-danger", "--color-danger-wash/--color-bg", 4.5)]
    [global::Xunit.InlineData("dark", "--color-danger", "--color-danger-wash/--color-card/--color-bg", 4.5)]
    [global::Xunit.InlineData("light", "--color-text-muted", "--color-selected/--color-bg", 4.5)]
    [global::Xunit.InlineData("light", "--color-text-muted", "--color-selected/--color-card/--color-bg", 4.5)]
    [global::Xunit.InlineData("dark", "--color-text-muted", "--color-selected/--color-bg", 4.5)]
    [global::Xunit.InlineData("dark", "--color-text-muted", "--color-selected/--color-card/--color-bg", 4.5)]
    public void Theme_colour_pairs_meet_their_contrast(string theme, string foreground, string background, double minimum)
    {
        var text = Read($"src/Tokama/Styles/Shared/Tokens/Themes/{theme}.css");

        var ratio = Contrast(Colour(text, foreground), Flattened(text, background));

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

    /// <summary>What a stack of layers looks like, "top/.../page", each see-through one painted over the ones below.</summary>
    private static string Flattened(string themeCss, string layers)
    {
        var names = layers.Split('/');
        var below = Colour(themeCss, names[^1]);
        for (var i = names.Length - 2; i >= 0; i--)
        {
            // The washes of a message are its colour at 12%, set in tokens.css for every theme.
            var mix = Regex.Match(Read("src/Tokama/Styles/Shared/Tokens/tokens.css"), Regex.Escape(names[i]) + @":\s*color-mix\(in srgb, var\((--[a-z-]+)\) (\d+)%, transparent\)");
            if (mix.Success)
            {
                var colour = Colour(themeCss, mix.Groups[1].Value);
                below = Painted(below, channel => int.Parse(colour.AsSpan(1 + (channel * 2), 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture),
                    int.Parse(mix.Groups[2].Value, CultureInfo.InvariantCulture) / 100.0);
                continue;
            }

            var wash = Regex.Match(themeCss, Regex.Escape(names[i]) + @":\s*rgba\((\d+), (\d+), (\d+), (0\.\d+)\)");
            if (!wash.Success)
            {
                below = Colour(themeCss, names[i]);
                continue;
            }

            below = Painted(below, channel => int.Parse(wash.Groups[channel + 1].Value, CultureInfo.InvariantCulture),
                double.Parse(wash.Groups[4].Value, CultureInfo.InvariantCulture));
        }

        return below;
    }

    private static string Painted(string below, Func<int, int> over, double alpha) => "#" + string.Concat(
        Enumerable.Range(0, 3).Select(channel =>
        {
            var under = int.Parse(below.AsSpan(1 + (channel * 2), 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            return ((int)Math.Round((over(channel) * alpha) + (under * (1 - alpha)))).ToString("X2", CultureInfo.InvariantCulture);
        }));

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
