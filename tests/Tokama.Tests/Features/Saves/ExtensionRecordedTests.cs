using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Playwright;
using Tokama.Shared.Data.Entities;
using Tokama.Tests.Infrastructure;
using static Microsoft.Playwright.Assertions;

namespace Tokama.Tests.Features.Saves;

/// <summary>
/// The requests that each released extension sends, replayed against this server. A file in
/// <c>Fixtures/extension/</c> is one version, and is never edited. It speaks for an extension that nobody can change any
/// more, so it names what that extension needs: the level, each status, each answer word it reads, and through the stored
/// rows each field it sends. In a file, <c>{text}</c> and <c>{text2}</c> stand for two codes of the settings page,
/// <c>{code}</c> and <c>{second}</c> for the ones the exchanges answered, and <c>{id}</c> for the id of the last save.
/// <c>extension/README.md</c> says what to do when the level goes up.
/// </summary>
public sealed class ExtensionRecordedTests(TestDb db, BrowserFixture browser) : IClassFixture<TestDb>, IClassFixture<BrowserFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Folder => Path.Combine(AppContext.BaseDirectory, "Features", "Saves", "Fixtures", "extension");

    public static TheoryData<string> Versions() => [.. Directory.GetFiles(Folder, "*.json").Select(Path.GetFileName).OfType<string>()];

    private static async Task<JsonNode> ReadAsync(string file) => JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(Folder, file), Ct))!;

    [Theory]
    [MemberData(nameof(Versions))]
    public async Task What_a_released_extension_sends_is_still_understood(string file)
    {
        await using var h = SaveHarness.Create(db);
        // The second one after the first is connected: a new text replaces an unused one.
        var values = new Dictionary<string, string> { ["{text}"] = await h.CreateUnusedTokenAsync() };
        string Fill(string value) => values.Aggregate(value, (filled, pair) => filled.Replace(pair.Key, pair.Value, StringComparison.Ordinal));
        var recorded = await ReadAsync(file);
        var level = ((int)recorded["level"]!).ToString(CultureInfo.InvariantCulture);
        using var client = h.Client(token: null);

        foreach (var step in recorded["steps"]!.AsArray())
        {
            var name = (string)step!["name"]!;
            if (name == "connect again")
            {
                values["{text2}"] = await h.CreateUnusedTokenAsync();
            }

            using var request = new HttpRequestMessage(new HttpMethod((string)step["method"]!), Fill((string)step["path"]!));
            if (step["body"] is { } body)
            {
                request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8);
                request.Content.Headers.ContentType = null;
            }

            foreach (var (header, template) in step["headers"]!.AsObject())
            {
                var value = Fill((string)template!);
                if (!request.Headers.TryAddWithoutValidation(header, value))
                {
                    request.Content!.Headers.TryAddWithoutValidation(header, value);
                }
            }

            using var response = await client.SendAsync(request, Ct);

            var expected = (HttpStatusCode)(int)step["status"]!;
            Assert.True(expected == response.StatusCode, $"{file}, {name}: {(int)response.StatusCode}");
            // A released extension stops at any other level than its own.
            Assert.Equal(level, Assert.Single(response.Headers.GetValues("Tokama-Api")));
            if (step["answer"] is not JsonObject answer)
            {
                continue;
            }

            var got = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
            foreach (var (field, wanted) in answer)
            {
                var value = got.GetProperty(field);
                var text = value.ValueKind == JsonValueKind.Number ? value.GetInt64().ToString(CultureInfo.InvariantCulture) : value.GetString()!;
                var template = (string)wanted!;
                if (!template.StartsWith('{'))
                {
                    Assert.True(template == text, $"{file}, {name}: {field} is {text}");
                    continue;
                }

                // A value to use later. The extension takes an id as a whole number and a code only in this form.
                if (field == "id")
                {
                    Assert.Equal(JsonValueKind.Number, value.ValueKind);
                }
                else
                {
                    Assert.Matches("^tks_[A-Za-z0-9_-]{43}$", text);
                }

                values[template] = text;
            }
        }

        // What was sent is what is stored: a field that the server no longer reads shows here. The link was undone.
        var bodies = recorded["steps"]!.AsArray().ToDictionary(step => (string)step!["name"]!, step => step!["body"]);
        var saves = await h.SavesAsync();
        if (bodies.TryGetValue("save an episode", out var episode))
        {
            var row = Assert.Single(saves, save => save.Url == (string)episode!["url"]!);
            Assert.Equal((string)episode!["title"]!, row.Title);
            saves = [.. saves.Where(save => save.Url != row.Url)];
        }

        Assert.Equal(
            [
                (SaveKind.Page, (string)bodies["save a page"]!["url"]!, (string)bodies["save a page"]!["title"]!),
                (SaveKind.Video, (string)bodies["save a video"]!["url"]!, (string)bodies["save a video"]!["title"]!),
            ],
            saves.Select(save => (save.Kind, save.Url, save.Title)));
        Assert.Equal(((string)bodies["save a page"]!["text"]!).Trim(), (await h.TextAsync(saves[0].Id))!.Text);
        var sent = bodies["save a video"]!["segments"]!.AsArray();
        var video = (await h.TextAsync(saves[1].Id))!;
        Assert.Equal(string.Join(' ', sent.Select(segment => ((string)segment!["text"]!).Trim())), video.Text);
        Assert.Equal(sent.Select(segment => (int)segment!["t"]!), JsonSerializer.Deserialize<int[][]>(video.Segments!)!.Select(pair => pair[1]));
        // "disconnect" removed the first browser's row.
        var browserRow = Assert.Single(await h.TokensAsync(t => t.ListAsync(Ct)));
        Assert.False(browserRow.Unused);
        Assert.Equal((ExtensionBrowser.Chrome, ExtensionSystem.MacOs), (browserRow.Browser, browserRow.System));
    }

    // The extension of this folder, driven against the real host. A difference in a released version's file is an error;
    // a new version adds a file.
    [Fact]
    public async Task The_file_of_this_version_is_what_the_extension_sends()
    {
        using var manifest = JsonDocument.Parse(await File.ReadAllTextAsync(ExtensionFiles.Path("manifest.json"), Ct));
        var recorded = await ReadAsync(manifest.RootElement.GetProperty("version").GetString() + ".json");
        var steps = recorded["steps"]!.AsArray();
        // The tabs that the reader saves are the ones of the file's bodies.
        var bodies = steps.ToDictionary(step => (string)step!["name"]!, step => step!["body"]);
        Dictionary<string, object?> Tab(string name, params string[] fields) =>
            fields.ToDictionary(field => field, field => (object?)bodies[name]![field]!.DeepClone());
        await using var h = SaveHarness.Create(db);
        var values = new Dictionary<string, string> { ["{text}"] = await h.CreateUnusedTokenAsync() };
        using var host = h.Client(token: null);
        var sent = new List<IRequest>();
        var episodes = new List<Sent>();

        Task<ExtensionPage> OpenAsync(string file, string? code, object? tab = null, bool permitted = true) =>
            ExtensionPage.OpenAsync(browser, file, code, tab, permitted: permitted, brand: "Google Chrome");

        async Task<string> ConnectAsync(ExtensionPage options, string text)
        {
            options.Host = host;
            await options.Page.GetByLabel("Connection text").FillAsync($"{ExtensionPage.Address}/#{text}");
            await options.Page.GetByRole(AriaRole.Button, new() { Name = "Connect" }).ClickAsync();
            await Expect(options.Page.GetByText("This browser is connected to your Tokama")).ToBeVisibleAsync();
            return (await options.StoredCodeAsync())!;
        }

        await using (var options = await OpenAsync("options.html", code: null))
        {
            values["{code}"] = await ConnectAsync(options, values["{text}"]);
            sent.AddRange(options.Requests);
        }

        var code = values["{code}"];
        async Task SaveAsync(object tab, string title, params string[] then)
        {
            await using var popup = await OpenAsync("popup.html", code, tab);
            popup.Host = host;
            await popup.PressAsync("Save this page");
            foreach (var button in then)
            {
                await popup.PressAsync(button);
            }

            await Expect(popup.Page.Locator("#view .notice__title")).ToHaveTextAsync(title);
            sent.AddRange(popup.Requests);
        }

        await SaveAsync(Tab("save a page", "url", "title", "text"), "Saved");
        await SaveAsync(Tab("save a page", "url", "title", "text"), "Already saved");
        await SaveAsync(Tab("save a video", "url", "title", "segments"), "Saved");
        // An episode runs in the extension as Chromium runs it: asked first, then sent with its text.
        await using (var run = await ExtensionRun.StartAsync(code: code))
        {
            run.Host = host;
            var episode = bodies["save an episode"]!;
            await run.SaveAsync((string)episode["sound"]!, (string)episode["title"]!, (string)episode["url"]!);
            await run.UntilStateAsync("saved");
            episodes.AddRange(run.Requests);
        }

        var link = Tab("save a link", "url", "title");
        link["segments"] = Array.Empty<object>();
        await SaveAsync(link, "Removed", "Save the link only", "Undo");

        await using (var opened = await OpenAsync("options.html", code))
        {
            opened.Host = host;
            opened.Requests.Clear();
            await opened.Page.ReloadAsync();
            await Poll(() => opened.Requests.Count >= 1);
            sent.Add(opened.Requests[^1]);
        }

        // The permission was taken away: a new text, and the earlier code removes its own row.
        values["{text2}"] = await h.CreateUnusedTokenAsync();
        await using (var options = await OpenAsync("options.html", code, permitted: false))
        {
            await ConnectAsync(options, values["{text2}"]);
            await Poll(() => options.Requests.Count == 2);
            sent.AddRange(options.Requests);
        }

        var seen = new List<Sent>();
        foreach (var request in sent)
        {
            var headers = await request.AllHeadersAsync();
            seen.Add(new Sent(
                request.Method, new Uri(request.Url).AbsolutePath, headers["authorization"],
                headers.GetValueOrDefault("content-type"), request.PostData ?? ""));
        }

        // The episode's requests came from the other browser: they stand where the file has them.
        var at = steps.Select(step => (string)step!["name"]!).ToList().IndexOf("ask about an episode");
        if (at >= 0)
        {
            seen.InsertRange(at, episodes);
        }

        Assert.Equal(steps.Count, seen.Count);
        foreach (var (step, request) in steps.Zip(seen))
        {
            Assert.Equal((string)step!["method"]!, request.Method);
            var path = Regex.Escape((string)step["path"]!).Replace(@"\{id}", "[0-9]+", StringComparison.Ordinal);
            Assert.Matches("^" + path + "$", request.Path);
            var bearer = values.Aggregate((string)step["headers"]!["Authorization"]!, (filled, pair) => filled.Replace(pair.Key, pair.Value, StringComparison.Ordinal));
            Assert.Equal(bearer, request.Authorization);
            Assert.Equal((string?)step["headers"]!["Content-Type"], request.ContentType);
            var body = request.Body.Length > 0 ? JsonNode.Parse(request.Body) : null;
            Assert.True(JsonNode.DeepEquals(step["body"], body), $"{(string)step["name"]!}: {request.Body}");
        }
    }

    private static async Task Poll(Func<bool> done)
    {
        for (var i = 0; i < 100 && !done(); i++)
        {
            await Task.Delay(50, Ct);
        }

        Assert.True(done());
    }
}
