using System.Text.Json;
using Tokama.Tests.Infrastructure;

namespace Tokama.Tests.Features.Saves;

/// <summary>What <c>sounds.js</c> finds on a page, in a browser.</summary>
public sealed class ExtensionSoundsTests(BrowserFixture browser) : IClassFixture<BrowserFixture>
{
    private async Task<JsonElement> FindAsync(string html)
    {
        await using var context = await browser.NewContextAsync();
        var page = await context.NewPageAsync();
        await context.RouteAsync("**/*", route => route.Request.ResourceType == "document"
            ? route.FulfillAsync(new() { ContentType = "text/html; charset=utf-8", Body = html })
            : route.AbortAsync());
        await page.GotoAsync("https://show.example/p/easy-miles");
        // Twice, as when the popup is opened again on the same page.
        await page.AddScriptTagAsync(new() { Path = ExtensionFiles.Path("sounds.js") });
        await page.AddScriptTagAsync(new() { Path = ExtensionFiles.Path("sounds.js") });
        return await page.EvaluateAsync<JsonElement>("() => findSounds()");
    }

    private static (string Sound, string Title, int Seconds)[] Sounds(JsonElement found) =>
    [
        .. found.GetProperty("sounds").EnumerateArray().Select(s =>
            (s.GetProperty("sound").GetString()!, s.GetProperty("title").GetString()!, s.GetProperty("seconds").GetInt32())),
    ];

    [Fact]
    public async Task One_episode_named_by_the_player_the_page_data_and_the_link_is_one_sound_with_its_own_name()
    {
        var found = await FindAsync(
            """
            <title>Easy miles | Some Show</title>
            <meta property="og:title" content="Why easy miles make you faster">
            <link rel="alternate" type="application/rss+xml" href="/feed.xml">
            <link rel="alternate" type="text/html" href="/fr">
            <audio src="https://sound.example/easy.mp3?utm_source=page"></audio>
            <a href="https://sound.example/easy.mp3#t=10">Download</a>
            """);

        Assert.Equal([("https://sound.example/easy.mp3?utm_source=page", "Why easy miles make you faster", 0)], Sounds(found));
        Assert.Equal(["https://show.example/feed.xml"], found.GetProperty("feeds").EnumerateArray().Select(f => f.GetString()!));
    }

    [Fact]
    public async Task The_page_data_names_the_episode_and_its_length()
    {
        var found = await FindAsync(
            """
            <title>Some Show</title>
            <script type="application/ld+json">
              {"@graph":[{"@type":"PodcastEpisode","name":"Easy miles","duration":"PT51M40S",
                "associatedMedia":{"@type":"MediaObject","contentUrl":"/audio/easy.mp3"}}]}
            </script>
            """);

        Assert.Equal([("https://show.example/audio/easy.mp3", "Easy miles", 3100)], Sounds(found));
    }

    [Fact]
    public async Task A_list_of_links_gives_each_its_words_or_its_file_name()
    {
        var found = await FindAsync(
            """
            <a href="/a.mp3">Episode 1: Hills</a>
            <a href="/b%20side.m4a">Download MP3</a>
            <a href="/notes.pdf">Notes</a>
            <a href="javascript:void(0)">Play</a>
            """);

        Assert.Equal(
            [("https://show.example/a.mp3", "Episode 1: Hills", 0), ("https://show.example/b%20side.m4a", "b side.m4a", 0)],
            Sounds(found));
        Assert.False(found.GetProperty("more").GetBoolean());
    }

    // A file name in another encoding than UTF-8 stays as it is written.
    [Fact]
    public async Task A_name_that_does_not_decode_does_not_stop_the_search()
    {
        var found = await FindAsync("<a href=\"/caf%E9.mp3\">Download</a> <a href=\"/b.mp3\">Two</a>");

        Assert.Equal(
            [("https://show.example/caf%E9.mp3", "caf%E9.mp3", 0), ("https://show.example/b.mp3", "Two", 0)], Sounds(found));
    }

    [Fact]
    public async Task At_most_twenty_are_listed_and_a_page_without_sound_has_none()
    {
        var many = await FindAsync(string.Concat(Enumerable.Range(1, 25).Select(i => $"<a href=\"/{i}.mp3\">Episode {i}</a>")));

        Assert.Equal(20, Sounds(many).Length);
        Assert.True(many.GetProperty("more").GetBoolean());
        Assert.Empty(Sounds(await FindAsync("<p>Words only.</p><video src=\"/a.mp4\"></video>")));
    }
}
