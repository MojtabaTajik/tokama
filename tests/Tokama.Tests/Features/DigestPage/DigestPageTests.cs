using Tokama.Features.DigestPage;
using Tokama.Shared.Data.Entities;
using Tokama.Shared.Web.Slots;
using Tokama.Tests.Infrastructure;
using Tokama.Tests.Probe;
using Tokama.Tests.SlotMisuse;

namespace Tokama.Tests.Features.DigestPage;

/// <summary>A digest with picks on <c>/today</c>, and its Earlier, Read and Not picked lists.</summary>
public sealed class DigestPageTests(TestDb db) : IClassFixture<TestDb>
{
    private static readonly DigestTab[] _threeTabs = [new("home", "Home"), new("running", "Running"), new("travel", "Travel")];

    private static DateTimeOffset Now => DigestPageSeed.Now;

    [Fact]
    public async Task A_full_digest_shows_the_picks_in_order_with_their_evidence()
    {
        var reader = await DigestPageSeed.CreateAsync(db);
        var feedA = await reader.FeedAsync();
        var feedB = await reader.FeedAsync();
        await reader.InterestsAndKeyAsync();
        var older = await reader.DigestAsync(started: Now.AddDays(-2));
        await reader.PickAsync(older, 1, "Unread from Saturday");
        var digest = await reader.DigestAsync(considered: 3, tabs: _threeTabs);
        await reader.SentAsync(digest, await reader.ItemAsync(feedA, "left out"));
        await reader.SentAsync(digest, await reader.ItemAsync(feedB, "left out too"));
        await reader.SentAsync(digest, await reader.ItemAsync(feedA, "a second from the first feed"));
        // Ranks with a gap: rank 3 was rejected.
        await reader.PickAsync(digest, 4, "Third", p =>
        {
            p.Tab = "running";
            p.Weight = PickWeight.Low;
        });
        await reader.PickAsync(digest, 1, "First", p =>
        {
            p.IsUrgent = true;
            p.IsUpdate = true;
            p.Evidence = ["one", "two", "three"];
            p.AlsoCovered =
            [
                new("Parent Desk", "t", "https://parent.example/1"),
                new("", "Only a title", "https://daily.example/2"),
                new("", "", "https://host.example/3"),
            ];
        });
        await reader.PickAsync(digest, 2, "Second", p => p.Weight = PickWeight.Med);

        var page = await reader.GetAsync();

        Assert.Equal("Monday 21 December 07:02", page.TextOf("h1"));
        Assert.Equal("The headline", page.TextOf(".page__lead"));

        Assert.Equal(["all", "home", "running", "travel", "earlier", "not-picked"], page.Tabs);
        Assert.Equal(
            ["All", "Home", "Running", "Travel", "Earlier 1 unread", "Not picked"], page.Texts("[role=tab]"));
        // The same lists, as links in the side bar of a wide window.
        Assert.Equal(["Earlier 1 unread", "Not picked"], page.Texts("[data-list]"));
        Assert.Equal(["#earlier", "#not-picked"], page.Document.QuerySelectorAll("[data-list]").Select(a => a.GetAttribute("href")));
        Assert.Equal("travel", page.Document.QuerySelector(".digest-page__tab--empty")!.GetAttribute("data-tab"));
        Assert.Equal("No picks under “Travel” in this digest.", page.TextOf("#panel-travel .digest-page__panel-note"));
        Assert.Equal(0, page.Count("#panel-home .digest-page__panel-note"));
        Assert.All(page.Tabs, key =>
        {
            var tab = page.Document.QuerySelector($"#tab-{key}")!;
            var panel = page.Document.QuerySelector($"#panel-{key}")!;
            Assert.Equal($"panel-{key}", tab.GetAttribute("aria-controls"));
            Assert.Equal($"tab-{key}", panel.GetAttribute("aria-labelledby"));
            Assert.Equal(key != "all", panel.HasAttribute("hidden"));
        });

        Assert.Equal(["First", "Second", "Third"], page.Texts("#panel-all .digest-page-pick__title"));
        // A topic's tag is left out inside its own tab.
        Assert.Equal(["Third"], page.Texts("#panel-running .digest-page-pick__title"));
        Assert.Equal(["First", "Second"], page.Texts("#panel-home .digest-page-pick__title"));
        Assert.Contains("Home", page.Texts("#panel-all .digest-page-pick__tags .chip"));
        Assert.DoesNotContain("Home", page.Texts("#panel-home .digest-page-pick__tags .chip"));

        var first = "#panel-all article:first-of-type";
        Assert.Equal(["Home", "Act now", "Update"], page.Texts($"{first} .digest-page-pick__tags .chip"));
        Assert.Contains("The Warm House, 2 h ago", page.TextOf($"{first} .digest-page-pick__meta"), StringComparison.Ordinal);
        // A source without a name goes by its host.
        Assert.Equal("Also in Parent Desk, daily.example and host.example", page.TextOf($"{first} .digest-page-pick__also"));
        Assert.Equal(1, page.Count($"{first} .chip--topic-1"));
        Assert.Equal(1, page.Count("#panel-all article:nth-of-type(3) .chip--topic-2"));

        // The rest of a pick is in its side panel: one for each pick, whatever tabs it is in.
        Assert.Equal(["First", "Second", "Third"], page.Texts(".digest-page-detail__title").Take(3));
        Assert.Equal(4, page.Count("dialog.digest-page-detail:not([open])"));
        var detail = ".digest-page-detail:first-of-type";
        Assert.Contains("A reason.", page.Texts($"{detail} .digest-page-detail__text"));
        Assert.Equal("From the article, word for word", page.TextOf($"{detail} .quote__label"));
        Assert.Equal(["“one”", "“two”", "“three”"], page.Texts($"{detail} .quote blockquote"));
        Assert.Equal(["Topic", "Source", "Interest", "Also in"], page.Texts($"{detail} dt"));
        Assert.Equal("Home energy · high", page.Texts($"{detail} dd")[2]);
        // Each other source with its article's title; what has no title is named by its host.
        var others = $"{detail} .digest-page-detail__also";
        Assert.Equal(["Parent Desk"], page.Texts($"{others} li span"));
        Assert.Equal(["t", "Only a title", "host.example"], page.Texts($"{others} li a"));
        Assert.Equal(
            ["https://parent.example/1", "https://daily.example/2", "https://host.example/3"],
            page.Document.QuerySelectorAll($"{others} li a").Select(a => a.GetAttribute("href")));
        Assert.Equal("Home energy · med", page.TextOf(".digest-page-detail:nth-of-type(2) dd:last-of-type"));

        Assert.Contains(Wording.Checked, page.Text, StringComparison.Ordinal);
        Assert.StartsWith(
            "Tokama read 3 new articles from 2 feeds and picked 3. That’s everything for today. Next digest: tomorrow at 07:00.",
            page.TextOf(".digest-page__end"), StringComparison.Ordinal);
        Assert.Contains(
            "Run one now ranks only what your feeds have published since 07:02.", page.Text, StringComparison.Ordinal);
        var form = page.Document.QuerySelector("form[action='/digests/run-now']")!;
        Assert.NotNull(form.QuerySelector("input[name=__RequestVerificationToken]"));
        Assert.NotEmpty(form.QuerySelector("input[name=drawn]")!.GetAttribute("value")!); // when the page was drawn: a press too soon after it does nothing
        Assert.False(form.QuerySelector("button")!.HasAttribute("disabled"));
    }

