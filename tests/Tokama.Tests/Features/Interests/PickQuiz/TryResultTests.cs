using Tokama.Features.Interests.PickQuiz;
using Tokama.Shared.Data.Entities;

namespace Tokama.Tests.Features.Interests.PickQuiz;

public sealed class TryResultTests
{
    /// <summary>Twenty articles; the reader wants the first ten.</summary>
    private static List<QuizArticle> Articles() =>
        [.. Enumerable.Range(1, 20).Select(i => new QuizArticle { Position = i, Answer = i <= 10 })];

    private static TryPick[] Picks(params int[] positions) =>
        [.. positions.Select(p => new TryPick(p, $"topic-{p}"))];

    [Theory]
    [InlineData(0, "Same")]
    [InlineData(2, "Same")]
    [InlineData(3, "Better")]
    [InlineData(-2, "Same")]
    [InlineData(-3, "Worse")]
    public void Up_to_two_articles_of_difference_are_about_the_same(int difference, string verdict)
    {
        // Both start with five wanted picks; the other list gains or loses some.
        var before = Picks([.. Enumerable.Range(1, 5)]);
        var after = Picks([.. Enumerable.Range(1, 5 + difference)]);

        var result = TryResult.Of(Articles(), before, after);

        Assert.Equal((15, 15 + difference), (result.Before.Agreed, result.After.Agreed));
        Assert.Equal(verdict, result.Verdict.ToString());
    }

    [Fact]
    public void Every_article_that_changed_or_stayed_wrong_is_listed_as_the_changed_list_has_it()
    {
        var articles = Articles()[8..12]; // 9 and 10 are wanted, 11 and 12 are not

        var result = TryResult.Of(articles, Picks(9, 11), Picks(10, 11));

        static (int, bool, string?)[] Said(IReadOnlyList<TryRow> rows) =>
            [.. rows.Select(r => (r.Article.Position, r.Picked, r.Topic))];
        Assert.Equal([(10, true, "topic-10")], Said(result.Better));
        Assert.Equal([(9, false, null)], Said(result.Worse));
        Assert.Equal([(11, true, "topic-11")], Said(result.StillWrong));
        Assert.Equal([(9, false, null)], Said(result.After.Missed));
        Assert.Equal([(11, true, "topic-11")], Said(result.After.Unwanted));
        Assert.Equal((2, 2), (result.Before.Agreed, result.After.Agreed));
    }

    [Fact]
    public void A_changed_answer_changes_the_scores()
    {
        var articles = Articles();
        var (before, after) = (Picks(1), Picks(1, 11));
        var first = TryResult.Of(articles, before, after);

        articles[10].Answer = true;
        var second = TryResult.Of(articles, before, after);

        Assert.Equal((11, 10), (first.Before.Agreed, first.After.Agreed));
        Assert.Equal((10, 11), (second.Before.Agreed, second.After.Agreed));
    }
}
