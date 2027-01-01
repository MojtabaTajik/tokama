using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Tokama.Features.Saves.Episodes;
using Tokama.Shared.Data.Entities;
using Tokama.Shared.SafeHttp;
using Tokama.Tests.Infrastructure;
using Tokama.Tests.Shared.SafeHttp;

namespace Tokama.Tests.Features.Saves;

/// <summary><c>POST /api/saves/episodes</c>: what it stores, what it fetches and what it never fetches.</summary>
public sealed class EpisodeApiTests(TestDb db) : IClassFixture<TestDb>
{
    private const string _page = "https://show.example/p/easy-miles";
    private const string _sound = "https://sound.example/episodes/easy-miles.mp3";
    private const string _feed = "https://show.example/feed.xml";
    private const string _vtt = "https://show.example/easy-miles.vtt";
    private const string _name = "Why easy miles make you faster";

    private static readonly string _transcript =
        "WEBVTT\n\n" + string.Concat(Enumerable.Range(0, 8).Select(i =>
            $"{i + 1}\n00:{i:00}:05.000 --> 00:{i:00}:09.000\n<v Guest>Cue {i} says that an easy run is one you can talk through.</v>\n\n"));

    private static readonly string[] _homeFeeds = ["http://intranet.example/feed", "http://169.254.169.254/feed"];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void A_subtitle_file_becomes_pieces_without_speakers_and_markup()
    {
        var long220 = new string('a', 150);
        var file = "\uFEFFWEBVTT - a show\nKind: captions\n\nNOTE not said\nnor this\n\nSTYLE\n::cue { color: red }\n\n"
            + "intro\n00:01.500 --> 00:04.000 align:start\n<v Ann Bee>Tom &amp; I ran</v>\n<i>very <00:02.000>slowly</i> &lt;3\n\n"
            + $"01:02:03.000 --> 01:02:04.000\n{long220}\n\n"
            + $"01:02:05.000 --> 01:02:06.000\n{long220}\n\n"
            + "99:00:00.000 --> 99:00:01.000\nafter a day\n";

        var pieces = Subtitles.Read(file.Replace("\n", "\r\n", StringComparison.Ordinal), webVtt: true);

        Assert.Equal(
            [(1, "Tom & I ran very slowly <3 " + long220), (3725, long220)],
            pieces.Select(p => (p!.T!.Value, p.Text!)));
    }

    // One cue for a whole turn of a speaker: nothing of it is lost.
    [Fact]
    public void A_long_cue_becomes_several_pieces_of_its_time()
    {
        var said = string.Join(' ', Enumerable.Range(0, 500).Select(i => $"w{i}"));

        var pieces = Subtitles.Read($"WEBVTT\n\n00:09.000 --> 00:10.000\n{said}\n" + new string('x', 2_500), webVtt: true);

        Assert.Equal(said + " " + new string('x', 2_500), string.Join(' ', pieces.Take(pieces.Count - 2).Select(p => p!.Text))
            + string.Concat(pieces.TakeLast(2).Select(p => p!.Text)));
        Assert.All(pieces, p => Assert.Equal((9, true), (p!.T, p.Text!.Length <= 1000)));
    }

    [Theory]
    [InlineData("1\n00:00:07,000 --> 00:00:08,000\nA SubRip line\n", false, "A SubRip line")]
    [InlineData("1\n00:00:07,000 --> 00:00:08,000\nOne\n  \n2\n00:00:09,000 --> 00:00:10,000\ntwo\n", false, "One two")] // an "empty" line with spaces
    [InlineData("1\n00:00:07,000 --> 00:00:08,000\nA SubRip line\n", true, null)] // no header
    [InlineData("<html>Not found</html>", false, null)]
    [InlineData("", true, null)]
    public void A_file_is_read_as_what_it_says_it_is(string file, bool webVtt, string? said) =>
        Assert.Equal(said, Subtitles.Read(file, webVtt).SingleOrDefault()?.Text);

