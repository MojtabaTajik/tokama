using Microsoft.EntityFrameworkCore;
using Microsoft.Playwright;
using Tokama.Features.Interests;
using Tokama.Features.Interests.PickQuiz;
using Tokama.Shared.Data;
using Tokama.Shared.Data.Entities;
using Tokama.Tests.Features.Digests;
using Tokama.Tests.Features.Interests.PickQuiz;
using Tokama.Tests.Infrastructure;

namespace Tokama.Tests.Design;

/// <summary>The boards of “Check my picks” and “Try it”.</summary>
public sealed partial class BoardTests
{
    private const string _check = "Check my picks and Try it";

    // The first ten are the digest's picks, the other ten it left out.
    private static readonly (string Title, string Source, string Topic)[] _articles =
    [
        ("Heat pumps in old houses: one winter of real bills", "Warm House Journal", "Home energy"),
        ("A protected lane that actually connects", "Two Wheels Weekly", "Cycling"),
        ("The night train to Vienna is back", "Sleeper Notes", "Trains"),
        ("Weeknight dal in twenty minutes", "The Kitchen Shelf", "Cooking"),
        ("What a smart thermostat saves, measured", "Warm House Journal", "Home energy"),
        ("Winter cycling without cold hands", "Two Wheels Weekly", "Cycling"),
        ("Draught proofing a sash window", "Warm House Journal", "Home energy"),
        ("Balcony herbs that survive a frost", "The Small Plot", "Gardening"),
        ("How to read a sleeper timetable", "Sleeper Notes", "Trains"),
        ("Our favourite air fryers of the year, ranked", "The Kitchen Shelf", "Cooking"),
        ("How to fix a slow puncture without taking the wheel off", "Two Wheels Weekly", "Cycling"),
        ("Insulating a solid brick wall from the inside: what went wrong", "Warm House Journal", "Home energy"),
        ("Sourdough for people who gave up on sourdough", "The Kitchen Shelf", "Cooking"),
        ("The cheapest week to book a sleeper is not the one you think", "Sleeper Notes", "Trains"),
        ("Ten gadgets every gardener needs", "The Small Plot", "Gardening"),
        ("A car review nobody asked for", "Motor Desk", "Cycling"),
        ("Celebrity kitchens we loved", "The Kitchen Shelf", "Cooking"),
        ("Sale round-up: bikes under a thousand", "Two Wheels Weekly", "Cycling"),
        ("The history of the lawn mower", "The Small Plot", "Gardening"),
        ("Airline lounges, reviewed", "Motor Desk", "Trains"),
    ];

    private const string _excerpt =
        "I kept notes for a whole season before writing this. What follows is what was tried, what it cost, what failed "
        + "and what I would do differently, with the numbers where I have them. None of it needs special tools, and most "
        + "of it can be done on a free weekend. I started with the part that was cheapest to undo, so that a mistake would cost "
        + "an afternoon and not a month. Two things surprised me. The first was how much the order of the steps matters. "
        + "The second was that the advice I had read most often was the least use in practice.";

    private static readonly string _list = CheckList("commuting, safe routes");

    private static readonly string _changedList = CheckList("commuting, safe routes, repairs");

    private static readonly int[] _picksBefore = [1, 2, 3, 4, 5, 6, 7, 8, 10, 14];

    private static readonly int[] _picksBetter = [1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 14];

    private static string CheckList(string cycling) => InterestsLayout.Write(new(
        "I live in an old house in a cold city, cycle to work and cook most nights.",
        "Gift guides, sale round-ups, anything sponsored.",
        [
            new("Home", [new("Home energy", "high", "heat pumps, insulation, real bills"), new("Cooking", "med", "weeknight recipes, technique"), new("Gardening", "low", "small city gardens")]),
            new("Getting around", [new("Cycling", "high", cycling), new("Trains", "med", "night trains in Europe, new routes")]),
        ],
        "", "", ""));

