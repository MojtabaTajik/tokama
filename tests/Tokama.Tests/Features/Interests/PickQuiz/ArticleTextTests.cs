using Tokama.Features.Interests.PickQuiz;

namespace Tokama.Tests.Features.Interests.PickQuiz;

/// <summary>How much of an article's text "Check my picks" shows before "Show more".</summary>
public sealed class ArticleTextTests
{
    [Theory]
    [InlineData(280, false)]
    [InlineData(281, true)]
    public void A_longer_text_is_cut_at_a_word_and_the_rest_is_behind_Show_more(int length, bool more)
    {
        var text = string.Concat(Enumerable.Repeat("particular ", 40))[..length];

        var shown = ArticleText.Of(text);

        Assert.Equal(more ? text : null, shown.Full);
        if (more)
        {
            Assert.EndsWith("particular…", shown.Start, StringComparison.Ordinal);
            Assert.StartsWith(shown.Start[..^1], text, StringComparison.Ordinal);
        }
        else
        {
            Assert.Equal(text, shown.Start);
        }
    }
}
