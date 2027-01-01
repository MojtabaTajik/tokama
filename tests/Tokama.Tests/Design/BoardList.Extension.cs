using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Playwright;
using Tokama.Tests.Features.Saves;

namespace Tokama.Tests.Design;

/// <summary>
/// The extension's own pages, each brought to its state by its own scripts, with a stub for <c>chrome</c> and made-up
/// answers. Their boards link the stylesheets in <c>extension/</c> and follow the device's theme.
/// </summary>
public sealed partial class BoardTests
{
    private const string _extension = "The browser extension";

    private sealed record ExtensionBoard(string Name, string Title, string Shows)
    {
        public string File { get; init; } = "popup.html";

        public string? Code { get; init; } = ExtensionPage.Code;

        public object? Tab { get; init; } = new
        {
            url = "https://example.org/heat-pump-bills",
            title = "What a year of heat-pump bills looks like in a 1930s house",
            text = string.Join(' ', Enumerable.Repeat("The bills before and after, month by month.", 10)),
        };

        public bool Permitted { get; init; } = true;

        public int? OwnLevel { get; init; }

        public Func<IRequest, RouteFulfillOptions?>? Answer { get; init; }

        public Func<ExtensionPage, Task>? Do { get; init; }
    }

    private static ExtensionBoard[] ExtensionBoards()
    {
        static RouteFulfillOptions Saved() => ExtensionPage.Reply(201, """{"id":7,"state":"saved"}""");
        static Task Save(ExtensionPage popup) => popup.PressAsync("Save this page");
        static ExtensionBoard Pressed(string name, string title, string shows, Func<IRequest, RouteFulfillOptions?> answer) =>
            new(name, title, shows) { Answer = answer, Do = Save };
        static ExtensionBoard Options(string name, string title, string shows) =>
            new(name, title, shows) { File = "options.html", Answer = _ => ExtensionPage.Reply(204) };

        // A page with sound, and an episode in the list that background.js keeps.
        static object Sound(string name, string title, int seconds, bool playing = false) =>
            new { sound = $"https://example.org/{name}.mp3", title, seconds, playing };
        static object Podcast(params object[] sounds) =>
            new { url = "https://example.org/easy-miles", sounds, more = false, feeds = Array.Empty<string>() };
        var easyMiles = Sound("easy-miles", "Why easy miles make you faster", 3100);
        static object Episode(string state, object values)
        {
            var job = JsonSerializer.SerializeToNode(new
            {
                id = "one",
                state,
                episode = new
                {
                    url = "https://example.org/easy-miles",
                    sound = "https://example.org/easy-miles.mp3",
                    title = "Why easy miles make you faster",
                    seconds = 3100,
                },
            })!.AsObject();
            foreach (var (name, value) in JsonSerializer.SerializeToNode(values)!.AsObject())
            {
                job[name] = value?.DeepClone();
            }

            return job;
        }

        ExtensionBoard Saving(string name, string title, string shows, string state, object values) =>
            new(name, title, shows) { Tab = Podcast(easyMiles), Do = popup => popup.EpisodesAsync(Episode(state, values)) };

        return
        [
            new("popup-episode", "Popup: a page with an episode", "text=Save this episode") { Tab = Podcast(easyMiles) },
            new("popup-episodes", "Popup: a page with several episodes", "text=3 episodes on this page")
            {
                Tab = Podcast(
                    Sound("bread", "Bread, salt and time", 2460, playing: true), easyMiles,
                    Sound("hills", "Running the hills without hating them", 3900)),
            },
            Saving("popup-episode-ask", "Popup: before Chrome asks for a site", "text=Chrome will ask", "ask",
                new { host = "sounds.example.org" }),
            Saving("popup-episode-denied", "Popup: Chrome didn’t allow the site", "text=Ask again", "asked",
                new { host = "sounds.example.org" }),
            Saving("popup-episode-model", "Popup: fetching the listening model", "text=Getting ready:", "running",
                new { phase = "model", done = 14_000_000, total = 38_016_698 }),
            Saving("popup-episode-running", "Popup: transcribing", "text=Transcribing:", "running",
                new { phase = "text", done = 750, total = 3100 }),
            Saving("popup-episode-saved", "Popup: the episode is saved", "text=Saved", "saved", new { }),
            Saving("popup-episode-ready", "Popup: saved with the podcast’s transcript", "text=had a transcript ready", "saved",
                new { ready = true }),
            Saving("popup-episode-unsent", "Popup: transcribed, but not saved yet", "text=The text is kept.", "unsent",
                new { why = "unreachable" }),
            Saving("popup-episode-load", "Popup: the sound couldn’t be loaded", "text=couldn’t be loaded", "failed",
                new { reason = "load" }),
            Saving("popup-episode-format", "Popup: a sound format that isn’t supported", "text=format isn’t supported", "failed",
                new { reason = "format" }),
            Saving("popup-episode-language", "Popup: a language that isn’t supported", "text=language yet", "failed",
                new { reason = "language" }),
            Saving("popup-episode-long", "Popup: an episode that is too long", "text=longer than 6 hours", "failed",
                new { reason = "long" }),
            new("popup-episodes-running", "Popup: a long list while one is transcribed", "text=Transcribing:")
            {
                Tab = Podcast([.. Enumerable.Range(1, 8).Select(i => Sound($"part-{i}", $"The long proof, part {i}", 3480))]),
                Do = popup => popup.EpisodesAsync(Episode("running", new { phase = "text", done = 750, total = 3100 })),
            },
            Saving("popup-episode-closed", "Popup: the browser was closed", "text=Start again", "failed",
                new { reason = "closed" }),
            Saving("popup-episode-outdated", "Popup: Tokama is too old for episodes", "text=needs a newer Tokama", "failed",
                new { reason = "outdated" }),
            new("popup-connect", "Popup: not connected", "text=Connect this browser to your Tokama") { Code = null },
            new("popup-ready", "Popup: ready to save", "text=Save this page"),
            Pressed("popup-saved", "Popup: saved, with Undo", "text=Undo", _ => Saved()),
            new("popup-removed", "Popup: after Undo", "text=This page isn’t saved.")
            {
                Answer = r => r.Method == "POST" ? Saved() : ExtensionPage.Reply(204),
                Do = async popup =>
                {
                    await Save(popup);
                    await popup.PressAsync("Undo");
                },
            },
            Pressed("popup-already", "Popup: saved before", "text=Already saved",
                _ => ExtensionPage.Reply(200, """{"state":"already_saved"}""")),
            new("popup-link", "Popup: no text to read, saved as a link", "text=Saved as a link")
            {
                Tab = new { url = "https://example.org/map", title = "Lake loop: trail map", text = "A map." },
                Answer = _ => Saved(),
                Do = Save,
            },
            new("popup-no-transcript", "Popup: a video without a transcript", "text=This video has no transcript")
            {
                Tab = new { url = "https://www.youtube.com/watch?v=made-up", title = "Sharpening a plane iron", segments = Array.Empty<object>() },
                Do = Save,
            },
            new("popup-cannot-save", "Popup: a page that can’t be saved", "text=This page can’t be saved") { Tab = null, Do = Save },
            Pressed("popup-limit", "Popup: the daily limit", "text=saves today",
                _ => ExtensionPage.Reply(429, """{"limit":30}""", retryAfter: "32400")),
            Pressed("popup-unreachable", "Popup: no answer from Tokama", "text=No answer from", _ => null),
            Pressed("popup-refused", "Popup: the connection was removed", "text=isn’t connected any more", _ => ExtensionPage.Reply(401)),
            new("popup-no-permission", "Popup: Chrome took the permission away", "text=Allow again") { Permitted = false },
            Pressed("popup-update-extension", "Popup: the extension is too old", "text=Update the extension",
                _ => ExtensionPage.Reply(201, "{}", level: "9")),
            new("popup-update-app", "Popup: Tokama is too old", "text=Update Tokama, then save again")
            {
                OwnLevel = 3,
                Answer = _ => ExtensionPage.Reply(204),
            },
            Options("options-paste", "Options: paste the connection text", "text=Paste the connection text") with { Code = null },
            Options("options-wrong-text", "Options: not a connection text", "text=isn’t a connection text") with
            {
                Code = null,
                Do = async options =>
                {
                    await options.Page.Locator("#code").FillAsync("not a connection text");
                    await options.PressAsync("Connect");
                },
            },
            Options("options-connected", "Options: connected", "text=This browser is connected"),
            Options("options-disconnected", "Options: after Disconnect", "text=Disconnected") with
            {
                Do = options => options.PressAsync("Disconnect"),
            },
        ];
    }

    private async Task RenderExtensionAsync(ConcurrentDictionary<string, string> made, ConcurrentBag<string> failed)
    {
        foreach (var board in ExtensionBoards())
        {
            try
            {
                await using var extension = await ExtensionPage.OpenAsync(
                    browser, board.File, board.Code, board.Tab, permitted: board.Permitted, ownLevel: board.OwnLevel,
                    answer: board.Answer);
                extension.Page.SetDefaultTimeout(15_000);
                if (board.Do is not null)
                {
                    await board.Do(extension);
                }

                await extension.Page.Locator(board.Shows).First.WaitForAsync();
                string[] styles = ["../../../extension/base.css", $"../../../extension/{Path.ChangeExtension(board.File, ".css")}"];
                var markup = await extension.Page.EvaluateAsync<string>(_snapshot, new { styles, drop = "template, [hidden]" });
                made[board.Name + ".html"] = Clean(markup, new Uri("http://extension.test/"));
            }
            catch (Exception e) when (e is PlaywrightException or TimeoutException or InvalidOperationException)
            {
                failed.Add($"{board.Name} ({board.File}): {e.Message.ReplaceLineEndings(" ")}");
            }
        }
    }
}
