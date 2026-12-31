using Microsoft.EntityFrameworkCore;
using Tokama.Shared.Data;
using Tokama.Shared.Data.Entities;
using Tokama.Shared.Text;

namespace Tokama.Features.Interests.PickQuiz;

/// <summary>The stored quiz, and whether a new one can take its place.</summary>
/// <param name="Next">What a new quiz would hold; null while the stored one is still being answered.</param>
/// <param name="CanStart">A new quiz is offered.</param>
internal sealed record QuizState(
    Quiz? Quiz, IReadOnlyList<QuizArticle> Articles, QuizChoice? Next, bool CanStart, bool Stale,
    DateTimeOffset? InterestsSavedAt)
{
    public int Answered => Articles.Count(a => a.Answer is not null);

    public int Open => Articles.Count - Answered;

    public bool Finished => Quiz is not null && Open == 0;

    public int Agreed => Articles.Count(a => a.Answer == a.Picked);

    public IReadOnlyList<QuizArticle> Missed => [.. Articles.Where(a => !a.Picked && a.Answer == true)];

    public IReadOnlyList<QuizArticle> Unwanted => [.. Articles.Where(a => a.Picked && a.Answer == false)];

    /// <summary>Most of the quiz's digests ran before the interests were last saved.</summary>
    public bool MostlyOlderList
    {
        get
        {
            var digests = Articles.Select(a => a.DigestStartedAt).Distinct().ToList();
            return digests.Count(d => d < InterestsSavedAt) * 2 > digests.Count;
        }
    }
}

/// <summary>The queries and writes of the quiz. It writes its own two tables, and cleans up the tries and the requests for suggestions.</summary>
internal static class QuizStore
{
    private const int _titleChars = 300;
    private const int _authorChars = 100;

    private static readonly TimeSpan _reach = TimeSpan.FromDays(30);

    /// <summary>The stored quiz with its articles, and whether it is too old to use. Nothing new is chosen.</summary>
    public static async Task<(Quiz? Quiz, IReadOnlyList<QuizArticle> Articles, bool Stale)> ReadAsync(
        TokamaDbContext db, DateTimeOffset now, CancellationToken ct)
    {
        var quiz = await db.Quizzes.AsNoTracking().OrderByDescending(q => q.Id).FirstOrDefaultAsync(ct);
        IReadOnlyList<QuizArticle> articles = quiz is null
            ? []
            : await db.QuizArticles.AsNoTracking().Where(a => a.QuizId == quiz.Id).OrderBy(a => a.Position).ToListAsync(ct);
        return (quiz, articles, quiz is not null && now - quiz.CreatedAt > _reach);
    }

    public static async Task<QuizState> StateAsync(TokamaDbContext db, DateTimeOffset now, CancellationToken ct)
    {
        var (quiz, articles, stale) = await ReadAsync(db, now, ct);
        var savedAt = await db.Interests
            .OrderByDescending(i => i.SavedAt).ThenByDescending(i => i.Id)
            .Select(i => (DateTimeOffset?)i.SavedAt)
            .FirstOrDefaultAsync(ct);
        var state = new QuizState(quiz, articles, null, false, stale, savedAt);
        if (quiz is not null && state.Open > 0 && !stale)
        {
            return state;
        }

        var next = await ChooseAsync(db, now, articles, ct);
        var moved = quiz is null || stale
            || next.Picks.Count(p => savedAt is null || p.DigestStartedAt > savedAt) >= QuizChoice.MinPicks;
        // A try that runs reads this quiz, and it may be paid for.
        var trying = await TryStore.UnderWayAsync(db, ct);
        return state with { Next = next, CanStart = next.Possible && moved && !trying };
    }

    /// <summary>
    /// Replaces the quiz <paramref name="from"/> (0: none) by a new one. Writes nothing when another one is stored by now
    /// (a second press) or when no new one is offered.
    /// </summary>
    public static async Task StartAsync(TokamaDbContext db, long from, DateTimeOffset now, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var state = await StateAsync(db, now, ct);
        if ((state.Quiz?.Id ?? 0) != from || !state.CanStart)
        {
            return;
        }

        var chosen = state.Next!.Articles;
        var ids = chosen.Select(c => c.ItemId).ToList();
        var prefix = Excerpt.Prefix(Excerpt.MaxChars);
        var items = await (
            from item in db.Items
            join feed in db.Feeds on item.FeedId equals feed.Id
            where ids.Contains(item.Id)
            select new
            {
                item.Id,
                Source = feed.Title,
                item.Url,
                item.PublishedAt,
                Prefix = item.Text.Substring(0, prefix),
            }).ToDictionaryAsync(i => i.Id, ct);

        await db.Quizzes.ExecuteDeleteAsync(ct);
        var quiz = new Quiz { CreatedAt = now };
        db.Quizzes.Add(quiz);
        await db.SaveChangesAsync(ct);
        db.QuizArticles.AddRange(chosen.Select((c, index) =>
        {
            var item = items[c.ItemId];
            return new QuizArticle
            {
                QuizId = quiz.Id,
                Position = index + 1,
                ItemId = c.ItemId,
                Title = c.Title,
                Source = HtmlText.CleanText(item.Source, _titleChars),
                Url = item.Url,
                PublishedAt = item.PublishedAt,
                Excerpt = Excerpt.Of(item.Prefix, Excerpt.MaxChars),
                Picked = c.Picked,
                Topic = c.Topic,
                DigestStartedAt = c.DigestStartedAt,
            };
        }));
        await db.SaveChangesAsync(ct);
        await CleanUpRunsAsync(db, now, ct);
        await transaction.CommitAsync(ct);
    }

