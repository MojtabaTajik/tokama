using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Microsoft.Playwright;
using Tokama.Features.ApiKeys;
using Tokama.Features.Interests;
using Tokama.Features.Pruning;
using Tokama.Shared.Ai;
using Tokama.Shared.Data;
using Tokama.Shared.Data.Entities;
using Tokama.Tests.Features.ApiKeys;
using Tokama.Tests.Features.Books;
using Tokama.Tests.Features.DigestPage;
using Tokama.Tests.Features.Feeds;
using Tokama.Tests.Features.Saves;
using Tokama.Tests.Features.Tags;
using Tokama.Tests.Features.Updates;
using Tokama.Tests.Infrastructure;

namespace Tokama.Tests.Design;

/// <summary>
/// What is on the boards: one for each state that helps somebody understand the app. States that only differ in their
/// words have one board between them; the frames show both themes and the phone, so none has a board for those.
/// </summary>
public sealed partial class BoardTests
{
    private static readonly DateTimeOffset _now = new(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);

    private static IReadOnlyList<Scene> Scenes() => [.. TodayScenes(), .. SavedScenes(), .. InterestsScenes(), .. CheckScenes(), .. FeedScenes(), .. SettingsScenes(), .. SignInScenes()];

    private static Func<IPage, Task> Press(params string[] targets) => async page =>
    {
        foreach (var target in targets)
        {
            await page.Locator(target).First.ClickAsync();
        }
    };

    private const string _thisBrowser = "https://push.example.com/this-browser";
    private const string _thePhone = "https://push.example.com/the-phone";

    private static Board Plain(string name, string title, string path, string? shows = null) => new(name, title, path, Shows: shows);

    // A page with the card "On this device" is drawn once its script has found the state.
    private static Board Card(string name, string title, PushStub stub, string shows = "[data-push]:not([hidden])",
        string path = "/settings/notifications", string also = "") =>
        // The boards of a scene share a browser: what one leaves in storage must not reach the next.
        new(name, title, path, Shows: shows) { Init = "localStorage.clear(); sessionStorage.clear();\n" + stub.Script() + also };

    private static Board Pressed(string name, string title, string path, string target, string shows) =>
        new(name, title, path, Press(target), shows);

    /// <summary>A reader with feeds, a key, a daily schedule and interests; on Today, the digest of the named state.</summary>
    private static Func<TestDb, Task> Reader(string today = "full", bool saves = true, bool offered = true, Func<TokamaDbContext, Task>? then = null) =>
        async db =>
        {
            await FeedsReviewData.InsertAsync(db.ConnectionString, activity: false);
            await DigestPageReviewData.InsertAsync(db.ConnectionString, today);
            if (saves)
            {
                await SavesReviewData.InsertAsync(db.ConnectionString);
            }

            await using var context = db.NewContext();
            context.Interests.Add(new Interest { SavedAt = _now, Text = SampleInterests() });
            // A made-up public key, so that the notifications page is the same on every run.
            context.PushKeys.Add(new PushKey { Id = 1, PublicKey = [4, .. Enumerable.Repeat((byte)7, 64)], PrivateKey = [], CreatedAt = _now });
            if (offered)
            {
                context.BookSettings.Add(new BookSettings { Enabled = false, DayOfWeek = 7, LocalTime = new TimeOnly(7, 0), Minimum = 5, OfferedAt = _now });
            }

            await context.SaveChangesAsync(Ct);
            if (then is not null)
            {
                await then(context);
            }
        };

    private static string SampleInterests(string energy = "high") => InterestsLayout.Write(new(
        "I fix up an old house and run at weekends.", "",
        [
            new("Home", [new("Home energy", energy, "heat pumps, insulation, real bills"), new("Product recalls", "high", "anything I might own")]),
            new("Running", [new("Marathon training", "med", "studies and plans, not gear reviews")]),
            new("Cooking", [new("Bread and cooking", "med", "technique over recipes")]),
        ],
        "", "", ""));

