namespace Tokama.Shared.Text;

/// <summary>The start of an item's text as it is shown to the model, and to the reader where they judge an article.</summary>
internal static class Excerpt
{
    /// <summary>With less text than this an article can't be judged: no pick of it is accepted.</summary>
    public const int MinSourceChars = 80;

    /// <summary>The most of an article's start that the ranking reads by default, and that the quiz shows.</summary>
    public const int MaxChars = 1500;

    /// <summary>How many characters of the stored text to read for an excerpt of <paramref name="chars"/>.</summary>
    public static int Prefix(int chars) => 2 * chars;

    public static string Of(string? prefix, int chars) => HtmlText.CleanText(prefix, chars);
}