    [Fact]
    public async Task An_exceptional_pick_says_so_and_the_last_line_allows_for_it()
    {
        var reader = await DigestPageSeed.CreateAsync(db);
        var digest = await reader.DigestAsync();
        await reader.PickAsync(digest, 1, "Outside", p =>
        {
            p.Weight = PickWeight.Exceptional;
            p.Rule = "exceptional";
        });

        var page = await reader.GetAsync();

        Assert.Equal("Outside your interests", page.TextOf(".digest-page-detail dd:last-of-type"));
        Assert.DoesNotContain("exceptional", page.Text, StringComparison.Ordinal);
        Assert.Contains(Wording.CheckedWithExceptional, page.Text, StringComparison.Ordinal);
        Assert.DoesNotContain(Wording.Checked, page.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task One_topic_makes_no_topic_tabs_and_nothing_else_to_show_makes_no_rail()
    {
        var reader = await DigestPageSeed.CreateAsync(db);
        var digest = await reader.DigestAsync(headline: null, tabs: [new DigestTab("home", "Home")]);
        await reader.PickAsync(digest, 1, "Only");

        var alone = await reader.GetAsync();
        var older = await reader.DigestAsync(started: Now.AddDays(-1));
        await reader.PickAsync(older, 1, "Earlier one");
        var withEarlier = await reader.GetAsync();

        Assert.Empty(alone.Tabs);
        Assert.Equal(0, alone.Count("[role=tablist], [role=tabpanel], [data-list]"));
        Assert.Equal(0, alone.Count(".page__lead")); // no headline
        Assert.Equal(["all", "earlier"], withEarlier.Tabs);
    }

    [Fact]
    public async Task The_way_to_the_topics_is_a_link_beside_the_tabs_and_not_one_of_them()
    {
        var reader = await DigestPageSeed.CreateAsync(db);
        var older = await reader.DigestAsync(started: Now.AddDays(-1));
        await reader.PickAsync(older, 1, "Earlier one");
        await reader.DigestAsync(tabs: []);

        var page = await reader.GetAsync();

        var link = Assert.Single(page.Document.QuerySelectorAll(".digest-page__edit"));
        Assert.Equal("a", link.LocalName);
        Assert.Equal("/interests", link.GetAttribute("href"));
        Assert.Equal("Edit topics", link.TextContent.Trim());
        Assert.Null(link.GetAttribute("role"));
        Assert.Null(link.GetAttribute("data-tab"));
        Assert.Null(link.Closest("[role=tablist]"));
    }

    [Fact]
    public async Task A_renamed_heading_changes_only_later_digests()
    {
        var reader = await DigestPageSeed.CreateAsync(db);
        var older = await reader.DigestAsync(started: Now.AddDays(-1), tabs: [new("home", "Home"), new("running", "Running")]);
        await reader.PickAsync(older, 1, "Old");
        var newer = await reader.DigestAsync(tabs: [new("home", "House"), new("running", "Running")]);
        await reader.PickAsync(newer, 1, "New");

        var page = await reader.GetAsync();

        Assert.Equal(["House"], page.Texts("#panel-all .digest-page-pick__tags .chip"));
        Assert.Equal(["House", "Home"], page.Texts(".digest-page-detail .chip")); // the new pick, then the earlier one
    }

    [Fact]
    public async Task With_feedback_registered_the_buttons_show_what_the_reader_said()
    {
        var reader = await DigestPageSeed.CreateAsync(db);
        var feed = await reader.FeedAsync();
        var older = await reader.DigestAsync(started: Now.AddDays(-1));
        await reader.PickAsync(older, 1, "Earlier one");
        var digest = await reader.DigestAsync(considered: 1);
        var missed = await reader.ItemAsync(feed, "Missed");
        await reader.SentAsync(digest, missed);
        await reader.MissedAsync(digest, missed);
        var liked = await reader.PickAsync(digest, 1, "Liked");
        var disliked = await reader.PickAsync(digest, 2, "Disliked");
        var read = await reader.PickAsync(digest, 3, "Read one");
        await reader.StateAsync(liked, PickRating.WorthIt);
        await reader.StateAsync(disliked, PickRating.NotInterested, RatingReason.Shallow);
        await reader.StateAsync(read, read: true);
        await using var app = await TestHosts.StartWebAsync(
            db.ConnectionString, null, TestSignIn.Header, Now,
            new DigestPageFeature(), new SlotMisuseFeature(c => c.AddSlot<ProbeSlotAViewComponent>(PageSlots.TodayFeedback)));
        using var client = TestHosts.Client(app, signedIn: true);

        var page = await TodayPage.GetAsync(client);

        string Pressed(long pick) =>
            string.Join(',', page.Document.QuerySelectorAll($"#panel-all [data-pick-id='{pick}'] [aria-pressed=true]")
                .Select(b => b.GetAttribute("data-act")));
        Assert.Equal("worth_it", Pressed(liked));
        Assert.Equal("not_interested", Pressed(disliked));
        Assert.Equal("mark_read", Pressed(read));
        Assert.Equal(
            "Not interested · Shallow",
            string.Join("", page.Document.QuerySelector($"#panel-all [data-pick-id='{disliked}'] [data-act=not_interested] > span")!
                .ChildNodes.Where(n => n is not AngleSharp.Dom.IElement e || !e.HasAttribute("hidden"))
                .Select(n => n.TextContent)).Trim());
        Assert.Equal("true", page.Document.QuerySelector($"#panel-all [data-pick-id='{read}']")!.GetAttribute("data-read"));
        Assert.Equal(1, page.Count("#panel-all [data-read=true]"));
        Assert.All(page.Document.QuerySelectorAll("[data-feedback-reasons]"), r => Assert.True(r.HasAttribute("hidden")));
        Assert.Equal(2, page.Count($"[data-pick-id='{liked}'].digest-page-pick")); // in All and in its topic
        Assert.Equal(0, page.Count("article [id]"));
        Assert.Equal("true", page.Document.QuerySelector($"[data-item-id='{missed}'] button")!.GetAttribute("aria-pressed"));
        Assert.Equal(3, page.Count("#panel-earlier .digest-page-pick__actions > button"));
        Assert.Equal(4 * 3, page.Count(".digest-page-detail__actions > button"));
        Assert.Contains("press “Should have picked”", page.TextOf("#panel-not-picked .digest-page__panel-note"), StringComparison.Ordinal);
        var probe = page.Html.IndexOf("probe-slot-a", StringComparison.Ordinal);
        Assert.True(probe > page.Html.LastIndexOf("</section>", StringComparison.Ordinal));
        Assert.True(probe < page.Html.IndexOf("digest-page.js", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Earlier_holds_the_unread_picks_of_the_last_fourteen_days()
    {
        var reader = await DigestPageSeed.CreateAsync(db);
        var tooOld = await reader.DigestAsync(started: Now.AddDays(-14).AddSeconds(-1));
        await reader.PickAsync(tooOld, 1, "Too old");
        var edge = await reader.DigestAsync(started: Now.AddDays(-14));
        await reader.PickAsync(edge, 1, "At the edge");
        var saturday = await reader.DigestAsync(started: Now.AddDays(-2));
        await reader.PickAsync(saturday, 2, "Saturday second");
        await reader.PickAsync(saturday, 1, "Saturday first");
        await reader.StateAsync(await reader.PickAsync(saturday, 3, "Already read"), read: true);
        await reader.StateAsync(await reader.PickAsync(saturday, 4, "Already rated"), PickRating.WorthIt);
        var current = await reader.DigestAsync();
        await reader.PickAsync(current, 1, "Current");

        var page = await reader.GetAsync();

        Assert.Equal(["Saturday first", "Saturday second", "At the edge"], page.Texts("#panel-earlier .row__title"));
        Assert.Equal("7 December", page.Texts("#panel-earlier .digest-page__day")[^1]);
    }

    [Fact]
    public async Task An_earlier_pick_keeps_why_it_was_picked_in_its_side_panel_also_without_its_item()
    {
        var reader = await DigestPageSeed.CreateAsync(db);
        var item = await reader.ItemAsync(await reader.FeedAsync(), "The article");
        var older = await reader.DigestAsync(started: Now.AddDays(-1));
        var earlier = await reader.PickAsync(older, 1, "Earlier one", p =>
        {
            p.ItemId = item;
            p.Summary = "What it says.";
            p.Why = "You asked for it.";
            p.Evidence = ["first words", "\"second words\""];
            p.AlsoCovered = [new("Parent Desk", "t", "https://site.example/b")];
        });
        await reader.PickAsync(await reader.DigestAsync(), 1, "Current", p => p.Why = "Today.");

        async Task AssertAsync()
        {
            var page = await reader.GetAsync();

            var detail = $"dialog[data-pick-id='{earlier}']";
            Assert.Equal(1, page.Count(detail));
            Assert.Equal(["What it says.", "You asked for it."], page.Texts($"{detail} .digest-page-detail__text"));
            Assert.Equal(["“first words”", "“second words”"], page.Texts($"{detail} blockquote"));
            Assert.Equal(["Home energy · high", "Parent Desk t"], page.Texts($"{detail} dd").Skip(2));
        }

        await AssertAsync();
        await reader.SqlAsync($"DELETE FROM items WHERE id = {item}");
        await AssertAsync();

        // Without the feedback buttons the panel is still there.
        await using var off = new TokamaWebFactory(db.ConnectionString, new Dictionary<string, string?> { ["Feedback:Enabled"] = "false" });
        using var client = off.CreateSignedInClient();
        var without = await TodayPage.GetAsync(client);
        Assert.Equal(1, without.Count($"dialog[data-pick-id='{earlier}']"));
        Assert.Equal(0, without.Count("[data-act]"));
    }

    [Fact]
    public async Task Earlier_stops_at_thirty_and_read_at_a_hundred()
    {
        var reader = await DigestPageSeed.CreateAsync(db);
        var older = await reader.DigestAsync(started: Now.AddDays(-1));
        for (var rank = 1; rank <= 31; rank++)
        {
            await reader.PickAsync(older, rank, $"Unread {rank}");
        }

        for (var rank = 32; rank <= 132; rank++)
        {
            await reader.StateAsync(await reader.PickAsync(older, rank, $"Read {rank}"), read: true);
        }

        var current = await reader.DigestAsync();
        await reader.PickAsync(current, 1, "Current");

        var page = await reader.GetAsync();

        Assert.Equal(30, page.Count("#panel-earlier .row"));
        Assert.Equal(100, page.Count("#panel-read .row"));
    }

    [Fact]
    public async Task Read_shows_the_latest_word_of_the_reader_also_on_the_current_digest()
    {
        var reader = await DigestPageSeed.CreateAsync(db);
        var digest = await reader.DigestAsync();
        await reader.StateAsync(await reader.PickAsync(digest, 1, "Liked"), PickRating.WorthIt);
        var changed = await reader.PickAsync(digest, 2, "Changed");
        await reader.StateAsync(changed, PickRating.WorthIt, read: true);
        var undone = await reader.PickAsync(digest, 3, "Undone");
        await reader.StateAsync(undone, PickRating.WorthIt, read: true);
        await reader.StateAsync(await reader.PickAsync(digest, 4, "Disliked"), PickRating.NotInterested);
        await reader.SqlAsync($"UPDATE pick_states SET rating = 'not_interested', reason = 'shallow' WHERE pick_id = {changed}");
        await reader.SqlAsync($"UPDATE pick_states SET rating = NULL WHERE pick_id = {undone}");

        var page = await reader.GetAsync();

        Assert.Equal(["Liked", "Changed", "Undone", "Disliked"], page.Texts("#panel-read .row__title"));
        Assert.Equal(
            ["Worth it", "Not interested · Shallow", "Read", "Not interested"], page.Texts("#panel-read .row__end .chip"));
        Assert.Equal(1, page.Count("#panel-read .chip--ok"));
        Assert.Equal(0, page.Count("#panel-read button"));
    }

    [Fact]
    public async Task Not_picked_puts_the_close_misses_first_and_never_shows_a_score()
    {
        var reader = await DigestPageSeed.CreateAsync(db);
        var feed = await reader.FeedAsync("Gear Weekly");
        var digest = await reader.DigestAsync(considered: 8);
        var seen = Now.AddHours(-10);
        // Inserted out of order. "Tie A" and "Tie B" share a score and a time: the lower id comes first.
        foreach (var (title, score, firstSeen) in new (string, short?, DateTimeOffset)[]
        {
            ("No score", null, seen), ("Three", 3, seen), ("Four", 4, seen), ("Two", 2, seen), ("Five", 5, seen),
            ("Tie A", 1, seen), ("Tie B", 1, seen), ("Newer one", 1, seen.AddHours(1)),
        })
        {
            await reader.SentAsync(digest, await reader.ItemAsync(feed, title, firstSeen: firstSeen), score);
        }

        var picked = await reader.ItemAsync(feed, "Picked");
        await reader.SentAsync(digest, picked, 5);
        await reader.PickAsync(digest, 1, "Picked", p => p.ItemId = picked);
        await reader.SqlAsync($"UPDATE digests SET items_considered = 9 WHERE id = {digest}");

        var page = await reader.GetAsync();

        Assert.Equal(["Close misses", "Everything else"], page.Texts("#panel-not-picked h2"));
        Assert.Equal(
            ["Five", "Four", "Three", "Two", "Newer one", "Tie A", "Tie B", "No score"],
            page.Texts("#panel-not-picked .row__title"));
        Assert.Equal(2, page.Count("#panel-not-picked ul:first-of-type .row"));
        Assert.All(page.Texts("#panel-not-picked .row__meta"), row => Assert.EndsWith("Gear Weekly", row, StringComparison.Ordinal));
        Assert.Equal(1, page.Count("#panel-all article"));
    }

    [Theory]
    [InlineData("A", "Also in A")]
    [InlineData("A,B", "Also in A and B")]
    [InlineData("A,B,C", "Also in A, B and C")]
    [InlineData("A,B,C,D", "Also in A, B and 2 more")]
    [InlineData("A,B,C,D,E,F", "Also in A, B and 4 more")]
    // A source is named once, and the pick's own not again.
    [InlineData("A,The Warm House,A,B", "Also in A and B")]
    [InlineData("The Warm House", null)]
    [InlineData("", null)]
    public async Task A_card_names_the_other_sources_of_its_story(string sources, string? line)
    {
        var reader = await DigestPageSeed.CreateAsync(db);
        await reader.PickAsync(await reader.DigestAsync(), 1, "A pick", p => p.AlsoCovered =
            [.. sources.Split(',', StringSplitOptions.RemoveEmptyEntries).Select((s, i) => new AlsoCoveredLink(s, "t", $"https://other.example/{i}"))]);

        var page = await reader.GetAsync();

        Assert.Equal(line is null ? [] : [line], page.Texts("#panel-all .digest-page-pick__also"));
    }

    [Fact]
    public async Task What_a_pick_names_as_another_source_is_not_listed_as_left_out()
    {
        var reader = await DigestPageSeed.CreateAsync(db);
        var feed = await reader.FeedAsync();
        var digest = await reader.DigestAsync(considered: 3);
        var picked = await reader.ItemAsync(feed, "Picked");
        await reader.SentAsync(digest, picked);
        await reader.SentAsync(digest, await reader.ItemAsync(feed, "Told again", "https://other.example/told"));
        await reader.SentAsync(digest, await reader.ItemAsync(feed, "Another story", "https://other.example/else"));
        await reader.PickAsync(digest, 1, "Picked", p =>
        {
            p.ItemId = picked;
            p.AlsoCovered = [new("Parent Desk", "Told again", "https://other.example/told")];
        });

        var page = await reader.GetAsync();

        Assert.Equal(["Another story"], page.Texts("#panel-not-picked .row__title"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_pruned_digest_keeps_its_picks_and_drops_the_list_of_the_rest(bool all)
    {
        var reader = await DigestPageSeed.CreateAsync(db);
        var feed = await reader.FeedAsync();
        var digest = await reader.DigestAsync(considered: 2);
        var picked = await reader.ItemAsync(feed, "Picked item");
        var other = await reader.ItemAsync(feed, "Other item");
        await reader.SentAsync(digest, picked);
        await reader.SentAsync(digest, other);
        await reader.PickAsync(digest, 1, "Kept from the snapshot", p => p.ItemId = picked);
        await reader.SqlAsync($"DELETE FROM items WHERE id = {(all ? picked : other)} OR id = {other}");

        var page = await reader.GetAsync();

        Assert.DoesNotContain("not-picked", page.Tabs);
        Assert.Equal("Tokama read 2 new articles and picked 1.", page.TextOf(".digest-page__summary"));
        Assert.Equal("Kept from the snapshot", page.TextOf("#panel-all .digest-page-pick__title"));
        Assert.Equal("https://site.example/a", page.Document.QuerySelector("article h2 a")!.GetAttribute("href"));
        Assert.Contains("The Warm House", page.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Items_left_out_are_counted_and_explained_in_a_closed_fold()
    {
        var reader = await DigestPageSeed.CreateAsync(db);
        var digest = await reader.DigestAsync(considered: 400, inWindow: 612, dropped: 212);
        await reader.PickAsync(digest, 1, "A pick");

        var page = await reader.GetAsync();

        Assert.StartsWith("Tokama read 400 of 612 new articles", page.TextOf(".digest-page__summary"), StringComparison.Ordinal);
        var fold = page.Document.QuerySelector("details.disclosure")!;
        Assert.False(fold.HasAttribute("open"));
        Assert.Equal("212 new articles were left out of this digest", page.TextOf("details summary"));
        Assert.Contains(Wording.LeftOutBody(612, 400, 212), page.TextOf("details"), StringComparison.Ordinal);
        Assert.Equal(["/settings/schedule", "/feeds?sort=busy"], fold.QuerySelectorAll("a").Select(a => a.GetAttribute("href")));
        Assert.Equal("remove a feed that posts a lot", fold.QuerySelectorAll("a")[1].TextContent);
    }
}