    private static Scene[] TodayScenes()
    {
        const string today = "Today";
        Scene One(string state, string name, string title, string? shows = null) =>
            new(today, Reader(state), Plain(name, title, "/today", shows));

        return
        [
            new(today, Reader(),
                Plain("today", "A digest with picks", "/today"),
                Pressed("today-why", "“Why this pick” open", "/today", "text=Why this pick", "dialog[open]"),
                Pressed("today-why-six", "“Why this pick” with six other sources", "/today", "text=Why this pick >> nth=2", "dialog[open]"),
                Pressed("today-earlier", "Earlier", "/today", "a[href='#earlier']:visible", "#panel-earlier:not([hidden])"),
                Pressed("today-read", "Read", "/today", "a[href='#read']:visible", "#panel-read:not([hidden])"),
                Pressed("today-not-picked", "Not picked", "/today", "a[href='#not-picked']:visible", "#panel-not-picked:not([hidden])"),
                Pressed("today-tab-without-a-pick", "A tab without a pick", "/today", "#tab-travel", "#panel-travel:not([hidden])")),
            new(today, Reader(),
                Pressed("today-not-interested", "“Not interested” opens the reasons", "/today",
                    "article.digest-page-pick >> nth=2 >> [data-act=not_interested]", "[data-feedback-reasons]:visible")),
            new(today, Reader(offered: false), Plain("today-book-offer", "The offer of the weekly book, shown once", "/today", "text=Turn on the weekly book")),
            new(today, Reader("offer", then: db => Energy(db, "med", PickWeight.Med)),
                Plain("today-offer-to-lower", "Three picks marked off-topic: the offer to lower the topic", "/today", "button:has-text('Change to')")),
            new(today, Reader("offer", then: db => Energy(db, "low", PickWeight.Low)),
                Plain("today-offer-to-remove", "A topic that is low already: remove it or keep it", "/today", "button:has-text('Remove topic')")),
            One("first-run", "today-no-digest", "No digest yet"),
            new(today, Reader("first-run", then: db => db.Interests.ExecuteDeleteAsync(Ct)),
                Plain("today-no-interests", "Something a digest needs is missing", "/today")),
            new(today, Reader("first-run", then: db => db.Schedules.ExecuteDeleteAsync(Ct)),
                Plain("today-no-schedule", "No digest yet and no schedule", "/today")),
            One("running", "today-running", "A digest is running"),
            One("waiting", "today-run-now-waits", "Run now, inside the wait"),
            One("failed-key", "today-failed-key", "The run failed: the key was refused"),
            One("failed-busy", "today-failed-busy", "The run failed: the provider was busy"),
            One("nothing-new", "today-nothing-new", "Skipped: nothing new"),
            One("no-picks", "today-no-picks", "A digest with no picks"),
            new(today, Reader("left-out"),
                Pressed("today-left-out", "Items were left out", "/today", ".digest-page__fold summary", ".digest-page__fold[open]")),
            One("feed-failing", "today-feed-failing", "A followed feed is failing"),
            new(today, Reader(then: db => db.ApiKeys.ExecuteDeleteAsync(Ct)), Plain("today-key-gone", "After a good run, the key is gone", "/today")),
            new(today, Reader(then: Newer), Plain("today-update", "A newer version is out", "/today", ".nav__update")),
            new(today, Reader(then: FailedEmail), Plain("today-email-failed", "The last email could not be sent", "/today", ".notice--warn")),
            new(today, Reader(then: OldData), Plain("today-no-copy", "No nightly copy for days", "/today", ".notice--warn"))
            {
                Services = services => services.AddSingleton(provider => new DatabaseCopies(
                    provider.GetRequiredService<Microsoft.Extensions.Configuration.IConfiguration>()["Shared:DataFolder"]!, _ => 0)),
                Started = FailNightAsync,
            },
        ];
    }

    private static async Task Energy(TokamaDbContext db, string weight, PickWeight picks)
    {
        await db.Interests.ExecuteUpdateAsync(u => u.SetProperty(i => i.Text, SampleInterests(weight)), Ct);
        await db.Picks.Where(p => p.Rule == "Home energy").ExecuteUpdateAsync(u => u.SetProperty(p => p.Weight, picks), Ct);
    }

    private static async Task Newer(TokamaDbContext db)
    {
        await UpdatesReviewData.InsertAsync(db.Database.GetConnectionString()!);
    }

    private static async Task FailedEmail(TokamaDbContext db)
    {
        var account = TestMail.Account();
        (account.LastFailedAt, account.LastError) = (_now.AddHours(-2), "refused");
        db.MailAccounts.Add(account);
        await db.SaveChangesAsync(Ct);
    }

