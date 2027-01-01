using System.Text.Json;

namespace Tokama.Tests.Features.Saves;

/// <summary>An episode through the whole extension in Chromium, with a fake recognizer: see <see cref="ExtensionRun"/>.</summary>
public sealed class ExtensionEpisodeRunTests
{
    private const string _sound = ExtensionRun.SoundSite + "/200.mp3";

    // About five pieces of half a minute each.
    private const string _longSound = ExtensionRun.SoundSite + "/6000.mp3";

    private static string? Text(JsonElement job, string name) => job.TryGetProperty(name, out var value) ? value.GetString() : null;

    private static string[] Fields(JsonElement body) => [.. body.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal)];

    private static bool HasText(Sent sent) => sent.Body.Contains("\"segments\"", StringComparison.Ordinal);

    [Fact]
    public async Task Tokama_is_asked_first_and_then_gets_the_text_and_never_the_sound()
    {
        await using var run = await ExtensionRun.StartAsync();

        await run.SaveAsync(_longSound);

        await run.UntilStateAsync("saved");
        var requests = run.Requests.ToArray();
        Assert.Equal(2, requests.Length);
        Assert.All(requests, r => Assert.Equal(
            ("POST", "/api/saves/episodes", $"Bearer {ExtensionPage.Code}"), (r.Method, r.Path, r.Authorization)));
        using var asked = JsonDocument.Parse(requests[0].Body);
        Assert.Equal(["sound", "title", "url"], Fields(asked.RootElement));
        using var saved = JsonDocument.Parse(requests[1].Body);
        Assert.Equal(["duration", "segments", "sound", "title", "url"], Fields(saved.RootElement));
        Assert.Equal(157, saved.RootElement.GetProperty("duration").GetInt32());
        var segments = saved.RootElement.GetProperty("segments").EnumerateArray().ToArray();
        Assert.Equal([0, 31, 62, 94, 125], segments.Select(s => s.GetProperty("t").GetInt32()));
        Assert.All(segments, s => Assert.InRange(s.GetProperty("text").GetString()!.Length, 1, 1000));
        Assert.Equal("✓", await run.BadgeAsync());
        Assert.Contains("Saved", await run.PopupTextAsync(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(201, """{"id":7,"state":"saved"}""", "saved", "The podcast had a transcript ready.")]
    [InlineData(200, """{"id":7,"state":"already_saved"}""", "already", "Already saved")]
    [InlineData(404, null, "failed", "Saving an episode needs a newer Tokama on your server.")]
    [InlineData(429, """{"limit":30}""", "failed", "That’s 30 saves today")]
    [InlineData(401, null, "failed", "This browser isn’t connected any more")]
    [InlineData(0, null, "failed", "Tokama couldn’t be reached. Check your connection and try again.")]
    public async Task An_answer_that_needs_no_transcript_loads_no_sound(int status, string? body, string state, string words)
    {
        await using var run = await ExtensionRun.StartAsync();
        run.Answer = _ => (status, body);

        await run.SaveAsync(_sound);

        await run.UntilStateAsync(state);
        Assert.Empty(run.Sounds);
        Assert.Contains(words, await run.PopupTextAsync(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("talks", "/gone.mp3", "load", "The sound couldn’t be loaded.")]
    [InlineData("talks", "/5000.m4a", "format", "This sound format isn’t supported yet.")]
    [InlineData("quiet", "/200.mp3", "nospeech", "No speech was found in this sound.")]
    [InlineData("language", "/200.mp3", "language", "Tokama can’t transcribe this language yet.")]
    public async Task A_sound_that_gives_no_text_says_why_and_sends_none(string mode, string sound, string reason, string words)
    {
        await using var run = await ExtensionRun.StartAsync(mode);

        await run.SaveAsync(ExtensionRun.SoundSite + sound);

        var job = await run.UntilStateAsync("failed");
        Assert.Equal(reason, Text(job, "reason"));
        Assert.Equal("!", await run.BadgeAsync());
        Assert.False(HasText(Assert.Single(run.Requests)));
        Assert.Contains(words, await run.PopupTextAsync(), StringComparison.Ordinal);
    }

    // Six hours and a few seconds, as the sound says it and as a page says it before anything is loaded.
    [Theory]
    [InlineData("/827000.mp3?low", 0, 1)]
    [InlineData("/200.mp3", 21601, 0)]
    public async Task A_sound_longer_than_six_hours_is_not_transcribed(string sound, int seconds, int loads)
    {
        await using var run = await ExtensionRun.StartAsync("talks");

        await run.SaveAsync(ExtensionRun.SoundSite + sound, seconds: seconds);

        var job = await run.UntilStateAsync("failed");
        Assert.Equal("long", Text(job, "reason"));
        Assert.Equal(loads * 2, run.Sounds.Count);
        Assert.False(HasText(Assert.Single(run.Requests)));
        Assert.Contains(
            "This episode is longer than 6 hours. That’s too long to save.", await run.PopupTextAsync(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0, "unreachable", "Tokama couldn’t be reached. The text is kept.")]
    [InlineData(500, "unreachable", "Tokama couldn’t be reached. The text is kept.")]
    [InlineData(404, "outdated", "Tokama needs an update. The text is kept.")]
    [InlineData(429, "limit", "Too many requests. The text is kept.")]
    [InlineData(400, "rejected", "Tokama didn’t accept it. The text is kept.")]
    [InlineData(401, "refused", "This browser isn’t connected any more. The text is kept.")]
    public async Task A_text_that_cannot_be_sent_is_kept_and_sent_again_on_request(int status, string why, string words)
    {
        await using var run = await ExtensionRun.StartAsync();
        var answer = run.Answer;
        run.Answer = sent => HasText(sent) ? (status, null) : answer(sent);

        await run.SaveAsync(_sound);

        var job = await run.UntilStateAsync("unsent");
        Assert.Equal(why, Text(job, "why"));
        Assert.NotEmpty(job.GetProperty("segments").EnumerateArray());
        Assert.Contains(words, await run.PopupTextAsync(), StringComparison.Ordinal);
        // A removed connection forgets its code: there is nothing to send with until the browser connects again.
        if (status == 401)
        {
            return;
        }

        run.Answer = answer;
        await run.SendAsync(new { to = "background", cmd = "retry", id = Text(job, "id") });
        await run.UntilStateAsync("saved");
        // Looked at and loaded once: a retry sends what was kept.
        Assert.Equal(["/200.mp3", "/200.mp3"], run.Sounds);
    }

    [Fact]
    public async Task The_icon_shows_the_share_and_the_work_goes_on_after_the_service_worker_ended()
    {
        await using var run = await ExtensionRun.StartAsync(delay: 700);
        await run.SaveAsync(_longSound);
        await run.UntilAsync(job => job.TryGetProperty("done", out var done) && done.GetDouble() > 30);
        Assert.Matches("^[1-9][0-9]?%$", await run.BadgeAsync());

        await run.StopWorkerAsync();

        await run.UntilStateAsync("saved");
        Assert.Equal(2, run.Requests.Count);
        // The same work went on: it did not start again.
        Assert.Equal(1, (await run.JobsAsync())[0].GetProperty("attempts").GetInt32());
    }

    [Fact]
    public async Task A_browser_closed_halfway_says_so_at_the_next_start_and_can_start_again()
    {
        await using var run = await ExtensionRun.StartAsync(delay: 700);
        await run.SaveAsync(_longSound);
        await run.UntilStateAsync("running");

        await run.RestartBrowserAsync();

        var job = await run.UntilStateAsync("failed");
        Assert.Equal("closed", Text(job, "reason"));
        Assert.Equal("!", await run.BadgeAsync());
        Assert.Contains("The browser was closed before it was done.", await run.PopupTextAsync(), StringComparison.Ordinal);
        await run.SendAsync(new { to = "background", cmd = "retry", id = Text(job, "id") });
        await run.UntilStateAsync("saved");
    }

    [Fact]
    public async Task One_at_a_time_and_Cancel_lets_the_next_one_start()
    {
        await using var run = await ExtensionRun.StartAsync(delay: 700);
        await run.SaveAsync(_longSound);
        await run.UntilStateAsync("running");
        await run.SaveAsync(_sound, "The second one");
        await run.UntilStateAsync("waiting", index: 1);

        await run.SendAsync(new { to = "background", cmd = "cancel", id = Text((await run.JobsAsync())[0], "id") });

        await run.UntilStateAsync("saved");
        var job = Assert.Single(await run.JobsAsync());
        Assert.Equal("The second one", job.GetProperty("episode").GetProperty("title").GetString());
        Assert.Single(run.Requests, HasText);
    }

    [Fact]
    public async Task The_icon_follows_the_running_episode_also_when_an_earlier_one_waits()
    {
        await using var run = await ExtensionRun.StartAsync(delay: 700);
        await run.SaveAsync(ExtensionRun.ClosedSite + "/200.mp3");
        await run.UntilStateAsync("ask");
        await run.SaveAsync(_longSound);
        await run.UntilAsync(job => job.TryGetProperty("done", out var done) && done.GetDouble() > 30, index: 1);

        // As when Chrome's question for the first one is answered now.
        await run.EvaluateAsync<object?>(
            "async () => { const { episodes } = await chrome.storage.local.get(['episodes']); episodes[0].state = 'waiting'; await chrome.storage.local.set({ episodes }); }");
        await run.UntilAsync(job => job.GetProperty("done").GetDouble() > 90, index: 1);

        Assert.Matches("^[1-9][0-9]?%$", await run.BadgeAsync());
    }

    [Fact]
    public async Task A_sound_over_300_MB_says_so_and_offers_no_retry()
    {
        await using var run = await ExtensionRun.StartAsync();

        await run.SaveAsync(ExtensionRun.SoundSite + "/huge.mp3");

        Assert.Equal("large", Text(await run.UntilStateAsync("failed"), "reason"));
        var words = await run.PopupTextAsync();
        Assert.Contains("This sound file is larger than 300 MB. That’s too large to save.", words, StringComparison.Ordinal);
        Assert.DoesNotContain("Try again", words, StringComparison.Ordinal);
    }

    // An older Tokama answers 404, above. No level under this extension's exists yet.
    [Fact]
    public async Task A_newer_Tokama_asks_for_a_newer_extension()
    {
        await using var run = await ExtensionRun.StartAsync();
        run.Level = "3";

        await run.SaveAsync(_sound);

        await run.UntilStateAsync("failed");
        Assert.Contains("Update the extension", await run.PopupTextAsync(), StringComparison.Ordinal);
    }

    // A slow answer about one episode holds nothing else up.
    [Fact]
    public async Task Cancel_and_progress_do_not_wait_for_another_episodes_question()
    {
        await using var run = await ExtensionRun.StartAsync(delay: 700);
        var answer = run.Answer;
        using var held = new ManualResetEventSlim();
        run.Answer = sent =>
        {
            if (sent.Body.Contains("The slow one", StringComparison.Ordinal))
            {
                held.Wait(TimeSpan.FromSeconds(60));
            }

            return answer(sent);
        };
        await run.SaveAsync(_longSound);
        await run.UntilStateAsync("running");
        await run.SaveAsync(_sound, "The slow one");
        await run.UntilStateAsync("looking", index: 1);

        await run.UntilAsync(job => job.TryGetProperty("done", out var done) && done.GetDouble() > 30);
        await run.SendAsync(new { to = "background", cmd = "cancel", id = Text((await run.JobsAsync())[0], "id") });

        var job = Assert.Single(await run.JobsAsync());
        Assert.Equal("looking", Text(job, "state"));
        Assert.Equal(0, await run.DocumentsAsync());
        held.Set();
        await run.UntilStateAsync("saved");
    }

    [Fact]
    public async Task A_second_Save_of_the_same_sound_starts_nothing()
    {
        await using var run = await ExtensionRun.StartAsync(delay: 300);

        await run.SaveAsync(_longSound);
        await run.SaveAsync(_longSound);

        await run.UntilStateAsync("saved");
        Assert.Single(await run.JobsAsync());
        Assert.Equal(2, run.Requests.Count);
    }

    [Fact]
    public async Task No_piece_of_text_is_longer_than_Tokama_takes()
    {
        await using var run = await ExtensionRun.StartAsync("run-on");

        await run.SaveAsync(_sound);

        await run.UntilStateAsync("saved");
        using var saved = JsonDocument.Parse(run.Requests.Last().Body);
        var pieces = saved.RootElement.GetProperty("segments").EnumerateArray().Select(s => s.GetProperty("text").GetString()!.Length);
        Assert.Equal([1000, 1000, 500], pieces);
    }

    [Fact]
    public async Task The_hidden_document_is_closed_after_a_run_and_after_Cancel()
    {
        await using var run = await ExtensionRun.StartAsync(delay: 300);
        await run.SaveAsync(_sound);
        await run.UntilStateAsync("saved");
        await ExtensionRun.UntilTrueAsync(async () => await run.DocumentsAsync() == 0);

        await run.SaveAsync(_longSound);
        var job = await run.UntilAsync(job => Text(job, "state") == "running", index: 1);
        await ExtensionRun.UntilTrueAsync(async () => await run.DocumentsAsync() == 1);
        await run.SendAsync(new { to = "background", cmd = "cancel", id = Text(job, "id") });

        Assert.Equal(0, await run.DocumentsAsync());
    }

    [Fact]
    public async Task An_episode_whose_hidden_document_is_gone_starts_again()
    {
        await using var run = await ExtensionRun.StartAsync(delay: 300);
        await run.SaveAsync(_longSound);
        await ExtensionRun.UntilTrueAsync(async () => await run.DocumentsAsync() == 1);
        await run.EvaluateAsync<object?>("() => chrome.offscreen.closeDocument()");

        await run.SendAsync(new { to = "background", cmd = "open" });

        await run.UntilStateAsync("saved");
        Assert.Equal(2, (await run.JobsAsync())[0].GetProperty("attempts").GetInt32());
    }

    [Fact]
    public async Task A_text_on_its_way_is_sent_again_after_the_service_worker_ended()
    {
        await using var run = await ExtensionRun.StartAsync();
        var answer = run.Answer;
        using var held = new ManualResetEventSlim();
        var sends = 0;
        run.Answer = sent =>
        {
            if (HasText(sent) && Interlocked.Increment(ref sends) == 1)
            {
                held.Wait(TimeSpan.FromSeconds(60));
            }

            return answer(sent);
        };
        await run.SaveAsync(_sound);
        await ExtensionRun.UntilTrueAsync(() => Task.FromResult(Volatile.Read(ref sends) == 1));

        await run.StopWorkerAsync();
        await run.SendAsync(new { to = "background", cmd = "open" });

        await run.UntilStateAsync("saved");
        Assert.Equal(2, Volatile.Read(ref sends));
        held.Set();
    }

    [Fact]
    public async Task The_check_mark_goes_for_the_episode_that_the_popup_showed_and_stays_for_the_others()
    {
        await using var run = await ExtensionRun.StartAsync();
        await run.SaveAsync(_sound);
        await run.UntilStateAsync("saved");
        await run.SaveAsync(ExtensionRun.SoundSite + "/300.mp3", "The second one");
        await run.UntilStateAsync("saved", index: 1);

        await run.PopupTextAsync();

        await ExtensionRun.UntilTrueAsync(async () => (await run.JobsAsync())[1].GetProperty("seen").GetBoolean());
        Assert.False((await run.JobsAsync())[0].GetProperty("seen").GetBoolean());
        Assert.Equal("✓", await run.BadgeAsync());
        await run.PopupTextAsync();
        await ExtensionRun.UntilTrueAsync(async () => await run.BadgeAsync() == "");
    }

    [Fact]
    public async Task A_site_that_needs_Chromes_permission_waits_for_the_reader()
    {
        await using var run = await ExtensionRun.StartAsync();

        await run.SaveAsync(ExtensionRun.ClosedSite + "/200.mp3");

        var job = await run.UntilStateAsync("ask");
        Assert.Equal("!", await run.BadgeAsync());
        Assert.Equal("closed.example", Text(job, "host"));
        Assert.Contains(
            "Chrome will ask if Tokama may read sound from closed.example.", await run.PopupTextAsync(), StringComparison.Ordinal);
    }
}
