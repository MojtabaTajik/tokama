using Tokama.Shared.Data.Entities;

namespace Tokama.Features.Interests.PickQuiz;

/// <summary>A quiz article as one list treats it.</summary>
/// <param name="Topic">The topic that list picked it under; null when it was left out or matched no topic.</param>
internal sealed record TryRow(QuizArticle Article, bool Picked, string? Topic)
{
    /// <summary>As the quiz's digests treated it.</summary>
    public static TryRow Of(QuizArticle article) => new(article, article.Picked, article.Topic);
}

/// <summary>How one run's picks compare with the reader's answers.</summary>
internal sealed record TryList(int Agreed, IReadOnlyList<TryRow> Missed, IReadOnlyList<TryRow> Unwanted)
{
    public static TryList Of(IReadOnlyList<QuizArticle> articles, IReadOnlyList<TryPick> picks)
    {
        var rows = Rows(articles, picks);
        return new TryList(
            rows.Count(Agrees),
            [.. rows.Where(r => !r.Picked && r.Article.Answer == true)],
            [.. rows.Where(r => r.Picked && r.Article.Answer == false)]);
    }

    /// <summary>The same view of the quiz's own picks.</summary>
    public static TryList OfQuiz(IReadOnlyList<QuizArticle> articles) =>
        Of(articles, [.. articles.Where(a => a.Picked).Select(a => new TryPick(a.Position, a.Topic))]);

    public static bool Agrees(TryRow row) => row.Article.Answer == row.Picked;

    public static TryRow[] Rows(IReadOnlyList<QuizArticle> articles, IReadOnlyList<TryPick> picks)
    {
        var byPosition = picks.ToDictionary(p => p.Position);
        return [.. articles.Select(a =>
        {
            var picked = byPosition.TryGetValue(a.Position, out var pick);
            return new TryRow(a, picked, pick?.Topic);
        })];
    }
}

internal enum TryVerdict
{
    Better,
    Same,
    Worse,
}

/// <summary>
/// The run of the changed list against the run of the saved one, by the answers as they are now. The rows of
/// <paramref name="Better"/>, <paramref name="Worse"/> and <paramref name="StillWrong"/> are as the changed list has
/// them.
/// </summary>
internal sealed record TryResult(
    TryList Before, TryList After, TryVerdict Verdict,
    IReadOnlyList<TryRow> Better, IReadOnlyList<TryRow> Worse, IReadOnlyList<TryRow> StillWrong)
{
    /// <summary>A difference of up to this many articles can be chance.</summary>
    public const int SameWithin = 2;

    public static TryResult Of(
        IReadOnlyList<QuizArticle> articles, IReadOnlyList<TryPick> before, IReadOnlyList<TryPick> after)
    {
        var (was, now) = (TryList.Of(articles, before), TryList.Of(articles, after));
        var difference = now.Agreed - was.Agreed;
        var verdict = difference > SameWithin ? TryVerdict.Better
            : difference < -SameWithin ? TryVerdict.Worse
            : TryVerdict.Same;
        var pairs = TryList.Rows(articles, before).Zip(TryList.Rows(articles, after)).ToList();
        return new TryResult(
            was, now, verdict,
            [.. pairs.Where(p => !TryList.Agrees(p.First) && TryList.Agrees(p.Second)).Select(p => p.Second)],
            [.. pairs.Where(p => TryList.Agrees(p.First) && !TryList.Agrees(p.Second)).Select(p => p.Second)],
            [.. pairs.Where(p => !TryList.Agrees(p.First) && !TryList.Agrees(p.Second)).Select(p => p.Second)]);
    }
}