    // A copy is missed only once there has been something to lose for more than three days.
    private static Task OldData(TokamaDbContext db) =>
        db.Subscriptions.ExecuteUpdateAsync(u => u.SetProperty(s => s.CreatedAt, _now.AddDays(-30)), Ct);

    private static async Task FailNightAsync(IServiceProvider services, TestDb db)
    {
        try
        {
            await services.GetRequiredService<PruneRunner>().RunIfDueAsync(Ct);
        }
        catch (InvalidOperationException)
        {
            // The night's copy fails for want of room, which is the state on the board.
        }
    }

    private static Scene[] SavedScenes()
    {
        const string saved = "Saved and books";
        Func<TestDb, Task> Books(string state, bool kindle = false, Func<TokamaDbContext, Task>? then = null) => Reader(then: async db =>
        {
            // Reader() has answered the offer with the book off; the book rows bring their own settings.
            await db.BookSettings.ExecuteDeleteAsync(Ct);
            await BooksReviewData.InsertAsync(db.Database.GetConnectionString()!, state, kindle);
            var text = string.Join(' ', Enumerable.Repeat("What was tried, what it cost and what the writer would change.", 60));
            await db.SaveTexts.ExecuteUpdateAsync(u => u.SetProperty(t => t.Text, text), Ct);
            var bare = await db.Saves.Where(s => !db.SaveTexts.Any(t => t.SaveId == s.Id) && s.Title != "Lake loop: trail map").Select(s => s.Id).ToListAsync(Ct);
            db.SaveTexts.AddRange(bare.Select(id => new SaveText { SaveId = id, Text = text }));
            await db.SaveChangesAsync(Ct);
            if (then is not null)
            {
                await then(db);
            }
        });

        return
        [
            new(saved, Reader(),
                Plain("saved", "Saved", "/saved"),
                Pressed("saved-points", "The points of a summary, open", "/saved", "details summary", "details[open]"),
                Plain("saved-archive", "The archive", "/saved/archive")),
            new(saved, Reader(then: Episode),
                Pressed("saved-episode", "A saved podcast episode, its points open", "/saved", "details summary", "details[open]"),
                new Board("saved-transcript", "The episode’s transcript", "/saved",
                    Press("details summary", "a:has-text('Read the transcript')"), ".saves__transcript")),
            new(saved, Reader(saves: false),
                Plain("saved-empty", "Nothing saved yet", "/saved"),
                Plain("saved-archive-empty", "Nothing in the archive", "/saved/archive")),
            new(saved, Books("on"),
                Plain("books", "The weekly books", "/saved/books"),
                Plain("next-book", "What the next book is written from", "/saved/next-book"),
                Pressed("saved-archive-question", "Archive asks, when the next book would lose the page", "/saved",
                    "button[aria-label^='Archive: Trail shoes']", ".saves__ask")),
            // The newest book was written from one save and only lists an archived one.
            new(saved, Books("on", then: async db =>
                {
                    var newest = await db.Books.Where(b => b.Status == BookStatus.Ready).MaxAsync(b => b.Id, Ct);
                    foreach (var (number, title) in new (short, string)[] { (1, "What a year"), (2, "A beginner") })
                    {
                        var save = await db.Saves.Where(s => s.Title.StartsWith(title)).Select(s => s.Id).SingleAsync(Ct);
                        await db.BookSources.Where(s => s.BookId == newest && s.Number == number)
                            .ExecuteUpdateAsync(u => u.SetProperty(s => s.SourceId, save), Ct);
                    }
                }),
                Plain("saved-in-book", "A card says which book the page went into", "/saved", ".saves__book"),
                Plain("saved-archive-in-book", "In the archive: a page that a book only listed", "/saved/archive", "text=Only listed"),
                new Board("books-marked", "The book a card leads to, marked", "/saved", Press("a.saves__book"), ".books__item:target")),
            new(saved, Books("few"), Plain("next-book-thin", "A thin week: Tokama fills the book up", "/saved/next-book")),
            new(saved, Books("none"), Plain("books-none-yet", "On, and no book yet", "/saved/books")),
            new(saved, Books("writing"), Plain("books-writing", "This week’s book is being written", "/saved/books")),
            new(saved, Books("failed"), Plain("books-failed", "This week’s book failed", "/saved/books", ".notice")),
            new(saved, Books("on", then: async db =>
                {
                    db.MailAccounts.Add(TestMail.Account());
                    await db.SaveChangesAsync(Ct);
                }),
                Plain("books-kindle-setup", "Send to Kindle: the two steps", "/settings/book?kindle=open", "details#kindle[open]")),
            new(saved, Books("on", kindle: true),
                Plain("books-kindle", "Send to Kindle: set up", "/settings/book?kindle=open", "details#kindle[open]"),
                Plain("books-kindle-failed", "A book that could not be emailed", "/saved/books")),
            new(saved, Books("on"),
                Plain("books-kindle-no-mail", "Send to Kindle: no mail account yet", "/settings/book?kindle=open", "details#kindle[open]")),
        ];
    }

