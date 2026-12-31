using System.Net;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using Microsoft.EntityFrameworkCore;
using Tokama.Shared.Data.Entities;
using Tokama.Tests.Features.Pruning;
using Tokama.Tests.Infrastructure;

namespace Tokama.Tests.Features.Interests.PickQuiz;

/// <summary>"Check my picks" through its pages.</summary>
public sealed class PickQuizPageTests(TestDb db) : IClassFixture<TestDb>
{
    private const string _quiz = "/interests/check";
    private const string _result = "/interests/check?result=true";

    private static readonly DateTimeOffset _now = new(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<(string Html, IElement Main)> GetAsync(HttpClient client, string path)
    {
        var html = WebUtility.HtmlDecode(await client.GetStringAsync(path, Ct));
        return (html, new HtmlParser().ParseDocument(html).QuerySelector("main")!);
    }

    private static string Text(IElement element) =>
        string.Join(' ', element.TextContent.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private static async Task PostAsync(HttpClient client, string from, string handler, params (string, string)[] fields)
    {
        var page = await client.GetStringAsync(from, Ct);
        using var response = await SignInTestClient.PostFormAsync(client, $"{_quiz}?handler={handler}", page, fields);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    private static Task AnswerAsync(HttpClient client, QuizArticle article, bool yes) => PostAsync(
        client, _quiz, "Answer",
        ("quiz", $"{article.QuizId}"), ("position", $"{article.Position}"), ("answer", yes ? "yes" : "no"));

    private async Task<List<QuizArticle>> ArticlesAsync()
    {
        await using var context = db.NewContext();
        return await context.QuizArticles.OrderBy(a => a.Position).ToListAsync(Ct);
    }

    /// <summary>A row's markup without what names its article: the title, the address, the place and the form token.</summary>
    private static string Masked(IElement row, QuizArticle article)
    {
        foreach (var input in row.QuerySelectorAll("input[name=__RequestVerificationToken], input[name=position]"))
        {
            input.RemoveAttribute("value");
        }

        return row.OuterHtml
            .Replace(article.Url!, "URL", StringComparison.Ordinal)
            .Replace(article.Title, "TITLE", StringComparison.Ordinal)
            .Replace($"\"a{article.Position}\"", "\"A\"", StringComparison.Ordinal)
            .Replace($"\"t{article.Position}\"", "\"T\"", StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_quiz_is_answered_over_two_visits_gives_nothing_away_and_leaves_no_feedback()
    {
        await QuizSeed.InsertAsync(db, picked: 12, leftOut: 30, _now.AddDays(-2));
        await using var factory = new TokamaWebFactory(db.ConnectionString);
        using var client = factory.CreateSignedInClient();

        var (_, before) = await GetAsync(client, "/interests");
        await GetAsync(client, _quiz);
        Assert.Contains("Does Tokama pick what you’d pick?", Text(before), StringComparison.Ordinal);
        Assert.Empty(await ArticlesAsync()); // looking starts nothing

        await PostAsync(client, "/interests", "Start", ("from", "0"));
        var articles = await ArticlesAsync();
        Assert.Equal((20, 10), (articles.Count, articles.Count(a => a.Picked)));
        // A second press of the same button.
        await PostAsync(client, "/interests", "Start", ("from", "0"));
        Assert.Equal(articles[0].QuizId, (await ArticlesAsync())[0].QuizId);

        var (html, main) = await GetAsync(client, _quiz);
        var rows = main.QuerySelectorAll("li");
        Assert.Equal(20, rows.Length);
        Assert.Equal(20, main.QuerySelectorAll("li details").Length); // "Show more" is on both kinds
        Assert.Single(rows.Select((row, i) => Masked(row, articles[i])).Distinct());
        Assert.All(QuizSeed.Secrets, secret => Assert.DoesNotContain(secret, html, StringComparison.OrdinalIgnoreCase));
        Assert.Equal(
            ["position", "quiz"],
            main.QuerySelectorAll("form input[type=hidden]").Select(i => i.GetAttribute("name")!)
                .Where(n => !n.StartsWith("__", StringComparison.Ordinal)).Distinct().Order());

        // Two picks turned down and three left-out ones wanted; the rest as Tokama did.
        var unwanted = articles.Where(a => a.Picked).Take(2).ToList();
        var missed = articles.Where(a => !a.Picked).Take(3).ToList();
        bool Wants(QuizArticle a) => a.Picked ? !unwanted.Contains(a) : missed.Contains(a);
        var (_, unanswered) = await GetAsync(client, _result);
        Assert.Contains("Answer all 20 first.", Text(unanswered), StringComparison.Ordinal);

        foreach (var article in articles.Take(12))
        {
            await AnswerAsync(client, article, Wants(article));
        }

        var (_, home) = await GetAsync(client, "/interests");
        Assert.Contains("Check my picks: 8 articles to go", Text(home), StringComparison.Ordinal);
        Assert.Contains("Your 12 answers are kept.", Text(home), StringComparison.Ordinal);

        var (earlyHtml, early) = await GetAsync(client, _result);
        Assert.Contains("12 of 20 answered", Text(early), StringComparison.Ordinal);
        Assert.Contains("Answer the other 8 first.", Text(early), StringComparison.Ordinal);
        var message = early.QuerySelector("p[autofocus][tabindex='-1']")!;
        Assert.Equal("#a13", message.QuerySelector("a")!.GetAttribute("href"));
        Assert.DoesNotContain("agreed", earlyHtml, StringComparison.Ordinal);
        Assert.All(QuizSeed.Secrets, secret => Assert.DoesNotContain(secret, earlyHtml, StringComparison.OrdinalIgnoreCase));

        foreach (var article in articles.Skip(12))
        {
            await AnswerAsync(client, article, Wants(article));
        }

        // Changed, and changed back to what it was.
        await AnswerAsync(client, articles[0], !Wants(articles[0]));
        var (_, changed) = await GetAsync(client, _quiz);
        Assert.Equal(
            (!Wants(articles[0])) ? "yes" : "no",
            changed.QuerySelector("#a1 button[aria-pressed=true]")!.GetAttribute("value"));
        await AnswerAsync(client, articles[0], Wants(articles[0]));

        var (_, result) = await GetAsync(client, _result);
        var text = Text(result);
        Assert.Contains("Tokama agreed with you on 15 of 20", text, StringComparison.Ordinal);
        Assert.Contains("Of the 10 it left out, you wanted 3", text, StringComparison.Ordinal);
        Assert.Contains("Of the 10 it picked, you didn’t want 2", text, StringComparison.Ordinal);
        Assert.Equal(
            missed.Concat(unwanted).Select(a => a.Title),
            result.QuerySelectorAll("li .row__title").Select(Text));
        Assert.Equal(2, result.QuerySelectorAll("li").Count(li => Text(li).Contains("Picked under canary-rule", StringComparison.Ordinal)));

        var (_, box) = await GetAsync(client, "/interests");
        Assert.Contains("It missed 3 you wanted and picked 2 you didn’t.", Text(box), StringComparison.Ordinal);

        // The note on the older list: not for a list saved before the digests, but for one saved after them.
        foreach (var (savedAt, older) in new[] { (_now.AddDays(-5), false), (_now.AddDays(-1), true) })
        {
            await using var saving = db.NewContext();
            saving.Interests.Add(new Interest { Text = "- Invented topic", SavedAt = savedAt });
            await saving.SaveChangesAsync(Ct);
            var (_, noted) = await GetAsync(client, _result);
            Assert.Equal(older, Text(noted).Contains("Most of these digests were made with the list", StringComparison.Ordinal));
        }

        await using var context = db.NewContext();
        Assert.Equal(
            (0, 0, 0),
            (await context.PickStates.CountAsync(Ct), await context.MissedPicks.CountAsync(Ct),
                await context.FeedbackEvents.CountAsync(Ct)));
    }

    [Fact]
    public async Task A_new_check_is_offered_after_a_month_or_with_picks_made_since_the_list_was_saved()
    {
        await QuizSeed.InsertAsync(db, picked: 12, leftOut: 30, _now.AddDays(-2));
        await using var factory = new TokamaWebFactory(db.ConnectionString);
        using var client = factory.CreateSignedInClient();
        await PostAsync(client, "/interests", "Start", ("from", "0"));
        foreach (var article in await ArticlesAsync())
        {
            await AnswerAsync(client, article, article.Picked);
        }

        // Saved after that digest: what is left of its picks says nothing about this list.
        await using (var context = db.NewContext())
        {
            context.Interests.Add(new Interest { Text = "- Invented topic", SavedAt = _now });
            await context.SaveChangesAsync(Ct);
        }

        var (_, same) = await GetAsync(client, "/interests");
        Assert.Contains("Tokama agreed with you on all 20", Text(same), StringComparison.Ordinal);
        Assert.DoesNotContain("Check my picks again", Text(same), StringComparison.Ordinal);

        await QuizSeed.InsertAsync(db, picked: 5, leftOut: 30, _now.AddHours(1), kind: "later ");
        var (_, moved) = await GetAsync(client, "/interests");
        Assert.Contains("Check my picks again", Text(moved), StringComparison.Ordinal);

        factory.Clock.Advance(TimeSpan.FromDays(31));
        var (_, deadEnd) = await GetAsync(client, "/interests");
        Assert.Contains("Its articles are too old to try changes on, and your digests have moved on.", Text(deadEnd), StringComparison.Ordinal);
        Assert.Contains("at least 5 recent picks you haven’t rated, and there are none.", Text(deadEnd), StringComparison.Ordinal);
        Assert.DoesNotContain("Check my picks again", Text(deadEnd), StringComparison.Ordinal);

        await QuizSeed.InsertAsync(db, picked: 10, leftOut: 10, factory.Clock.GetUtcNow().AddDays(-1), kind: "new ");
        var (_, old) = await GetAsync(client, "/interests");
        Assert.Contains("21 December", Text(old), StringComparison.Ordinal);
        Assert.Contains("Check my picks again", Text(old), StringComparison.Ordinal);

        var replaced = await ArticlesAsync();
        await PostAsync(client, "/interests", "Start", ("from", $"{replaced[0].QuizId}"));
        // A page of the old quiz that was still open.
        await AnswerAsync(client, replaced[0], true);

        var fresh = await ArticlesAsync();
        Assert.Equal(20, fresh.Count);
        Assert.All(fresh, a => Assert.Null(a.Answer));
    }

    [Fact]
    public async Task A_copy_of_a_rated_pick_is_not_asked_about_as_left_out()
    {
        await QuizSeed.InsertAsync(db, picked: 6, leftOut: 15, _now.AddDays(-2));
        await using (var context = db.NewContext())
        {
            var rated = await context.Picks.SingleAsync(p => p.Title == "Picked 1", Ct);
            context.PickStates.Add(new PickState { PickId = rated.Id, Rating = PickRating.WorthIt, RatedAt = _now });
            // The same story from another address, not picked: without it there are 14 left-out articles, one too few.
            var copy = await context.Items.SingleAsync(i => i.Title == "Left 1", Ct);
            copy.Title = rated.Title;
            await context.SaveChangesAsync(Ct);
        }

        await using var factory = new TokamaWebFactory(db.ConnectionString);
        using var client = factory.CreateSignedInClient();

        var (_, check) = await GetAsync(client, _quiz);

        Assert.Contains("needs 15 recent articles that Tokama left out, and there are 14.", Text(check), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Too_few_picks_show_no_card_and_say_why()
    {
        await QuizSeed.InsertAsync(db, picked: 3, leftOut: 30, _now.AddDays(-2));
        await using var factory = new TokamaWebFactory(db.ConnectionString);
        using var client = factory.CreateSignedInClient();

        var (_, interests) = await GetAsync(client, "/interests");
        var (_, check) = await GetAsync(client, _quiz);

        Assert.DoesNotContain("Check my picks", Text(interests), StringComparison.Ordinal);
        Assert.Contains("at least 5 recent picks you haven’t rated, and there are 3.", Text(check), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_quiz_outlives_the_articles_it_asks_about()
    {
        var feedId = await QuizSeed.InsertAsync(db, picked: 10, leftOut: 10, _now.AddDays(-2));
        await using var factory = new TokamaWebFactory(db.ConnectionString);
        using var client = factory.CreateSignedInClient();
        await PostAsync(client, "/interests", "Start", ("from", "0"));
        await db.EmptyAsync("subscriptions");
        await using (var pruning = await PruneHarness.CreateAsync(db))
        {
            await pruning.PruneAsync();
            pruning.Clock.Advance(TimeSpan.FromDays(100));
            await pruning.PruneAsync();
            Assert.Equal(0, await pruning.CountAsync<Item>(i => i.FeedId == feedId));
        }

        var (_, quiz) = await GetAsync(client, _quiz);
        Assert.Equal(20, quiz.QuerySelectorAll("li a.row__title").Length);
        foreach (var article in await ArticlesAsync())
        {
            await AnswerAsync(client, article, false);
        }

        var (_, result) = await GetAsync(client, _result);
        Assert.Contains("Tokama agreed with you on 10 of 20", Text(result), StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_article_shows_up_to_the_ranked_length_and_no_button_when_nothing_is_hidden()
    {
        await QuizSeed.InsertAsync(db, picked: 10, leftOut: 10, _now.AddDays(-2));
        const string Short = "A short article of an invented journal, long enough to be judged and short enough to show whole.";
        await using (var context = db.NewContext())
        {
            (await context.Items.SingleAsync(i => i.Title == "Left 1", Ct)).Text = Short;
            (await context.Items.SingleAsync(i => i.Title == "Left 2", Ct)).Text =
                string.Join(' ', Enumerable.Repeat("particular", 300));
            await context.SaveChangesAsync(Ct);
        }

        await using var factory = new TokamaWebFactory(db.ConnectionString);
        using var client = factory.CreateSignedInClient();
        await PostAsync(client, "/interests", "Start", ("from", "0"));

        var (_, quiz) = await GetAsync(client, _quiz);

        var shortRow = Row(quiz, "Left 1");
        Assert.Null(shortRow.QuerySelector("details"));
        Assert.Equal(Short, Text(shortRow.QuerySelector(".interests-check__excerpt")!));
        var full = Text(Row(quiz, "Left 2").QuerySelector("details p")!);
        Assert.InRange(full.Length, 1400, 1500);
        Assert.EndsWith("particular\u2026", full, StringComparison.Ordinal);
        // The quiz's own copy is as long, for when the item is gone.
        Assert.Equal(full, (await ArticlesAsync()).Single(a => a.Title == "Left 2").Excerpt);
    }

    [Fact]
    public async Task A_stored_short_copy_gives_way_to_the_text_of_the_item_while_it_is_there()
    {
        await QuizSeed.InsertAsync(db, picked: 10, leftOut: 10, _now.AddDays(-2));
        await using var factory = new TokamaWebFactory(db.ConnectionString);
        using var client = factory.CreateSignedInClient();
        await PostAsync(client, "/interests", "Start", ("from", "0"));
        const string Stored = "The short copy of an earlier quiz\u2026";
        await using (var context = db.NewContext())
        {
            await context.QuizArticles.ExecuteUpdateAsync(set => set.SetProperty(a => a.Excerpt, Stored), Ct);
        }

        await AnswerAsync(client, (await ArticlesAsync())[0], true);

        var (_, live) = await GetAsync(client, _quiz);
        Assert.All(live.QuerySelectorAll("li details p"), p => Assert.Equal(QuizSeed.Excerpt, Text(p)));
        Assert.Equal(20, live.QuerySelectorAll("li details").Length);
        Assert.NotNull(live.QuerySelector("#a1 button[value=yes][aria-pressed=true]"));

        await using (var context = db.NewContext())
        {
            await context.Items.ExecuteDeleteAsync(Ct);
        }

        var (_, gone) = await GetAsync(client, _quiz);
        Assert.All(gone.QuerySelectorAll(".interests-check__excerpt"), p => Assert.Equal(Stored, Text(p)));
        Assert.Empty(gone.QuerySelectorAll("details"));
        Assert.NotNull(gone.QuerySelector("#a1 button[value=yes][aria-pressed=true]"));
    }

    private static IElement Row(IElement main, string title) =>
        main.QuerySelectorAll("li").Single(li => li.QuerySelector("[id^=t]")!.TextContent == title);
}