    /// <param name="answered">How many of the twenty are answered; null starts no check.</param>
    /// <param name="wanted">Whether the reader wants the article at a position.</param>
    private static Func<TestDb, Task> Check(
        int? answered, Func<int, bool>? wanted = null, int picked = 10, Func<CheckRows, Task>? then = null) => async db =>
    {
        var world = await DigestWorld.CreateAsync(db, interests: false);
        await world.InterestsAsync(CheckList("older"), _now.AddDays(-9));
        await world.InterestsAsync(_list, _now.AddDays(-8));
        await QuizSeed.InsertAsync(db, picked, leftOut: picked, _now.AddDays(-2));
        if (answered is null)
        {
            return;
        }

        await using var context = db.NewContext();
        await QuizStore.StartAsync(context, 0, _now, Ct);
        var seeded = await context.QuizArticles.OrderByDescending(a => a.Picked).ThenBy(a => a.ItemId).ToListAsync(Ct);
        context.QuizArticles.RemoveRange(seeded);
        await context.SaveChangesAsync(Ct);
        wanted ??= position => position is <= 9 or 11 or 12 or 13;
        context.QuizArticles.AddRange(seeded.Select((a, i) => new QuizArticle
        {
            QuizId = a.QuizId,
            Position = i + 1,
            ItemId = a.ItemId,
            Title = _articles[i].Title,
            Source = _articles[i].Source,
            Url = a.Url,
            PublishedAt = a.PublishedAt,
            Excerpt = _excerpt,
            Picked = i < picked,
            Topic = i < picked ? _articles[i].Topic : null,
            DigestStartedAt = a.DigestStartedAt,
            Answer = i < answered ? wanted(i + 1) : null,
        }));
        await context.SaveChangesAsync(Ct);
        // The page takes its excerpts from the items again.
        await context.Items.ExecuteUpdateAsync(u => u.SetProperty(i => i.Text, _excerpt), Ct);
        if (then is not null)
        {
            await then(new CheckRows(
                context, world, await context.Quizzes.Select(q => q.Id).SingleAsync(Ct), await context.Interests.MaxAsync(i => i.Id, Ct)));
        }
    };

    private sealed record CheckRows(TokamaDbContext Db, DigestWorld World, long Quiz, long List)
    {
        public async Task<InterestTry> TryAsync(string text, long? baseline, int[] picks, string? failed = null, bool closed = false)
        {
            var run = new InterestTry
            {
                QuizId = Quiz,
                Text = text,
                BaseId = List,
                BaselineId = baseline,
                Status = failed is null ? TryStatus.Ok : TryStatus.Failed,
                ErrorKind = failed,
                Picks = [.. picks.Select(p => new TryPick(p, _articles[p - 1].Topic))],
                CreatedAt = closed ? _now.AddMinutes(-30) : _now,
                CalledAt = failed is null ? _now : null,
                ClosedAt = closed ? _now : null,
                CostUsd = 0.06m,
                Provider = "anthropic",
                Model = DigestWorld.Model,
            };
            Db.InterestTries.Add(run);
            await Db.SaveChangesAsync(Ct);
            return run;
        }
    }

    // A check with a tried change of the list; without picks and a failure, only the run of the list as it was.
    private static Func<TestDb, Task> Tried(int[]? picks = null, string? failed = null, int earlier = 0) => Check(20, then: async rows =>
    {
        var before = await rows.TryAsync(_list, null, _picksBefore);
        for (var i = 0; i < earlier; i++)
        {
            await rows.TryAsync($"{_changedList}\n{i}", before.Id, _picksBefore, closed: true);
        }

        if (picks is not null || failed is not null)
        {
            await rows.TryAsync(_changedList, before.Id, picks ?? [], failed);
        }
    });

    private const string _try = ".interests__actions button:has-text('Try it')";

    private static async Task ChangeAndTry(IPage page)
    {
        await page.Locator("#tab-2-topic-1-details").FillAsync("commuting, safe routes, repairs");
        await page.Locator(_try).ClickAsync();
    }

    private static Scene[] CheckScenes()
    {
        Scene Card(Func<TestDb, Task> seed, string name, string title) => new(_check, seed, Plain(name, title, "/interests", ".interests-check, .card, .notice"));
        return
        [
            Card(Check(null), "check-offer", "The card on Interests once a check is possible"),
            new(_check, Check(12),
                Plain("check-left-halfway", "Left halfway", "/interests", "text=Carry on"),
                Plain("check-quiz", "The check, 12 of 20 answered", "/interests/check"),
                Pressed("check-article", "One article open", "/interests/check", "summary.interests-check__toggle", "details[open]")),
            new(_check, Check(null, picked: 3), Plain("check-too-few", "Too few picks for a check", "/interests/check")),
            new(_check, Check(20), Plain("check-result", "The result", "/interests/check?result=true")),
            new(_check, Check(20, position => position is > 8 and <= 17), Plain("check-result-poor", "A poor result", "/interests/check?result=true")),
            new(_check, Check(20, position => position <= 10), Plain("check-result-perfect", "A result without a miss", "/interests/check?result=true")),
            Card(Check(20), "try-before", "Before a try, with the button and its price"),
            new(_check, Check(20), new Board("try-running", "While a try runs", "/interests", ChangeAndTry, "text=Trying your changes")),
            Card(Tried(_picksBetter), "try-better", "A try: better"),
            Card(Tried([3, 4, 5, 6, 7, 8, 10, 14, 15]), "try-worse", "A try: worse"),
            Card(Tried(failed: "ai_overloaded"), "try-failed", "The try did not run"),
            Card(Tried(failed: "key_invalid"), "try-key-refused", "The key is refused"),
            new(_check, Tried(earlier: 10), new Board("try-limit", "The limit of 24 hours is reached", "/interests", ChangeAndTry, "text=that limit is reached")),
            new(_check, Check(20), Pressed("try-nothing", "Nothing to try yet", "/interests", _try, "text=Nothing to try yet")),
        ];
    }
}