    // The newest save, so that its card is the first.
    private static async Task Episode(TokamaDbContext db)
    {
        (int At, string Said)[] pieces =
        [
            (0, "Welcome back. Today we talk about the runs that feel too slow to count, and why they count the most."),
            (192, "My guest has coached a running club for eleven years. She started, like most of us, by running every day as hard as the day allowed."),
            (754, "If you can’t say a whole sentence without a breath, it isn’t an easy run. That is the whole test, and you don’t need a watch for it."),
            (1865, "We moved four of the five days to easy, and the ten-k times came down for nearly everyone. The ones who got slower were the ones who cheated on the easy days."),
        ];
        var save = new Save
        {
            Url = "https://slowmiles.example/easy-miles",
            CanonicalUrl = "https://sound.example/easy-miles.mp3",
            Title = "Why easy miles make you faster",
            Kind = SaveKind.Episode,
            ReadMinutes = 52,
            SavedAt = _now.AddMinutes(-30),
        };
        db.Saves.Add(save);
        await db.SaveChangesAsync(Ct);
        var offset = 0;
        var starts = pieces.Select(p => (Offset: offset, p.At, Next: offset += p.Said.Length + 1)).Select(p => new[] { p.Offset, p.At }).ToList();
        db.SaveTexts.Add(new SaveText
        {
            SaveId = save.Id,
            Text = string.Join(' ', pieces.Select(p => p.Said)),
            Segments = JsonSerializer.Serialize(starts),
        });
        db.SaveDigestNotes.Add(new SaveDigestNote
        {
            SaveId = save.Id,
            Status = SaveNoteStatus.Ok,
            Summary = "Most runners train too fast on easy days. The guest asks for a pace at which you can talk in full sentences, four days out of five, and shows how that made club runners faster over a season.",
            Points = """
                [{"point":"Easy means a pace at which you can talk.","quote":"If you can’t say a whole sentence without a breath, it isn’t an easy run.","at":754},
                 {"point":"Four easy days in five made a club faster over a season.","quote":"We moved four of the five days to easy, and the ten-k times came down for nearly everyone.","at":1865}]
                """,
            Verdict = SaveVerdict.Summary,
            VerdictWhy = "The advice is clear from the two points; the rest is stories from races.",
        });
        await db.SaveChangesAsync(Ct);
    }

    // A tab is only removed a moment after the page was drawn (a double tap removes nothing), so the clock moves.
    private static Scene RemovedTab(string heading)
    {
        FakeTimeProvider? clock = null;
        return new(heading, Reader(), new Board("interests-removed-tab", "After “Remove tab”", "/interests", async page =>
        {
            clock!.Advance(TimeSpan.FromMinutes(1));
            await page.Locator("#tab-2 >> button:has-text('Remove tab')").ClickAsync();
        }, "#tab-2 input[value='Cooking']"))
        {
            Started = (services, _) =>
            {
                clock = (FakeTimeProvider)services.GetRequiredService<TimeProvider>();
                return Task.CompletedTask;
            },
        };
    }

    private static Scene TagTopics(string heading) =>
        new(heading,
            async db =>
            {
                await Reader()(db);
                await TestTags.ChooseAsync(db, "science");
            },
            Pressed("interests-tag-topics", "A followed tag’s starter topics, added as a tab", "/interests",
                "button:has-text('Add topics for Science')", "#tab-4 input[value='Science']"))
        {
            Services = _tags,
        };

