using System.Collections.Concurrent;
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

        return
        [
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
