using System.Data.Common;
using System.Net;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Tokama.Shared.Data;
using Tokama.Shared.Data.Entities;
using Tokama.Tests.Features.DigestPage;
using Tokama.Tests.Infrastructure;

namespace Tokama.Tests.Features.Feedback;

/// <summary><c>POST /api/feedback</c> on the real web host: the answer, and what the database holds after it.</summary>
public sealed class FeedbackEndpointTests(TestDb db) : IClassFixture<TestDb>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A reader's own client with its antiforgery token, as the script on <c>/today</c> holds them.</summary>
    private sealed record Sender(HttpClient Client, string Token)
    {
        public static async Task<Sender> CreateAsync(TokamaWebFactory factory, DigestPageSeed reader)
        {
            var client = factory.CreateSignedInClient();
            return new Sender(client, await SignInTestClient.AntiforgeryTokenAsync(client, "/today"));
        }

        public async Task<HttpStatusCode> PostAsync(
            string body, string? site = "same-origin", string? requestedWith = "tokama", bool token = true, string? origin = null)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/api/feedback")
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            };
            if (origin is not null)
            {
                request.Headers.Add("Origin", origin);
            }

            if (site is not null)
            {
                request.Headers.Add("Sec-Fetch-Site", site);
            }

            if (requestedWith is not null)
            {
                request.Headers.Add("X-Requested-With", requestedWith);
            }

            if (token)
            {
                request.Headers.Add("RequestVerificationToken", Token);
            }

            using var response = await Client.SendAsync(request, Ct);
            // /api answers with a status and no body, also signed out (401) and without a token (400).
            Assert.Equal("", await response.Content.ReadAsStringAsync(Ct));
            return response.StatusCode;
        }
    }

    /// <summary>One reader with a digest: a pick, and a second article that was sent to the model and not picked.</summary>
    private sealed record World(DigestPageSeed Reader, long Digest, long Pick, long PickedItem, long Missed)
    {
        public static async Task<World> CreateAsync(TestDb db)
        {
            var reader = await DigestPageSeed.CreateAsync(db);
            var feed = await reader.FeedAsync();
            var digest = await reader.DigestAsync(considered: 2);
            var picked = await reader.ItemAsync(feed, "Picked");
            var missed = await reader.ItemAsync(feed, "Missed");
            await reader.SentAsync(digest, picked);
            await reader.SentAsync(digest, missed);
            var pick = await reader.PickAsync(digest, 1, "Picked", p => p.ItemId = picked);
            return new World(reader, digest, pick, picked, missed);
        }

        public string Rate(string action, string? reason = null) =>
            reason is null
                ? $$"""{"pickId":{{Pick}},"action":"{{action}}"}"""
                : $$"""{"pickId":{{Pick}},"action":"{{action}}","reason":"{{reason}}"}""";

        public string Miss(long item, string action = "should_have_picked") =>
            $$"""{"digestId":{{Digest}},"itemId":{{item}},"action":"{{action}}"}""";
    }

    private async Task<PickState?> StateAsync(long pick)
    {
        await using var context = db.NewContext();
        return await context.PickStates.SingleOrDefaultAsync(s => s.PickId == pick, Ct);
    }

    private async Task<List<FeedbackEvent>> EventsAsync(World world)
    {
        await using var context = db.NewContext();
        return await context.FeedbackEvents.OrderBy(e => e.Id).ToListAsync(Ct);
    }

    private async Task<int> MissesAsync(World world)
    {
        await using var context = db.NewContext();
        return await context.MissedPicks.CountAsync(m => m.DigestId == world.Digest, Ct);
    }

    private async Task AssertNothingWrittenAsync(World world)
    {
        Assert.Null(await StateAsync(world.Pick));
        Assert.Empty(await EventsAsync(world));
        Assert.Equal(0, await MissesAsync(world));
    }

    [Theory]
    [InlineData("""{"pickId":PICK,"action":"nope"}""")]
    [InlineData("""{"pickId":PICK}""")]
    [InlineData("""{"pickId":PICK,"action":"not_interested"}""")]
    [InlineData("""{"pickId":PICK,"action":"not_interested","reason":"boring"}""")]
    [InlineData("""{"pickId":PICK,"action":"not_interested","reason":"off_topic"}""")]
    [InlineData("""{"pickId":PICK,"action":"worth_it","reason":"shallow"}""")]
    [InlineData("""{"pickId":PICK,"action":"mark_unread","reason":"shallow"}""")]
    [InlineData("""{"pickId":PICK,"action":"worth_it","reason":"boring"}""")]
    [InlineData("""{"pickId":PICK,"action":"should_have_picked"}""")]
    [InlineData("""{"digestId":DIGEST,"itemId":ITEM,"action":"worth_it"}""")]
    [InlineData("""{"digestId":DIGEST,"itemId":ITEM,"action":"should_have_picked","reason":"shallow"}""")]
    [InlineData("""{"digestId":DIGEST,"action":"should_have_picked"}""")]
    [InlineData("""{"pickId":PICK,"digestId":DIGEST,"action":"worth_it"}""")]
    [InlineData("""{"pickId":PICK,"action":"worth_it","title":"text"}""")]
    [InlineData("""{"pickId":"PICK","action":"worth_it"}""")]
    [InlineData("""{"pickId":PICK,"action":""")]
    [InlineData("null")]
    public async Task A_body_that_is_not_one_answer_is_refused(string body)
    {
        var world = await World.CreateAsync(db);
        await using var factory = new TokamaWebFactory(db.ConnectionString);
        var sender = await Sender.CreateAsync(factory, world.Reader);

        var status = await sender.PostAsync(body
            .Replace("PICK", $"{world.Pick}", StringComparison.Ordinal)
            .Replace("DIGEST", $"{world.Digest}", StringComparison.Ordinal)
            .Replace("ITEM", $"{world.Missed}", StringComparison.Ordinal));

        Assert.Equal(HttpStatusCode.BadRequest, status);
        await AssertNothingWrittenAsync(world);
    }

    [Fact]
    public async Task Ids_that_do_not_exist_or_do_not_belong_together_are_not_found()
    {
        var world = await World.CreateAsync(db);
        var unsent = await world.Reader.ItemAsync(await world.Reader.FeedAsync(), "Never sent");
        await using var factory = new TokamaWebFactory(db.ConnectionString);
        var sender = await Sender.CreateAsync(factory, world.Reader);

        string[] bodies =
        [
            // An item that exists and was not sent to this digest.
            world.Miss(unsent),
            $$"""{"pickId":999999999,"action":"worth_it"}""",
            """{"digestId":999999999,"itemId":999999999,"action":"should_have_picked"}""",
        ];
        foreach (var body in bodies)
        {
            Assert.Equal(HttpStatusCode.NotFound, await sender.PostAsync(body));
        }

        await AssertNothingWrittenAsync(world);
    }

    [Fact]
    public async Task Unread_takes_the_time_away_and_a_later_read_stores_the_new_one()
    {
        var world = await World.CreateAsync(db);
        await using var factory = new TokamaWebFactory(db.ConnectionString);
        var sender = await Sender.CreateAsync(factory, world.Reader);
        var first = factory.Clock.GetUtcNow();

        Assert.Equal(HttpStatusCode.NoContent, await sender.PostAsync(world.Rate("mark_read")));
        Assert.Equal(first, (await StateAsync(world.Pick))!.ReadAt);
        factory.Clock.Advance(TimeSpan.FromMinutes(5));
        Assert.Equal(HttpStatusCode.NoContent, await sender.PostAsync(world.Rate("mark_unread")));
        Assert.Null((await StateAsync(world.Pick))!.ReadAt);
        Assert.Equal(HttpStatusCode.NoContent, await sender.PostAsync(world.Rate("mark_read")));
        Assert.Equal(first.AddMinutes(5), (await StateAsync(world.Pick))!.ReadAt);

        Assert.Equal(
            [FeedbackAction.MarkRead, FeedbackAction.MarkUnread, FeedbackAction.MarkRead],
            (await EventsAsync(world)).Select(e => e.Action));
    }

    [Fact]
    public async Task Unread_keeps_the_rating_and_creates_no_state()
    {
        var world = await World.CreateAsync(db);
        var untouched = await world.Reader.PickAsync(world.Digest, 2, "Untouched");
        await using var factory = new TokamaWebFactory(db.ConnectionString);
        var sender = await Sender.CreateAsync(factory, world.Reader);
        Assert.Equal(HttpStatusCode.NoContent, await sender.PostAsync(world.Rate("not_interested", "shallow")));
        var rated = (await StateAsync(world.Pick))!;

        Assert.Equal(HttpStatusCode.NoContent, await sender.PostAsync(world.Rate("mark_unread")));
        Assert.Equal(HttpStatusCode.NoContent, await sender.PostAsync((world with { Pick = untouched }).Rate("mark_unread")));

        var state = (await StateAsync(world.Pick))!;
        Assert.Equal((rated.Rating, rated.Reason, rated.RatedAt, (DateTimeOffset?)null), (state.Rating, state.Reason, state.RatedAt, state.ReadAt));
        Assert.Null(await StateAsync(untouched));
    }

    [Fact]
    public async Task After_a_reload_an_earlier_pick_set_back_is_in_Earlier_again_unless_it_is_rated()
    {
        var reader = await DigestPageSeed.CreateAsync(db);
        var older = await reader.DigestAsync(started: DigestPageSeed.Now.AddDays(-1));
        var plain = await reader.PickAsync(older, 1, "Plain one");
        var rated = await reader.PickAsync(older, 2, "Rated one");
        await reader.DigestAsync();
        await reader.StateAsync(plain, read: true);
        await reader.StateAsync(rated, PickRating.WorthIt, read: true);
        await using var factory = new TokamaWebFactory(db.ConnectionString, clockStart: DigestPageSeed.Now);
        var sender = await Sender.CreateAsync(factory, reader);

        foreach (var pick in new[] { plain, rated })
        {
            Assert.Equal(HttpStatusCode.NoContent, await sender.PostAsync($$"""{"pickId":{{pick}},"action":"mark_unread"}"""));
        }

        var page = await TodayPage.GetAsync(sender.Client, "/today");
        Assert.Equal([$"{plain}"], page.Document.QuerySelectorAll("#panel-earlier [data-pick-id]").Select(e => e.GetAttribute("data-pick-id")));
        Assert.Contains("1", page.TextOf("#tab-earlier"), StringComparison.Ordinal);
        Assert.Contains("Rated one", page.TextOf("#panel-read"), StringComparison.Ordinal);
        Assert.Contains("Worth it", page.TextOf("#panel-read"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_latest_rating_wins_and_undo_keeps_the_article_read()
    {
        var world = await World.CreateAsync(db);
        await using var factory = new TokamaWebFactory(db.ConnectionString);
        var sender = await Sender.CreateAsync(factory, world.Reader);
        var first = factory.Clock.GetUtcNow();
        var second = first.AddMinutes(5);

        Assert.Equal(HttpStatusCode.NoContent, await sender.PostAsync(world.Rate("worth_it")));
        var liked = await StateAsync(world.Pick);
        factory.Clock.Advance(TimeSpan.FromMinutes(5));
        Assert.Equal(HttpStatusCode.NoContent, await sender.PostAsync(world.Rate("not_interested", "already-knew")));
        var disliked = await StateAsync(world.Pick);
        Assert.Equal(HttpStatusCode.NoContent, await sender.PostAsync(world.Rate("undo")));
        var undone = await StateAsync(world.Pick);

        static (PickRating? Rating, RatingReason? Reason, DateTimeOffset? RatedAt, DateTimeOffset? ReadAt) Columns(PickState? s) =>
            (s!.Rating, s.Reason, s.RatedAt, s.ReadAt);
        Assert.Equal((PickRating.WorthIt, null, first, first), Columns(liked));
        Assert.Equal((PickRating.NotInterested, RatingReason.AlreadyKnew, second, first), Columns(disliked));
        Assert.Equal((null, null, null, first), Columns(undone));
        Assert.Equal(
            [
                (world.Digest, world.Pick, FeedbackAction.WorthIt, null, first),
                (world.Digest, world.Pick, FeedbackAction.NotInterested, RatingReason.AlreadyKnew, second),
                (world.Digest, world.Pick, FeedbackAction.Undo, null, second),
            ],
            (await EventsAsync(world)).Select(e => (e.DigestId, e.PickId!.Value, e.Action, e.Reason, e.CreatedAt)));
    }

    [Theory]
    [InlineData("off-topic", RatingReason.OffTopic)]
    [InlineData("shallow", RatingReason.Shallow)]
    [InlineData("duplicate", RatingReason.Duplicate)]
    public async Task Each_reason_is_stored_as_itself(string wire, RatingReason reason)
    {
        var world = await World.CreateAsync(db);
        await using var factory = new TokamaWebFactory(db.ConnectionString);
        var sender = await Sender.CreateAsync(factory, world.Reader);

        Assert.Equal(HttpStatusCode.NoContent, await sender.PostAsync(world.Rate("not_interested", wire)));

        Assert.Equal(reason, (await StateAsync(world.Pick))!.Reason);
    }

    [Fact]
    public async Task Reading_sets_the_time_once_and_undoing_nothing_leaves_no_row()
    {
        var world = await World.CreateAsync(db);
        var older = await world.Reader.DigestAsync(started: DigestPageSeed.Now.AddDays(-3));
        var earlier = await world.Reader.PickAsync(older, 1, "Earlier");
        await using var factory = new TokamaWebFactory(db.ConnectionString);
        var sender = await Sender.CreateAsync(factory, world.Reader);
        var first = factory.Clock.GetUtcNow();

        Assert.Equal(HttpStatusCode.NoContent, await sender.PostAsync(world.Rate("undo")));
        Assert.Null(await StateAsync(world.Pick));
        Assert.Equal(HttpStatusCode.NoContent, await sender.PostAsync(world.Rate("click")));
        factory.Clock.Advance(TimeSpan.FromMinutes(5));
        Assert.Equal(HttpStatusCode.NoContent, await sender.PostAsync(world.Rate("mark_read")));
        Assert.Equal(HttpStatusCode.NoContent, await sender.PostAsync($$"""{"pickId":{{earlier}},"action":"mark_read"}"""));

        var state = await StateAsync(world.Pick);
        Assert.Equal(((PickRating?)null, (DateTimeOffset?)first), (state!.Rating, state.ReadAt));
        Assert.Equal(first.AddMinutes(5), (await StateAsync(earlier))!.ReadAt);
        Assert.Equal(older, (await EventsAsync(world))[^1].DigestId);
    }

    [Fact]
    public async Task Should_have_picked_is_stored_once_for_an_article_that_was_left_out()
    {
        var world = await World.CreateAsync(db);
        var otherDigest = await world.Reader.DigestAsync(started: DigestPageSeed.Now.AddDays(-1));
        await using var factory = new TokamaWebFactory(db.ConnectionString);
        var sender = await Sender.CreateAsync(factory, world.Reader);

        Assert.Equal(HttpStatusCode.NoContent, await sender.PostAsync(world.Miss(world.Missed)));
        Assert.Equal(HttpStatusCode.NoContent, await sender.PostAsync(world.Miss(world.Missed)));
        Assert.Equal(1, await MissesAsync(world));
        Assert.Equal(HttpStatusCode.NoContent, await sender.PostAsync(world.Miss(world.Missed, "undo_should_have_picked")));
        Assert.Equal(0, await MissesAsync(world));

        Assert.Equal(HttpStatusCode.BadRequest, await sender.PostAsync(world.Miss(world.PickedItem)));
        Assert.Equal(HttpStatusCode.BadRequest, await sender.PostAsync(world.Miss(world.PickedItem, "undo_should_have_picked")));
        Assert.Equal(
            HttpStatusCode.NotFound,
            await sender.PostAsync($$"""{"digestId":{{otherDigest}},"itemId":{{world.Missed}},"action":"should_have_picked"}"""));
        await world.Reader.SqlAsync($"DELETE FROM items WHERE id = {world.Missed}"); // pruned
        Assert.Equal(HttpStatusCode.NotFound, await sender.PostAsync(world.Miss(world.Missed)));

        Assert.Equal(
            [FeedbackAction.ShouldHavePicked, FeedbackAction.ShouldHavePicked, FeedbackAction.UndoShouldHavePicked],
            (await EventsAsync(world)).Select(e => e.Action));
        Assert.All(await EventsAsync(world), e => Assert.Equal((world.Digest, null, world.Missed), (e.DigestId, e.PickId, e.ItemId!.Value)));
    }

    [Theory]
    [InlineData(false, "same-origin", "tokama")]
    [InlineData(false, null, "tokama")] // plain http: the browser sends no Sec-Fetch-Site
    [InlineData(true, "cross-site", "tokama")]
    [InlineData(true, "same-site", "tokama")]
    [InlineData(true, "same-origin", null)]
    [InlineData(true, null, null)]
    [InlineData(true, "same-origin", "XMLHttpRequest")]
    public async Task A_request_that_is_not_from_this_sites_script_is_refused(bool token, string? site, string? requestedWith)
    {
        var world = await World.CreateAsync(db);
        await using var factory = new TokamaWebFactory(db.ConnectionString);
        var sender = await Sender.CreateAsync(factory, world.Reader);

        var status = await sender.PostAsync(world.Rate("worth_it"), site, requestedWith, token);

        Assert.Equal(HttpStatusCode.BadRequest, status);
        await AssertNothingWrittenAsync(world);
    }

    // Behind a proxy the browser's origin is not the address the app sees.
    [Theory]
    [InlineData("same-origin", null)]
    [InlineData("none", null)]
    [InlineData(null, null)]
    [InlineData(null, "https://reader.example")]
    public async Task A_request_of_this_sites_script_is_taken_whatever_its_origin(string? site, string? origin)
    {
        var world = await World.CreateAsync(db);
        await using var factory = new TokamaWebFactory(db.ConnectionString);
        var sender = await Sender.CreateAsync(factory, world.Reader);

        Assert.Equal(HttpStatusCode.NoContent, await sender.PostAsync(world.Rate("worth_it"), site, origin: origin));
    }

    [Fact]
    public async Task A_signed_out_request_gets_401_and_not_a_redirect_the_script_would_follow()
    {
        var world = await World.CreateAsync(db);
        await using var factory = new TokamaWebFactory(db.ConnectionString, signIn: TestSignIn.Cookie);
        var anonymous = new Sender(factory.CreateSignInClient(), "");

        Assert.Equal(HttpStatusCode.Unauthorized, await anonymous.PostAsync(world.Rate("worth_it")));
        await AssertNothingWrittenAsync(world);
    }

    // A third writer holds the pick's state row, so both answers meet at it: first before there is one, then on it.
    [Theory]
    [InlineData("worth_it", "worth_it")]
    [InlineData("undo", "undo")]
    [InlineData("undo", "worth_it")]
    public async Task Two_answers_at_once_leave_one_state_of_the_pick(string one, string two)
    {
        var world = await World.CreateAsync(db);
        await using var factory = new TokamaWebFactory(db.ConnectionString);
        var sender = await Sender.CreateAsync(factory, world.Reader);
        if (one == "undo")
        {
            Assert.Equal(HttpStatusCode.NoContent, await sender.PostAsync(world.Rate("not_interested", "shallow")));
        }

        Task<HttpStatusCode>[] posts;
        await using (var holder = db.NewContext())
        await using (var held = await holder.Database.BeginTransactionAsync(Ct))
        {
            await holder.Database.ExecuteSqlAsync($"INSERT INTO pick_states (pick_id) VALUES ({world.Pick}) ON CONFLICT (pick_id) DO UPDATE SET pick_id = EXCLUDED.pick_id", Ct);
            posts = [sender.PostAsync(world.Rate(one)), sender.PostAsync(world.Rate(two))];
            await using var context = db.NewContext();
            var started = TimeProvider.System.GetTimestamp();
            while (await context.Database
                       .SqlQuery<int>($"SELECT count(*)::int AS \"Value\" FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'")
                       .SingleAsync(Ct) < 2)
            {
                Assert.True(TimeProvider.System.GetElapsedTime(started) < TimeSpan.FromSeconds(30), "The two posts never waited.");
                await Task.Delay(20, Ct);
            }

            await held.RollbackAsync(Ct);
        }

        Assert.Equal([HttpStatusCode.NoContent, HttpStatusCode.NoContent], await Task.WhenAll(posts));
        var events = await EventsAsync(world);
        Assert.Equal(one == "undo" ? 3 : 2, events.Count);
        // Whichever came last is what the state says.
        Assert.Equal(events[^1].Action == FeedbackAction.Undo ? null : PickRating.WorthIt, (await StateAsync(world.Pick))!.Rating);
    }

    // The first answer stops before it writes the state, and the second runs whole in that gap.
    [Theory]
    [InlineData("undo", "worth_it")]
    [InlineData("worth_it", "undo")]
    public async Task An_answer_that_is_overtaken_leaves_the_state_of_the_last_event(string held, string overtaking)
    {
        var world = await World.CreateAsync(db);
        var gate = new HeldBeforeTheState();
        await using var factory = new TokamaWebFactory(
            db.ConnectionString, testServices: services => services.ConfigureDbContext<TokamaDbContext>(o => o.AddInterceptors(gate)));
        var sender = await Sender.CreateAsync(factory, world.Reader);
        Assert.Equal(HttpStatusCode.NoContent, await sender.PostAsync(world.Rate("not_interested", "shallow")));
        gate.Armed = true;

        var first = sender.PostAsync(world.Rate(held));
        await gate.Reached.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        Assert.Equal(HttpStatusCode.NoContent, await sender.PostAsync(world.Rate(overtaking)));
        gate.Release();

        Assert.Equal(HttpStatusCode.NoContent, await first);
        var events = await EventsAsync(world);
        Assert.Equal(3, events.Count);
        Assert.Equal(events[^1].Action == FeedbackAction.Undo ? null : PickRating.WorthIt, (await StateAsync(world.Pick))!.Rating);
    }

    /// <summary>Holds the first write of a pick's state, once armed, until the test lets it go.</summary>
    private sealed class HeldBeforeTheState : DbCommandInterceptor
    {
        private readonly TaskCompletionSource _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _writes;

        public bool Armed { get; set; }

        public Task Reached => _reached.Task;

        public void Release() => _released.TrySetResult();

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (Armed && command.CommandText.Contains("pick_states", StringComparison.Ordinal) && Interlocked.Increment(ref _writes) == 1)
            {
                _reached.SetResult();
                await _released.Task.WaitAsync(TimeSpan.FromSeconds(60), cancellationToken);
            }

            return result;
        }
    }

    [Fact]
    public async Task Switched_off_there_are_no_buttons_and_no_endpoint()
    {
        var world = await World.CreateAsync(db);
        await using var on = new TokamaWebFactory(db.ConnectionString);
        var sender = await Sender.CreateAsync(on, world.Reader);
        await using var off = new TokamaWebFactory(db.ConnectionString, new Dictionary<string, string?> { ["Feedback:Enabled"] = "false" });
        var disabled = new Sender(off.CreateSignedInClient(), sender.Token);

        var page = await TodayPage.GetAsync(disabled.Client);
        var status = await disabled.PostAsync(world.Rate("worth_it"));

        Assert.DoesNotContain("data-act", page.Html, StringComparison.Ordinal);
        Assert.DoesNotContain("data-feedback-", page.Html, StringComparison.Ordinal);
        Assert.Equal("The 1 article Tokama read for this digest and left out.", page.TextOf("#panel-not-picked .digest-page__panel-note"));
        Assert.Equal(HttpStatusCode.NotFound, status);
        await AssertNothingWrittenAsync(world);
    }
}