    private static Scene[] InterestsScenes()
    {
        const string interests = "Interests";
        const string form = "#interests-form";
        Func<TestDb, Task> Starter() => Reader(then: db => db.Interests.ExecuteDeleteAsync(Ct));

        return
        [
            new(interests, Starter(),
                Plain("interests-first-visit", "First visit: the starter list, not saved yet", "/interests")),
            new(interests, Reader(),
                Plain("interests", "The form", "/interests"),
                Pressed("interests-more", "More ways to steer the digest", "/interests",
                    "summary:has-text('More ways to steer your digest')", "details[open] >> text=More ways"),
                Pressed("interests-text", "As text", "/interests", "text=Edit as text", "text=Use the form"),
                new Board("interests-refused", "Refused: a topic without a name", "/interests", async page =>
                {
                    await page.Locator("#tab-1-topic-1").FillAsync("");
                    await page.Locator(".interests__actions .button--primary").ClickAsync();
                }, "[aria-invalid=true]"),
                Pressed("interests-new-tab", "A new tab, still blank", "/interests", "button:has-text('Add tab')", "#tab-4"),
                new Board("interests-signed-out", "Save while signed out: nothing is sent", "/interests", async page =>
                {
                    await page.Context.SetExtraHTTPHeadersAsync(new Dictionary<string, string>());
                    await page.Locator("#tab-1-topic-1-details").FillAsync("heat pumps and draughts");
                    await page.Locator(".interests__actions .button--primary").ClickAsync();
                }, "[data-held=signed-out]:visible"),
                new Board("interests-offline", "Save without a connection", "/interests", async page =>
                {
                    await page.Context.SetOfflineAsync(true);
                    await page.Locator("#tab-1-topic-1-details").FillAsync("heat pumps and draughts");
                    await page.Locator(".interests__actions .button--primary").ClickAsync();
                }, "[data-held=unreachable]:visible")),
            RemovedTab(interests),
            new(interests, Reader(),
                new Board("interests-saved", "Saved", "/interests", async page =>
                {
                    await page.Locator($"{form} #tab-1-topic-1-details").FillAsync("heat pumps, insulation, draughts");
                    await page.Locator(".interests__actions .button--primary").ClickAsync();
                }, "text=Tokama read")),
            new(interests, Reader(),
                new Board("interests-saved-elsewhere", "Saved on another device meanwhile", "/interests", async page =>
                {
                    var other = await page.Context.NewPageAsync();
                    await other.GotoAsync("/interests");
                    await other.Locator("#tab-1-topic-1-details").FillAsync("saved on the other device");
                    await other.Locator(".interests__actions .button--primary").ClickAsync();
                    await other.GetByText("Tokama read").WaitForAsync();
                    await other.CloseAsync();
                    await page.Locator("#tab-1-topic-1-details").FillAsync("saved on this one");
                    await page.Locator(".interests__actions .button--primary").ClickAsync();
                }, "text=This list changed while you had it open")),
            TagTopics(interests),
            new(interests, Reader(then: db => db.Interests.ExecuteUpdateAsync(
                    u => u.SetProperty(i => i.Text, "I fix up an old house.\n\nPlease read between the lines: anything about warm, dry rooms."), Ct)),
                Plain("interests-text-only", "A list the form can’t show stays text", "/interests", "textarea")),
        ];
    }

    // A made-up starter list: the tag the reader chose has two feeds they don't follow yet.
    private static readonly Action<IServiceCollection> _tags = TestTags.Catalog(
    [
        TestTags.Tag("security", "Security", "",
            "https://dailyfix.example/feed", "https://papertrail.example/feed", "https://lockandkey.example/feed", "https://patchnotes.example/feed"),
        TestTags.Tag("science", "Science", "- [med] Space telescopes: what they find", "https://farsky.example/feed"),
    ]);