    /// <summary>
    /// Closes the tries and requests for suggestions of the quizzes before and forgets their text. What a call cost
    /// stays for this month and last, which the API key page shows; that also keeps the last 24 hours, which the limits
    /// count. Only for <see cref="StartAsync"/>, which has checked that no run waits or is being made.
    /// </summary>
    private static async Task CleanUpRunsAsync(TokamaDbContext db, DateTimeOffset now, CancellationToken ct)
    {
        var month = new DateTimeOffset(now.UtcDateTime.Year, now.UtcDateTime.Month, 1, 0, 0, 0, TimeSpan.Zero);
        var lastMonth = month.AddMonths(-1);
        await db.InterestTries.Where(t => t.CreatedAt < lastMonth).ExecuteDeleteAsync(ct);
        await db.InterestSuggestions.Where(s => s.CreatedAt < lastMonth).ExecuteDeleteAsync(ct);
        DateTimeOffset? closed = now;
        await db.InterestTries.ExecuteUpdateAsync(
            s => s.SetProperty(t => t.Text, "").SetProperty(t => t.ClosedAt, t => t.ClosedAt ?? closed), ct);
        // Few rows, and their JSON columns are cleared through the model.
        foreach (var row in await db.InterestSuggestions.Where(s => s.ListText != "").ToListAsync(ct))
        {
            (row.ListText, row.FormText, row.Articles, row.Changes) = ("", "", [], []);
            row.ClosedAt ??= now;
        }

        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// Stores the text a run sends in the quiz's own copy, so that it reads the same when the item is pruned. An item's
    /// text never changes, so this writes only the first time.
    /// </summary>
    public static async Task StoreTextsAsync(
        TokamaDbContext db, IReadOnlyList<QuizArticle> articles, CancellationToken ct)
    {
        foreach (var article in await RefreshAsync(db, articles, ct))
        {
            await db.QuizArticles
                .Where(a => a.QuizId == article.QuizId && a.Position == article.Position)
                .ExecuteUpdateAsync(
                    s => s.SetProperty(a => a.Excerpt, article.Excerpt).SetProperty(a => a.Author, article.Author), ct);
        }
    }

    /// <summary>
    /// Gives each article, in memory, the text and the author its item has now, as a digest would read them. An article
    /// keeps its own copy when the item is gone.
    /// </summary>
    /// <returns>The articles that this changed.</returns>
    public static async Task<IReadOnlyList<QuizArticle>> RefreshAsync(
        TokamaDbContext db, IReadOnlyList<QuizArticle> articles, CancellationToken ct)
    {
        var ids = articles.Select(a => a.ItemId).ToList();
        var prefix = Excerpt.Prefix(Excerpt.MaxChars);
        var live = await db.Items
            .Where(i => ids.Contains(i.Id))
            .Select(i => new { i.Id, i.Author, Prefix = i.Text.Substring(0, prefix) })
            .ToDictionaryAsync(i => i.Id, ct);
        var changed = new List<QuizArticle>();
        foreach (var article in articles)
        {
            if (!live.TryGetValue(article.ItemId, out var item)
                || Excerpt.Of(item.Prefix, Excerpt.MaxChars) is not { Length: > 0 } text)
            {
                continue;
            }

            var named = HtmlText.CleanText(item.Author, _authorChars);
            var author = named.Length == 0 ? null : named;
            if (text != article.Excerpt || author != article.Author)
            {
                (article.Excerpt, article.Author) = (text, author);
                changed.Add(article);
            }
        }

        return changed;
    }

    /// <summary>
    /// The text of each article by its position: of the item while it is there, else the quiz's own copy. A quiz started
    /// with a shorter copy so gets the longer text at once.
    /// </summary>
    public static async Task<Dictionary<int, ArticleText>> TextsAsync(
        TokamaDbContext db, IReadOnlyList<QuizArticle> articles, CancellationToken ct)
    {
        await RefreshAsync(db, articles, ct);
        return articles.ToDictionary(a => a.Position, a => ArticleText.Of(a.Excerpt));
    }

    /// <summary>Nothing changes when the quiz was replaced since the page was drawn.</summary>
    public static Task AnswerAsync(TokamaDbContext db, long quiz, int position, bool answer, CancellationToken ct) =>
        db.QuizArticles
            .Where(a => a.QuizId == quiz && a.Position == position)
            .ExecuteUpdateAsync(set => set.SetProperty(a => a.Answer, (bool?)answer), ct);

    private static async Task<QuizChoice> ChooseAsync(
        TokamaDbContext db, DateTimeOffset now, IReadOnlyList<QuizArticle> last, CancellationToken ct)
    {
        var since = now - _reach;
        var digests = db.Digests.Where(d => d.Status == DigestStatus.Ok && d.StartedAt >= since);
        var picked = await (
            from pick in db.Picks
            join digest in digests on pick.DigestId equals digest.Id
            join item in db.Items on pick.ItemId equals (long?)item.Id
            join state in db.PickStates on pick.Id equals state.PickId into states
            from state in states.DefaultIfEmpty()
            select new
            {
                item.Id,
                item.CanonicalUrl,
                item.Title,
                digest.StartedAt,
                pick.Rule,
                pick.Weight,
                Rating = (PickRating?)state.Rating,
                ReadAt = (DateTimeOffset?)state.ReadAt,
            }).ToListAsync(ct);

        var candidates = picked
            .Select(p => new Candidate(p.Id, p.CanonicalUrl, Title(p.Title), Picked: true, p.StartedAt)
            {
                Rated = p.Rating is not null,
                Read = p.ReadAt is not null,
                // "exceptional" says that the pick matched no topic.
                Topic = p.Weight == PickWeight.Exceptional ? null : p.Rule,
            })
            .ToList();
        var previous = new KnownArticles();
        foreach (var article in last)
        {
            previous.Items.Add(article.ItemId);
            previous.Titles.Add(article.Title);
            Add(previous.Addresses, article.Url);
        }

        var missed = new KnownArticles();
        var everPicked = new KnownArticles();

        // With too few picks there is no quiz, and the left-out items, which are the large part, are not read.
        if (candidates.Count >= QuizChoice.MinPicks)
        {
            var marked = await (
                from miss in db.MissedPicks
                join item in db.Items on miss.ItemId equals item.Id
                select new { item.Id, item.CanonicalUrl, item.Title }).ToListAsync(ct);
            foreach (var item in marked)
            {
                missed.Items.Add(item.Id);
                missed.Titles.Add(Title(item.Title));
                if (item.CanonicalUrl is not null)
                {
                    missed.Addresses.Add(item.CanonicalUrl);
                }
            }

            var prefix = Excerpt.Prefix(Excerpt.MinSourceChars);
            var leftOut = await (
                from sent in db.DigestItems
                join digest in digests on sent.DigestId equals digest.Id
                join item in db.Items on sent.ItemId equals item.Id
                where !db.Picks.Any(p => p.ItemId == (long?)item.Id)
                select new
                {
                    item.Id,
                    item.CanonicalUrl,
                    item.Title,
                    digest.StartedAt,
                    sent.Score,
                    Prefix = item.Text.Substring(0, prefix),
                }).ToListAsync(ct);
            candidates.AddRange(leftOut.Select(i =>
                new Candidate(i.Id, i.CanonicalUrl, Title(i.Title), Picked: false, i.StartedAt)
                {
                    Score = i.Score,
                    TooShort = PlainText.Length(Excerpt.Of(i.Prefix, prefix)) < Excerpt.MinSourceChars,
                }));

            // Of every digest, however old: the same story can come again through another feed.
            var all = await db.Picks.AsNoTracking().Select(p => new { p.Title, p.Url, p.AlsoCovered }).ToListAsync(ct);
            foreach (var pick in all)
            {
                everPicked.Titles.Add(Title(pick.Title));
                Add(everPicked.Addresses, pick.Url);
                foreach (var also in pick.AlsoCovered)
                {
                    Add(everPicked.Addresses, also.Url);
                }
            }
        }

        return QuizChoice.From(candidates, previous, missed, everPicked, Random.Shared);
    }

    private static string Title(string title) => HtmlText.CleanText(title, _titleChars);

    // The address is text from a feed: one that can't be written back as a URL names nothing.
    private static void Add(HashSet<string> addresses, string? url)
    {
        if (CanonicalUrl.TryCreate(url, UriKind.Absolute, out var uri) && CanonicalUrl.CanWriteBack(uri)
            && ItemUrl.Canonical(uri) is { } address)
        {
            addresses.Add(address);
        }
    }
}
