using Microsoft.EntityFrameworkCore;
using Tokama.Features.Interests;
using Tokama.Shared.Data.Entities;
using Tokama.Tests.Features.Icons;
using Tokama.Tests.Infrastructure;
using DigestRow = Tokama.Shared.Data.Entities.Digest;

namespace Tokama.Tests.Features.DigestPage;

/// <summary>
/// Rows for the visual review of <c>/today</c> (see <see cref="ReviewHost"/>), with the sample texts of the board.
/// Only for a named state (<c>ReviewHost</c> reads it from <c>TOKAMA_REVIEW_TODAY</c>), because it replaces the feeds the owner follows, which
/// <c>/feeds</c> reviews: <c>full</c>, <c>first-run</c>, <c>running</c>, <c>failed-key</c>,
/// <c>failed-busy</c>, <c>waiting</c>, <c>nothing-new</c>, <c>no-picks</c>, <c>left-out</c>, <c>feed-failing</c>, and
/// <c>kept-nothing-new</c>, <c>kept-failed-busy</c>, <c>kept-failed-key</c>, <c>kept-no-picks</c>: yesterday's digest under a
/// newer run that made none. <c>offer</c> is <c>full</c> with three off-topic ratings, so that the card that offers to lower a topic shows.
/// </summary>
internal static class DigestPageReviewData
{
    private static readonly DateTimeOffset _now = new(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset _morning = new(2026, 12, 21, 6, 1, 0, TimeSpan.Zero);

    public static async Task InsertAsync(string connectionString, string? state)
    {
        if (state is null)
        {
            return;
        }

        await using var db = new TestContexts(connectionString).CreateDbContext();
        var ct = CancellationToken.None;
        await db.Subscriptions.ExecuteDeleteAsync(ct);
        await db.Schedules.ExecuteDeleteAsync(ct);
        db.Schedules.Add(new Schedule
        {
            TimeZone = "Europe/Amsterdam",
            Days = [1, 2, 3, 4, 5, 6, 7],
            Times = [new TimeOnly(7, 0)],
            NextDueAt = new DateTimeOffset(2026, 12, 22, 6, 0, 0, TimeSpan.Zero),
            RunNowAt = state == "waiting" ? _now.AddMinutes(-10) : null,
            UpdatedAt = _now,
        });

        string[] sources =
            ["Consumer Notes", "The Warm House", "Slow Miles", "Kitchen Bench", "Paper Trail", "Gear Weekly", "Parent Desk", "The Daily Fix"];
        var feeds = sources.Select((title, i) => new Feed
        {
            Url = $"https://review-{i}.example/feed",
            Title = title,
            Status = state == "feed-failing" && i >= 6 ? FeedStatus.Failing : FeedStatus.Active,
            NextFetchAt = _now.AddDays(1),
            FetchInterval = TimeSpan.FromHours(1),
            CreatedAt = _now.AddDays(-60),
        }).ToList();
        db.Feeds.AddRange(feeds);
        await db.SaveChangesAsync(ct);
        db.Subscriptions.AddRange(feeds.Select(f => new Subscription { FeedId = f.Id, CreatedAt = _now }));
        // The Warm House, Slow Miles and Kitchen Bench have icons; the others show their letter.
        db.FeedIcons.AddRange(Enumerable.Range(0, 3).Select(i => ReviewIcons.For(feeds[i + 1].Id, i, _now)));
        await db.SaveChangesAsync(ct);

        // A key and interests, so that each state shows its own page and not the notice for what is missing.
        db.Interests.Add(new Interest
        {
            SavedAt = _now.AddDays(-2),
            Text = InterestsLayout.Write(new(
                "I fix up an old house and run at weekends.", "",
                [new("Home", [new("Home energy", "med", "what changes the bill"), new("Product recalls", "high", "")])], "", "", "")),
        });
        if (!await db.ApiKeys.AnyAsync(ct)) // ApiKeyReviewData may have added it
        {
            var refused = state.EndsWith("failed-key", StringComparison.Ordinal);
            db.ApiKeys.Add(new ApiKey
            {
                Provider = "anthropic",
                Model = "claude-sonnet-5-6",
                Ciphertext = [1],
                Last4 = "4f2a",
                Status = refused ? ApiKeyStatus.Invalid : ApiKeyStatus.Valid,
                InvalidReason = refused ? ApiKeyInvalidReason.Refused : null,
                CheckedAt = _now.AddDays(-60),
                UpdatedAt = _now.AddDays(-60),
            });
        }

        await db.SaveChangesAsync(ct);

        if (state == "first-run")
        {
            return;
        }

        DigestTab[] tabs =
            [new("home", "Home"), new("running", "Running"), new("cooking", "Cooking"), new("books", "Books"), new("travel", "Travel")];

        DigestRow Digest(DateTimeOffset started, DigestStatus status = DigestStatus.Ok, string? kind = null) => new()
        {
            Status = status,
            ErrorKind = kind,
            Trigger = DigestTrigger.Schedule,
            WindowStart = started.AddDays(-1),
            WindowEnd = started,
            StartedAt = started,
            FinishedAt = status == DigestStatus.Running ? null : started.AddMinutes(1),
            Tabs = [.. tabs],
        };

        Pick Pick(DigestRow digest, int rank, string tab, string source, string title) => new()
        {
            DigestId = digest.Id,
            Rank = (short)rank,
            Tab = tab,
            Rule = "Home energy",
            Weight = PickWeight.Med,
            Title = title,
            SourceTitle = source,
            Url = "https://example.com/",
            PublishedAt = _now.AddHours(-2 - rank * 3),
            Summary = "The article sets out what changed, who it applies to and what it costs, with the dates that matter.",
            Why = "It is about something on your list, and there is a date on it.",
            Evidence = ["the change applies from the first of February"],
        };

        // Earlier days: four unread and four read.
        (int DaysAgo, string Tab, string Source, string Title)[] earlier =
        [
            (2, "home", "The Warm House", "Loft insulation grants reopen in January: who qualifies"),
            (3, "running", "Slow Miles", "Why your easy runs are probably too fast"),
            (4, "cooking", "Kitchen Bench", "A baker’s notes on rye starters: what the flour, the water and the temperature of the kitchen each change, week by week"),
            (9, "books", "Paper Trail", "The best translated novels of the year, by the people who translated them"),
        ];
        (string Source, string Title, PickRating? Rating, RatingReason? Reason)[] read =
        [
            ("The Warm House", "What a year of heat-pump bills looks like in a 1930s house", PickRating.WorthIt, null),
            ("Gear Weekly", "Ten gadgets every runner needs this winter", PickRating.NotInterested, RatingReason.Shallow),
            ("Kitchen Bench", "How to read a nutrition label in thirty seconds", null, null),
            ("Paper Trail", "The quiet return of the neighbourhood bookshop", PickRating.WorthIt, null),
        ];
        string[] earlierSummaries =
        [
            "The insulation grant opens again in January. Lofts built before 1990 come first.",
            "A coach explains why most easy runs are too fast, and how to check your pace without a watch.",
            "A baker compares flour, water and room temperature over six weeks of rye starters.",
            "Translators name the novels they worked on or wished they had, with a line about each.",
        ];
        string[] readSummaries =
        [
            "Twelve months of bills before and after a heat pump, month by month.",
            "A list of ten things to buy, most of them for runners who have everything.",
            "Which three lines of a label tell you most, and which you can skip.",
            "Small bookshops are opening again, and their owners explain why.",
        ];
        foreach (var (row, i) in earlier.Select((row, i) => (row, i)))
        {
            var digest = Digest(_morning.AddDays(-row.DaysAgo));
            db.Digests.Add(digest);
            await db.SaveChangesAsync(ct);
            var unread = Pick(digest, 1, row.Tab, row.Source, row.Title);
            if (i == 0)
            {
                unread.Evidence = [.. unread.Evidence, "households that applied last year have to apply again"];
                unread.AlsoCovered =
                [
                    new("Parent Desk", "Grant rules change for households that applied last year", "https://example.com/1"),
                    new("The Daily Fix", "Who has to apply for the grant again", "https://example.com/2"),
                ];

                // Its article is still there, so the row has its feed's icon.
                var article = new Item
                {
                    FeedId = feeds[1].Id,
                    Guid = "earlier-0",
                    Title = row.Title,
                    Text = "text",
                    PublishedAt = digest.StartedAt,
                    FirstSeenAt = digest.StartedAt,
                    ContentHash = [1],
                };
                db.Items.Add(article);
                await db.SaveChangesAsync(ct);
                unread.ItemId = article.Id;
            }

            unread.Summary = earlierSummaries[i];
            db.Picks.Add(unread);
            var done = Pick(digest, 2, "home", read[i].Source, read[i].Title);
            done.Summary = readSummaries[i];
            db.Picks.Add(done);
            await db.SaveChangesAsync(ct);
            db.PickStates.Add(new PickState { PickId = done.Id, Rating = read[i].Rating, Reason = read[i].Reason, ReadAt = _now });
            await db.SaveChangesAsync(ct);
        }

        var kept = state.StartsWith("kept-", StringComparison.Ordinal);
        var latest = state switch
        {
            "running" => Digest(_now.AddMinutes(-1), DigestStatus.Running),
            "failed-key" => Digest(_morning, DigestStatus.Failed, "key_invalid"),
            "failed-busy" => Digest(_morning, DigestStatus.Failed, "ai_overloaded"),
            "nothing-new" => Digest(_morning, DigestStatus.Skipped, "no_new_items"),
            _ when kept => Digest(_morning.AddDays(-1)),
            _ => Digest(_morning),
        };
        db.Digests.Add(latest);
        await db.SaveChangesAsync(ct);
        if (latest.Status != DigestStatus.Ok)
        {
            await db.SaveChangesAsync(ct);
            return;
        }

        latest.Headline = "A recall to check before tonight. The rest can wait for coffee.";
        var noPicks = state is "no-picks" or "kept-no-picks";
        var considered = state == "left-out" ? 400 : noPicks ? 38 : 86;
        var picked = noPicks ? 0 : 7;
        latest.ItemsConsidered = considered;
        latest.ItemsDropped = state == "left-out" ? 212 : 0;
        latest.ItemsInWindow = considered + latest.ItemsDropped;

        string[] missTitles =
        [
            "Smart thermostats compared: the 2027 line-up", "A weekend loaf for people who don’t have a weekend",
            "Five trails to run before spring", "Publisher announces a new imprint for short fiction, with four books a year and an open call for first collections", "Kitchen knife sale round-up",
        ];
        if (kept)
        {
            db.Digests.Add(state switch
            {
                "kept-failed-busy" => Digest(_morning, DigestStatus.Failed, "ai_overloaded"),
                "kept-failed-key" => Digest(_morning, DigestStatus.Failed, "key_invalid"),
                _ => Digest(_morning, DigestStatus.Skipped, "no_new_items"),
            });
        }

        var items = Enumerable.Range(0, considered).Select(i => new Item
        {
            FeedId = feeds[i % feeds.Count].Id,
            Guid = $"today-{i}",
            Url = "https://example.com/",
            Title = missTitles[i % missTitles.Length],
            Text = "text",
            PublishedAt = _morning.AddMinutes(-i - 10),
            FirstSeenAt = _morning.AddMinutes(-i - 10),
            ContentHash = [1],
        }).ToList();
        db.Items.AddRange(items);
        await db.SaveChangesAsync(ct);
        db.DigestItems.AddRange(items.Select((item, i) => new DigestItem
        {
            DigestId = latest.Id,
            ItemId = item.Id,
            Score = (short)(i < picked + 2 ? 4 : 2),
        }));
        await db.SaveChangesAsync(ct);
        if (picked == 0)
        {
            return;
        }

        var picks = new[]
        {
            Pick(latest, 1, "home", "Consumer Notes", "Recall: two popular baby monitors can overheat while charging"),
            Pick(latest, 2, "running", "Slow Miles", "A winter base plan that does not wreck your knees"),
            Pick(latest, 3, "home", "The Warm House", "The heat-pump subsidy changes in February"),
            Pick(latest, 4, "cooking", "Kitchen Bench", "Stock in a pressure cooker, timed properly"),
            Pick(latest, 5, "home", "The Daily Fix", "Your thermostat’s schedule is probably wrong for winter"),
            Pick(latest, 6, "books", "Paper Trail", "A second novel worth the eight-year wait"),
            Pick(latest, 7, "running", "Slow Miles", "Shoe foam ages on the shelf too"),
        };
        for (var i = 0; i < picks.Length; i++)
        {
            picks[i].ItemId = items[i].Id;
            items[i].FeedId = feeds.Single(f => f.Title == picks[i].SourceTitle).Id; // the row shows this feed's icon
        }

        var first = picks[0];
        first.IsUrgent = true;
        first.Weight = PickWeight.High;
        first.Rule = "Product recalls";
        first.Summary = "The maker is recalling two models sold since March after eleven reports of the charging base overheating. "
            + "The notice lists the model numbers and how to get a free replacement base.";
        first.Why = "You asked for recalls on things you might own, and one of these is the best-selling model. Check yours before tonight.";
        first.Evidence = ["stop using the charging base immediately and unplug it", "replacement bases ship free within two weeks"];
        first.AlsoCovered =
        [
            new("Parent Desk", "Two baby monitors recalled over charging bases that overheat", "https://example.com/1"),
            new("The Daily Fix", "Baby monitor recall: check your model number", "https://example.com/2"),
            new("Home Ledger", "Space heaters recalled after reports of melted plugs", "https://example.com/3"),
        ];
        picks[1].AlsoCovered = [new("Trail Notes", "Base building through the winter, week by week", "https://example.com/4")];
        // Six, so that the card counts the rest, with names as long as feeds have them.
        picks[2].AlsoCovered =
        [
            new("The Renovation and Energy Efficiency Quarterly", "Heat-pump grant: new rates from February", "https://example.com/5"),
            new("Municipal Bulletin of Public Works and Housing", "What the February change means for your application", "https://example.com/6"),
            new("Grant Watch", "Subsidy rules updated", "https://example.com/7"),
            new("Ledger Post", "Heat pumps: who can apply again", "https://example.com/8"),
            new("Kid Gear Weekly", "A warmer house for less", "https://example.com/9"),
            new("Home Ledger", "The heat-pump subsidy, explained", "https://example.com/10"),
        ];
        (string Rule, string Summary, string Why, string Quote)[] texts =
        [
            ("Marathon training", "A twelve-week plan that adds distance in small steps and keeps one week in four easy, with the signs that mean you should stop.",
                "You follow training plans, and this one is made for winter roads.", "add no more than a tenth to the week before"),
            ("Home energy", "The grant for a new heat pump goes up in February, and homes that were turned down last year can apply again.",
                "You asked for what changes the bill, and this one has a date.", "the new rate applies from the first of February"),
            ("Bread and cooking", "Brown the bones first, cook for ninety minutes, then let the pressure fall by itself for a clear stock.",
                "You prefer technique to recipes, and this explains each step.", "never open the valve early"),
            ("Home energy", "Most schedules heat the house an hour before anyone needs it. Moving two times saves more than lowering the dial.",
                "It is a change to your heating that costs nothing.", "start the heating thirty minutes later than you think"),
            ("Books", "The new novel follows one family through a single summer, and the reviewer says the last third is the best thing the author has written.",
                "You read translated fiction, and this one took eight years.", "worth every one of the eight years"),
            ("Marathon training", "Foam in running shoes hardens with age, even in a box. The test compares new, stored and worn pairs.",
                "It saves you from buying shoes too far ahead.", "after two years on a shelf the foam had lost a tenth"),
        ];
        for (var i = 1; i < picks.Length; i++)
        {
            var (rule, summary, why, quote) = texts[i - 1];
            (picks[i].Rule, picks[i].Summary, picks[i].Why, picks[i].Evidence) = (rule, summary, why, [quote]);
        }

        if (state == "offer")
        {
            // The offer to lower a topic needs three off-topic picks of one topic.
            picks[2].Rule = picks[3].Rule = picks[5].Rule = "Home energy";
        }

        picks[2].IsUpdate = true;
        picks[4].Weight = PickWeight.Exceptional;
        picks[4].Rule = "exceptional";
        picks[4].Tab = "other";
        latest.Tabs = [.. tabs, new("other", "Other")];
        db.Picks.AddRange(picks);
        await db.SaveChangesAsync(ct);
        if (state == "offer")
        {
            foreach (var pick in new[] { picks[2], picks[3], picks[5] })
            {
                db.PickStates.Add(new PickState
                {
                    PickId = pick.Id,
                    Rating = PickRating.NotInterested,
                    Reason = RatingReason.OffTopic,
                    RatedAt = _now,
                    ReadAt = _now,
                });
            }
        }
        else
        {
            db.PickStates.Add(new PickState { PickId = picks[1].Id, Rating = PickRating.WorthIt, RatedAt = _now, ReadAt = _now });
        }
        db.MissedPicks.Add(new MissedPick { DigestId = latest.Id, ItemId = items[picked + 1].Id, CreatedAt = _now });
        await db.SaveChangesAsync(ct);
    }
}