    private static Scene[] FeedScenes()
    {
        const string feeds = "Feeds";
        async Task Follow(TestDb db)
        {
            await FeedsReviewData.InsertAsync(db.ConnectionString, activity: true);
            await TestTags.ChooseAsync(db, "security");
        }

        return
        [
            new(feeds, Follow,
                Plain("feeds", "The followed feeds, with what is wrong with some", "/feeds"),
                Plain("feeds-import", "Import from another reader", "/feeds/import"),
                Plain("feeds-tags", "Choose by tag", "/feeds/tags"),
                Plain("feeds-tag", "A tag’s page, with feeds a new version brought", "/feeds/tags/security"))
            {
                Services = _tags,
            },
            new(feeds, _ => Task.CompletedTask,
                Plain("feeds-none", "No feed yet", "/feeds"),
                Plain("feeds-tags-none", "Choose by tag, nothing chosen", "/feeds/tags"))
            {
                Services = _tags,
            },
        ];
    }

    private static Scene[] SettingsScenes()
    {
        const string settings = "Settings";
        Func<TestDb, Task> Key(string state) => async db =>
        {
            await FeedsReviewData.InsertAsync(db.ConnectionString, activity: false);
            await using (var context = db.NewContext())
            {
                context.Interests.Add(new Interest { SavedAt = _now, Text = SampleInterests() });
                await context.SaveChangesAsync(Ct);
            }

            await ApiKeyReviewData.InsertAsync(db.ConnectionString, state);
        };
        Scene KeyScene(string state, string name, string title) =>
            new(settings, Key(state), Plain(name, title, "/settings/api-key"));
        Scene Attention(KeyCheck outcome, string name, string title) =>
            new(settings, Key("used"), Plain(name, title, "/settings/api-key", ".notice"))
            {
                Started = async (services, db) =>
                {
                    await using var context = db.NewContext();
                    var checkedAt = (await context.ApiKeys.SingleAsync(Ct)).CheckedAt;
                    services.GetRequiredService<LastKeyCheck>().Remember(checkedAt, outcome);
                },
            };

        Func<TestDb, Task> Mail(Action<MailAccount>? change = null) => async db =>
        {
            await Reader()(db);
            await using var context = db.NewContext();
            var account = TestMail.Account();
            (account.Host, account.Port, account.Security) = ("smtp.example.com", 587, MailSecurity.Starttls);
            account.LastSentAt = _now.AddDays(-1);
            change?.Invoke(account);
            context.MailAccounts.Add(account);
            await context.SaveChangesAsync(Ct);
        };

        Func<TestDb, Task> Version(Action<UpdateState> change, int releases = 0) => Reader(then: async db =>
        {
            var state = await db.UpdateStates.SingleAsync(Ct);
            state.AnsweredAt = _now.AddHours(-1);
            state.LatestVersion = releases > 0 ? "1.4." + releases.ToString(CultureInfo.InvariantCulture) : "1.4.0";
            state.PreviousVersion = "1.3.0";
            change(state);
            // What the running version's own release says, once GitHub has answered.
            if (state.AnsweredAt is not null)
            {
                db.Releases.Add(new Release
                {
                    Version = "1.4.0",
                    PublishedAt = _now.AddDays(-30),
                    Notes = "You can now save podcast episodes, and read them.\n\n## Also new\n\n- Lengths from an hour on now read in hours.",
                });
            }

            for (var i = 1; i <= releases; i++)
            {
                db.Releases.Add(new Release
                {
                    Version = "1.4." + i.ToString(CultureInfo.InvariantCulture),
                    PublishedAt = _now.AddDays(i - releases - 1),
                    Notes = "Books can now be filled up in a thin week.\nFeeds on your own network, after you allow each address.",
                });
            }

            await db.SaveChangesAsync(Ct);
        });
        Scene About(Action<UpdateState> change, string name, string title, int releases = 0) =>
            new(settings, Version(change, releases), Plain(name, title, "/settings/about"));

        var off = new PushStub(Permission: "default");
        Func<TestDb, Task> Devices(Func<TestDb, Task> seed, params (string Name, string Endpoint, bool Stopped)[] devices) => async db =>
        {
            await seed(db);
            await using var context = db.NewContext();
            foreach (var (name, endpoint, stopped) in devices)
            {
                context.PushDevices.Add(new PushDevice
                {
                    Endpoint = endpoint,
                    P256dh = new byte[65],
                    Auth = new byte[16],
                    Name = name,
                    SiteAddress = _origin,
                    CreatedAt = _now,
                    EndedAt = stopped ? _now : null,
                });
                // One at a time: the ids are on the board, in this order.
                await context.SaveChangesAsync(Ct);
            }
        };

        return
        [
            KeyScene("none", "api-key-none", "API key: none yet"),
            KeyScene("working", "api-key", "API key: working, no digest yet"),
            new(settings, Key("used"),
                Plain("api-key-used", "API key: what the digests cost", "/settings/api-key"),
                Plain("api-key-replace", "API key: replace it", "/settings/api-key?replace=1"),
                Plain("api-key-delete", "API key: delete it, the second step", "/settings/api-key?delete=1")),
            KeyScene("refused", "api-key-refused", "API key: refused"),
            KeyScene("unreadable", "api-key-unreadable", "API key: Tokama can’t read its copy"),
            Attention(KeyCheck.NoCredit, "api-key-no-credit", "API key: the key can’t pay"),

            new(settings, Reader("first-run"),
                Plain("schedule", "Schedule: the digest and the book, off", "/settings/schedule"),
                Pressed("schedule-time-zone", "Schedule: the time zone, open", "/settings/schedule", "summary:has-text('Time zone')", "#schedules-tz"),
                new Board("schedule-mistake", "Schedule: a mistake is marked", "/settings/schedule", async page =>
                {
                    await page.Locator("input[name=times]").First.FillAsync("");
                    await page.Locator("button.button--primary:has-text('Save digest')").ClickAsync();
                }, "[aria-invalid=true]")),
            new(settings, Reader("first-run", then: db => db.Schedules.ExecuteDeleteAsync(Ct)),
                Plain("schedule-first", "Schedule: none yet", "/settings/schedule")),
            new(settings, async db =>
                {
                    await Reader(then: c => c.BookSettings.ExecuteDeleteAsync(Ct))(db);
                    await BooksReviewData.InsertAsync(db.ConnectionString, "on");
                },
                Plain("schedule-book-on", "Schedule: the weekly book is on", "/settings/schedule")),

            new(settings, Reader(),
                Card("email", "Email: no mail account yet", off, path: "/settings/notifications"),
                Card("email-icloud", "Email: iCloud Mail", off, path: "/settings/notifications?with=icloud"),
                Card("email-gmail", "Email: Gmail", off, path: "/settings/notifications?with=gmail"),
                Card("email-other", "Email: another server", off, path: "/settings/notifications?with=other")),
            new(settings, Mail(),
                Card("email-connected", "Email: working", off, path: "/settings/notifications"),
                Card("email-change", "Email: change the account", off, path: "/settings/notifications?change=1")),
            new(settings, Mail(a => (a.LastFailedAt, a.LastError) = (_now.AddHours(-2), "refused")),
                Card("email-failing", "Email: not sending", off, path: "/settings/notifications")),

            new(settings, Reader(),
                Card("push-blocked", "Notifications: blocked in the browser", new(Permission: "denied")),
                Card("push-home-screen", "Notifications: iPhone or iPad, not from the Home Screen", off,
                    also: "Object.defineProperty(navigator, 'standalone', { value: false }); Object.defineProperty(navigator, 'maxTouchPoints', { value: 5 });"),
                Card("push-unsupported", "Notifications: a browser that can’t", off, also: "delete window.PushManager;"),
                Card("push-no-https", "Notifications: opened without https", off,
                    also: "Object.defineProperty(window, 'isSecureContext', { value: false });")),
            new(settings, Devices(Mail(), ("Chrome on macOS", _thisBrowser, false)),
                Card("push-on", "Notifications: on", new(Endpoint: _thisBrowser)),
                Card("push-just-on", "Notifications: just turned on", new(Endpoint: _thisBrowser),
                    "[data-push-said=turned-on]:not([hidden])", also: "sessionStorage.setItem('tokama.push-said', 'turned-on');"),
                Card("push-test-not-sent", "Notifications: on, the first test did not go out", new(Endpoint: _thisBrowser),
                    "[data-push-said=not-sent]:not([hidden])", also: "sessionStorage.setItem('tokama.push-said', 'not-sent');"),
                Card("push-dropped", "Notifications: the browser dropped this device", off, "[data-push] .notice--warn:not([hidden])",
                    also: "localStorage.setItem('tokama.push-device', '1');")),
            new(settings, Devices(Mail(), ("Chrome on macOS", _thisBrowser, false), ("Tokama on iPhone", _thePhone, false)),
                Card("push-on-two", "Notifications: on, with a second device", new(Endpoint: _thisBrowser), "[data-push-devices]:not([hidden])")),
            new(settings, Devices(Mail(), ("Chrome on macOS", _thisBrowser, false), ("Tokama on iPhone", _thePhone, true)),
                Card("push-other-stopped", "Notifications: another device stopped getting it", new(Endpoint: _thisBrowser), "[data-push-devices]:not([hidden])")),
            new(settings, Devices(Mail(), ("Tokama on iPhone", _thePhone, false)),
                Card("push-elsewhere", "Notifications: off here, on elsewhere", off, "[data-push-devices]:not([hidden])")),

            new(settings, Reader(saves: false),
                Plain("extension", "Extension: no browser connected", "/settings/extension"),
                new Board("extension-connect", "Extension: the connection text", "/settings/extension", async page =>
                {
                    await page.Locator("button:has-text('Connect a browser')").ClickAsync();
                    await page.Locator("#connection-text").WaitForAsync();
                    // The real one holds a random secret.
                    await page.EvaluateAsync("() => document.getElementById('connection-text').value = 'tokama1.made-up-connection-text'");
                }, "#connection-text")),
            new(settings, Reader(), Plain("extension-browsers", "Extension: connected browsers", "/settings/extension")),

            new(settings, Reader(),
                Plain("account", "Account", "/settings/account"),
                new Board("account-wrong-password", "Account: a wrong current password", "/settings/account", async page =>
                {
                    var fields = page.Locator("main input[type=password]");
                    await fields.Nth(0).FillAsync("not the password at all");
                    await fields.Nth(1).FillAsync("another long made-up password");
                    await page.Locator("button:has-text('Change password')").ClickAsync();
                }, "[aria-invalid=true]"))
            {
                OwnHost = true,
            },

            About(_ => { }, "about", "About: up to date"),
            About(s => s.LatestVersion = "1.4.3", "about-update", "About: newer versions are out", releases: 3),
            new(settings, Version(_ => { }, releases: 5),
                Pressed("about-update-notes", "About: the older notes, opened", "/settings/about", ".disclosure__summary:has-text('older version')", "details[open]")),
            About(s => s.FailedAt = _now, "about-check-failed", "About: couldn’t check"),
            About(s => (s.AnsweredAt, s.LatestVersion) = (null, null), "about-not-asked", "About: not asked yet"),
            About(s => s.CheckEnabled = false, "about-check-off", "About: the check is off"),
        ];
    }