    [Fact]
    public async Task A_ready_transcript_is_found_by_the_sound_and_saved_and_the_sound_is_never_requested()
    {
        var site = new Site();
        site.Text(_feed, Feed(Entry(_sound + "?utm_source=feed", "https://elsewhere.example/other", "Another title", _vtt)));
        site.Text(_vtt, _transcript);
        await using var h = Host(site);
        using var client = await h.ExtensionAsync();

        var (id, state) = await SaveHarness.ReadAsync(
            await PostAsync(client, new { url = _page, sound = _sound + "#t=10", title = _name, duration = 3100, feeds = new[] { _feed }, more = 1 }),
            HttpStatusCode.Created);

        Assert.Equal("saved", state);
        var save = Assert.Single(await h.SavesAsync());
        Assert.Equal(
            (id, SaveKind.Episode, _page, _sound, _name, (short)52, false),
            (save.Id, save.Kind, save.Url, save.CanonicalUrl, save.Title, save.ReadMinutes, save.Truncated));
        var stored = (await h.TextAsync(id))!;
        Assert.StartsWith("Cue 0 says", stored.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("Guest", stored.Text, StringComparison.Ordinal);
        Assert.StartsWith("[[0,5],[", stored.Segments, StringComparison.Ordinal);
        Assert.Equal([_feed, _vtt], site.Requests);

        // Saved already: answered before anything is fetched.
        var (again, second) = await SaveHarness.ReadAsync(
            await PostAsync(client, new { url = _page, sound = _sound, title = _name, feeds = new[] { _feed } }), HttpStatusCode.OK);
        Assert.Equal((id, "already_saved"), (again, second));
        Assert.Equal(2, site.Requests.Count);
    }

    [Theory]
    [InlineData("one entry of the page", _name, true)]
    [InlineData("one entry of the page", _name + " | The Easy Show", true)]
    [InlineData("one entry of the page", "easy-miles.mp3", false)] // a second sound of the page
    [InlineData("two entries of the page", _name, false)]
    [InlineData("the sound without a transcript", _name, false)]
    public async Task Without_the_sound_only_one_entry_of_the_page_with_its_name_counts(string feed, string title, bool found)
    {
        var site = new Site();
        var ofPage = Entry("https://cdn.example/a.mp3", _page + "?utm_campaign=x", _name, _vtt);
        site.Text(_feed, feed switch
        {
            "one entry of the page" => Feed(ofPage),
            "two entries of the page" => Feed(ofPage, Entry("https://cdn.example/b.mp3", _page, _name, _vtt)),
            _ => Feed(ofPage, Entry(_sound, _page, _name, null)),
        });
        site.Text(_vtt, _transcript);
        await using var h = Host(site);
        using var client = await h.ExtensionAsync();

        using var response = await PostAsync(client, new { url = _page, sound = _sound, title, feeds = new[] { _feed } });

        if (found)
        {
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        }
        else
        {
            await AssertNoTranscriptAsync(h, response);
        }
    }

    [Theory]
    [InlineData(true)] // under the same sound
    [InlineData(false)] // by the page alone
    public async Task A_later_feed_that_names_a_transcript_counts(bool bySound)
    {
        const string second = "https://show.example/podcast.xml";
        var sound = bySound ? _sound : "https://cdn.example/a.mp3";
        var site = new Site();
        site.Text(_feed, Feed(Entry(sound, _page, _name, null)));
        site.Text(second, Feed(Entry(sound, _page, _name, _vtt)));
        site.Text(_vtt, _transcript);
        await using var h = Host(site);
        using var client = await h.ExtensionAsync();

        using var response = await PostAsync(client, new { url = _page, sound = _sound, title = _name, feeds = new List<string> { _feed, second } });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal([_feed, second, _vtt], site.Requests);
    }

    // A start of a title names an episode only from 12 characters on.
    [Theory]
    [InlineData("Twelve chars", true)]
    [InlineData("Eleven char", false)]
    public async Task A_short_name_does_not_stand_for_a_longer_title(string name, bool found)
    {
        var site = new Site();
        site.Text(_feed, Feed(Entry("https://cdn.example/a.mp3", _page, name, _vtt)));
        site.Text(_vtt, _transcript);
        await using var h = Host(site);
        using var client = await h.ExtensionAsync();

        using var response = await PostAsync(client, new { url = _page, sound = _sound, title = name + " | The Easy Show", feeds = new List<string> { _feed } });

        Assert.Equal(found ? HttpStatusCode.Created : HttpStatusCode.OK, response.StatusCode);
    }

    [Theory]
    [InlineData("application/x-subrip")]
    [InlineData("application/srt; charset=utf-8")]
    [InlineData("TEXT/SRT")]
    public async Task A_SubRip_transcript_is_taken_when_there_is_no_other(string type)
    {
        const string srt = "https://show.example/easy-miles.srt";
        var site = new Site();
        site.Text(_feed, Feed(Entry(_sound, _page, _name, null).Replace(
            "</item>", $"""<podcast:transcript url="{srt}" type="{type}"/></item>""", StringComparison.Ordinal)));
        site.Text(srt, "1\n00:00:01,000 --> 00:00:02,000\n" + _said + "\n");
        await using var h = Host(site);
        using var client = await h.ExtensionAsync();

        using var response = await PostAsync(client, new { url = _page, sound = _sound, title = _name, feeds = new List<string> { _feed } });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
    }

    [Theory]
    [InlineData("as a feed")]
    [InlineData("as the transcript")]
    [InlineData("behind a feed")]
    [InlineData("behind the transcript")]
    [InlineData("as the enclosure under another sound")]
    public async Task The_sound_is_never_requested(string how)
    {
        var site = new Site();
        // The sound under another scheme and with a tracking name is still the sound.
        const string disguised = "http://sound.example/episodes/easy-miles.mp3?utm_source=a#b";
        object feeds = new[] { how == "as a feed" ? disguised : _feed };
        var enclosure = how == "as the enclosure under another sound" ? "https://cdn.example/a.mp3" : _sound;
        var transcript = how switch
        {
            "as the transcript" => disguised,
            "as the enclosure under another sound" => enclosure,
            _ => _vtt,
        };
        if (how == "behind a feed")
        {
            site.Redirect(_feed, disguised);
        }
        else
        {
            site.Text(_feed, Feed(Entry(enclosure, _page, _name, transcript)));
        }

        if (how == "behind the transcript")
        {
            site.Redirect(_vtt, _sound);
        }

        await using var h = Host(site);
        using var client = await h.ExtensionAsync();

        using var response = await PostAsync(client, new { url = _page, sound = _sound, title = _name, feeds });

        await AssertNoTranscriptAsync(h, response);
        Assert.DoesNotContain(site.Requests, r => r.Contains(".mp3", StringComparison.Ordinal));
        Assert.Equal(how switch { "as a feed" => 0, "behind the transcript" => 2, _ => 1 }, site.Requests.Count);
    }

    [Theory]
    [InlineData("feed too big")]
    [InlineData("transcript too big")]
    [InlineData("transcript too short")]
    [InlineData("not a feed")]
    [InlineData("transcript missing")]
    public async Task A_feed_or_transcript_that_cannot_be_used_saves_nothing(string fault)
    {
        var site = new Site();
        var feed = Feed(Entry(_sound, _page, _name, _vtt));
        site.Text(_feed, fault switch
        {
            "feed too big" => feed + new string(' ', 8 * 1024 * 1024),
            "not a feed" => "<html></html>",
            _ => feed,
        });
        if (fault != "transcript missing")
        {
            site.Text(_vtt, fault switch
            {
                "transcript too big" => _transcript + new string(' ', 2 * 1024 * 1024),
                "transcript too short" => "WEBVTT\n\n00:01.000 --> 00:02.000\nHello.\n",
                _ => _transcript,
            });
        }

        await using var h = Host(site);
        using var client = await h.ExtensionAsync();

        using var response = await PostAsync(client, new { url = _page, sound = _sound, title = _name, feeds = new[] { _feed } });

        await AssertNoTranscriptAsync(h, response);
    }

    [Fact]
    public async Task A_lookup_ends_after_ten_seconds_and_asks_for_nothing_more()
    {
        var site = new Site { Hang = _feed };
        await using var h = Host(site);
        using var client = await h.ExtensionAsync();

        var post = PostAsync(client, new { url = _page, sound = _sound, title = _name, feeds = new[] { _feed, _vtt } });
        await site.Hanging.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        h.Factory.Clock.Advance(TimeSpan.FromSeconds(10));
        using var response = await post.WaitAsync(TimeSpan.FromSeconds(30), Ct);

        await AssertNoTranscriptAsync(h, response);
        Assert.Equal([_feed], site.Requests);
    }

    // The real connector: a name that leads into the home network is refused, and so is an address written as numbers.
    [Fact]
    public async Task A_feed_on_a_private_address_is_not_read()
    {
        var dns = new FakeDnsResolver(FakeDnsResolver.Ips("169.254.0.7"));
        await using var h = SaveHarness.CreateWith(db, s => s.AddSingleton<IDnsResolver>(dns));
        using var client = await h.ExtensionAsync();

        using var response = await PostAsync(
            client, new { url = _page, sound = _sound, title = _name, feeds = _homeFeeds });

        await AssertNoTranscriptAsync(h, response);
        Assert.Equal(("intranet.example", 1), (dns.LastHost, dns.Calls));
    }

    [Fact]
    public async Task Each_sound_of_a_page_is_its_own_save_beside_the_article()
    {
        await using var h = Host(new Site());
        using var client = await h.ExtensionAsync();
        var (article, _) = await SaveHarness.ReadAsync(
            await SaveHarness.PostAsync(client, SaveHarness.Page(_page, text: new string('a', 300))), HttpStatusCode.Created);

        var (first, _) = await SaveHarness.ReadAsync(await PostAsync(client, Sent(_sound)), HttpStatusCode.Created);
        var (second, _) = await SaveHarness.ReadAsync(
            await PostAsync(client, Sent("https://sound.example/episodes/another.mp3")), HttpStatusCode.Created);

        Assert.Equal(3, new[] { article, first, second }.Distinct().Count());
        Assert.All(await h.SavesAsync(), s => Assert.Equal(_page, s.Url));

        // Undo, as for any save.
        using var undone = await client.DeleteAsync($"/api/saves/{second}", Ct);
        Assert.Equal(HttpStatusCode.NoContent, undone.StatusCode);
    }

    [Theory]
    [InlineData(149_999, false, 149_999)]
    [InlineData(160_000, true, 150_000)]
    public async Task A_sent_transcript_is_cut_at_the_episodes_own_cap(int length, bool truncated, int stored)
    {
        var site = new Site();
        await using var h = Host(site);
        using var client = await h.ExtensionAsync();
        // Segments of 999 characters and the spaces that join them.
        var segments = Enumerable.Range(0, (length + 999) / 1000)
            .Select(i => new { t = i * 30, text = new string('a', Math.Min(999, length - (i * 1000))) }).ToList();

        var (id, _) = await SaveHarness.ReadAsync(
            await PostAsync(client, new { url = _page, sound = _sound, title = _name, segments, feeds = new[] { _feed } }),
            HttpStatusCode.Created);

        var save = Assert.Single(await h.SavesAsync());
        Assert.Equal((truncated, (short)(((segments.Count - 1) * 30 + 59) / 60)), (save.Truncated, save.ReadMinutes));
        Assert.Equal(stored, (await h.TextAsync(id))!.Text.Length);
        Assert.Empty(site.Requests);
    }

    [Fact]
    public async Task A_title_from_a_page_is_stored_cleaned_and_cut_and_an_empty_one_is_the_host()
    {
        await using var h = Host(new Site());
        using var client = await h.ExtensionAsync();

        await SaveHarness.ReadAsync(
            await PostAsync(client, Sent(_sound, "  <script>x</script>\0\u202e\n" + new string('t', 400))), HttpStatusCode.Created);
        await SaveHarness.ReadAsync(await PostAsync(client, Sent(_sound + "2", " ")), HttpStatusCode.Created);

        var titles = (await h.SavesAsync()).Select(s => s.Title).ToList();
        Assert.StartsWith("<script>x</script> t", titles[0], StringComparison.Ordinal);
        Assert.Equal(300, titles[0].Length);
        Assert.DoesNotContain('\u202e', titles[0]);
        Assert.Equal("show.example", titles[1]);
    }

    public static TheoryData<string> BadRequests() =>
    [
        """{"sound":"https://sound.example/a.mp3"}""",
        """{"url":"https://show.example/a"}""",
        """{"url":"https://show.example/a","sound":"file:///etc/passwd"}""",
        """{"url":"https://show.example/a","sound":"https://user:pw@sound.example/a.mp3"}""",
        """{"url":"ftp://show.example/a","sound":"https://sound.example/a.mp3"}""",
        """{"url":"https://show.example/a","sound":"https://sound.example/a.mp3","duration":-1}""",
        """{"url":"https://show.example/a","sound":"https://sound.example/a.mp3","duration":86401}""",
        """{"url":"https://show.example/a","sound":"https://sound.example/a.mp3","feeds":["a","b","c","d"]}""",
        """{"url":"https://show.example/a","sound":"https://sound.example/a.mp3","segments":[{"t":-1,"text":"a"}]}""",
        """{"url":"https://show.example/a","sound":"https://sound.example/a.mp3","segments":[null]}""",
        """{"url":"https://show.example/a","sound":"https://sound.example/a.mp3","feeds":"x"}""",
    ];

    [Theory]
    [MemberData(nameof(BadRequests))]
    public async Task A_request_that_breaks_a_rule_is_refused(string body)
    {
        await using var h = Host(new Site());
        using var client = await h.ExtensionAsync();
        using var content = new StringContent(body, Encoding.UTF8, "application/json");

        using var response = await client.PostAsync("/api/saves/episodes", content, Ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(await h.SavesAsync());
    }

    [Fact]
    public async Task The_route_takes_a_connected_extension_only_and_the_old_route_takes_no_episode()
    {
        var site = new Site();
        await using var h = Host(site);
        using var stranger = h.Client(token: null);
        using var unused = h.Client(await h.CreateUnusedTokenAsync());
        using var client = await h.ExtensionAsync();

        foreach (var refused in new[] { stranger, unused })
        {
            using var response = await PostAsync(refused, new { url = _page, sound = _sound, feeds = new[] { _feed } });
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        }

        using var old = await SaveHarness.PostAsync(client, new { url = _page, title = _name, kind = "episode", text = "a" });
        Assert.Equal(HttpStatusCode.BadRequest, old.StatusCode);
        Assert.Empty(site.Requests);
    }

    private static readonly string _said = new('a', 300);

    private static object Sent(string sound, string title = _name) => new
    {
        url = _page,
        sound,
        title,
        segments = new List<object> { new { t = 0, text = _said } },
    };

    private static Task<HttpResponseMessage> PostAsync(HttpClient client, object body) =>
        client.PostAsJsonAsync("/api/saves/episodes", body, Ct);

    // No id: there is nothing to undo.
    private static async Task AssertNoTranscriptAsync(SaveHarness h, HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("""{"state":"no_transcript"}""", await response.Content.ReadAsStringAsync(Ct));
        Assert.Empty(await h.SavesAsync());
    }

    private static string Entry(string sound, string link, string title, string? transcript) =>
        $"""<item><title>{title}</title><link>{link.Replace("&", "&amp;", StringComparison.Ordinal)}</link><enclosure url="{sound}" type="audio/mpeg" length="1"/>"""
        + (transcript is null ? "" : $"""<podcast:transcript url="{transcript}" type="text/vtt"/>""")
        + "</item>";

    private static string Feed(params string[] entries) =>
        """<rss version="2.0" xmlns:podcast="https://podcastindex.org/namespace/1.0"><channel><title>Show</title>"""
        + string.Concat(entries) + "</channel></rss>";

    private SaveHarness Host(Site site) => SaveHarness.CreateWith(
        db, s => s.AddHttpClient(SafeHttpClient.ClientName).ConfigurePrimaryHttpMessageHandler(() => new Handler(site)));

    /// <summary>What the web answers, and every address that was asked for.</summary>
    private sealed class Site
    {
        private readonly Dictionary<string, Func<HttpResponseMessage>> _answers = [];

        public ConcurrentQueue<string> Asked { get; } = new();

        public List<string> Requests => [.. Asked];

        public string? Hang { get; init; }

        public TaskCompletionSource Hanging { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Text(string url, string body) =>
            _answers[url] = () => new HttpResponseMessage { Content = new StringContent(body) };

        public void Redirect(string url, string to) => _answers[url] = () =>
            new HttpResponseMessage(HttpStatusCode.Found) { Headers = { Location = new Uri(to) } };

        public HttpResponseMessage Answer(string url) =>
            _answers.TryGetValue(url, out var answer) ? answer() : new HttpResponseMessage(HttpStatusCode.NotFound);
    }

    private sealed class Handler(Site site) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.AbsoluteUri;
            site.Asked.Enqueue(url);
            if (url == site.Hang)
            {
                site.Hanging.TrySetResult();
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }

            return site.Answer(url);
        }
    }
}