    private static Scene[] SignInScenes()
    {
        const string signIn = "Signing in";
        Func<TestDb, Task> Fresh() => async db =>
        {
            await using var context = db.NewContext();
            await TestAccount.ClearAsync(context);
        };
        Func<IPage, Task> Try(string password, int times = 1) => async page =>
        {
            for (var i = 0; i < times && await page.Locator("input[type=password]").CountAsync() > 0; i++)
            {
                await page.Locator("input[type=password]").FillAsync(password);
                await page.Locator("main button[type=submit]").ClickAsync();
                await page.WaitForLoadStateAsync();
            }
        };

        return
        [
            new(signIn, Fresh(),
                Plain("setup", "The first visit to a new Tokama", "/setup"),
                new Board("setup-short-password", "A password that is too short", "/setup", Try("short"), "[aria-invalid=true]"))
            {
                SignedOut = true,
            },
            new(signIn, _ => Task.CompletedTask,
                Plain("sign-in", "Sign in", "/signin"),
                Pressed("sign-in-forgot", "“Forgot your password?”", "/signin", "summary:has-text('Forgot your password?')", "details[open]"),
                new Board("sign-in-wrong-password", "A wrong password", "/signin", Try("not the password at all"), "[aria-invalid=true]"),
                new Board("sign-in-too-many", "Too many wrong tries", "/signin", Try("not the password at all", times: 12), "text=15 minutes"),
                Plain("error-sign-in-404", "No such page, signed out", "/nowhere") with { Status = 404 })
            {
                SignedOut = true,
            },
            new(signIn, Reader(),
                Plain("error-404", "No such page", "/nowhere") with { Status = 404 },
                Plain("error-500", "Something broke", "/error/500") with { Status = 500 },
                Plain("error-429", "Too many requests", "/error/429") with { Status = 429 }),
        ];
    }
}
