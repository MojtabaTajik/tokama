using System.Text.Json;
using Microsoft.Playwright;
using Tokama.Tests.Infrastructure;

namespace Tokama.Tests.Features.Saves;

/// <summary>
/// The extension's own pages in a browser, with a stub for <c>chrome</c> and for the save API. The files and the API
/// have two origins, as in Chrome, and every request is answered here: nothing reaches the network.
/// </summary>
internal sealed class ExtensionPage : IAsyncDisposable
{
    public const string Code = "tks_Zk3vQ9mN2xLr8TcY5wHb7JdP1sAf4GuE6oKi0XnMqAb";

    /// <summary>The person's Tokama: plain http with a port, as in a home network.</summary>
    public const string Address = "http://tokama.example:8080";

    /// <summary>What the extension asks Chrome for, for that address.</summary>
    public const string Pattern = Address + "/*";

    private const string _files = "http://extension.test/ext/";

    /// <summary>
    /// <c>chrome</c> as far as the extension uses it. What it was asked is in <c>window.asked</c>. Every answer comes a
    /// turn of the event loop later, as Chrome's do.
    /// </summary>
    private const string _chrome =
        """
        ([code, tab, level, permitted, brand, address, pattern]) => {
          window.asked = { scripts: 0, files: [], opened: [], options: 0, requested: [], removed: [], messages: [] };
          const changed = [];
          // The list of episodes, as background.js would keep it.
          window.episodes = (jobs) => {
            window.stored.episodes = jobs;
            for (const listener of changed) listener({ episodes: { newValue: jobs } }, 'local');
          };
          window.stored = code ? { address, code, level } : {};
          window.granted = code && permitted ? [pattern] : [];
          Object.defineProperty(Navigator.prototype, 'userAgentData', { configurable: true, get: () => ({
            brands: [{ brand: 'Not/A)Brand' }, { brand: 'Chromium' }, { brand }], platform: 'macOS' }) });
          // The page's own timer, kept before a test replaces the clock.
          const timer = window.setTimeout.bind(window);
          const later = () => new Promise((done) => timer(done));
          // True while the click or the submit is still being handled: Chrome asks for a permission only then.
          for (const type of ['click', 'submit']) {
            document.addEventListener(type, () => { window.inEvent = true; timer(() => { window.inEvent = false; }); }, true);
          }
          window.chrome = {
            storage: { local: {
              get: async (keys) => { await later(); return Object.fromEntries([keys].flat().filter((key) => key in window.stored).map((key) => [key, window.stored[key]])); },
              set: async (values) => { await later(); Object.assign(window.stored, values); },
              remove: async (keys) => { await later(); for (const key of [keys].flat()) delete window.stored[key]; },
            }, onChanged: { addListener: (listener) => changed.push(listener) } },
            permissions: {
              contains: async ({ origins }) => { await later(); return origins.every((origin) => window.granted.includes(origin)); },
              request: ({ origins }) => {
                window.asked.requested.push(...origins);
                window.asked.inEvent = window.inEvent;
                // A test holds the answer back with window.ask, or sets window.allow to false or 'throws'.
                return (window.ask ?? Promise.resolve(window.allow ?? true)).then((answer) => {
                  if (answer === 'throws') throw new Error('Chrome says no');
                  if (answer) window.granted.push(...origins);
                  return answer;
                });
              },
              remove: async ({ origins }) => {
                window.asked.removed.push(...origins);
                window.granted = window.granted.filter((origin) => !origins.includes(origin));
                return true;
              },
            },
            runtime: {
              openOptionsPage: async () => { window.asked.options++; },
              sendMessage: async (message) => { await later(); window.asked.messages.push(message); },
            },
            tabs: { query: async () => [{ id: 1, url: tab?.url }], create: async (what) => { window.asked.opened.push(what.url); } },
            scripting: { executeScript: async ({ files }) => {
              window.asked.scripts++;
              window.asked.files.push(...(files ?? []));
              // A tab that is still loading: Chrome answers when it has finished.
              if (window.loading) await window.loading;
              if (tab === 'refused') throw new Error('Cannot access a chrome:// URL');
              return [{ result: tab }];
            } },
          };
        }
        """;

    private readonly IBrowserContext _context;

    private ExtensionPage(IBrowserContext context, IPage page)
    {
        _context = context;
        Page = page;
    }

    public IPage Page { get; }

    /// <summary>The requests to the API, in order.</summary>
    public List<IRequest> Requests { get; } = [];

    /// <summary>The answer to the next API requests; null is no connection.</summary>
    public Func<IRequest, RouteFulfillOptions?> Answer { get; set; } = _ => null;

    /// <summary>When set, the API requests go to this host and <see cref="Answer"/> is not used.</summary>
    public HttpClient? Host { get; set; }

    /// <summary>Holds the answers back until it completes.</summary>
    public Task Hold { get; set; } = Task.CompletedTask;

    /// <summary>What <c>tokama.js</c> names as its own level, when a test serves another.</summary>
    private int? _ownLevel;

    /// <param name="code">The stored connection's code, or null for a browser that never connected.</param>
    /// <param name="tab">What <c>extract()</c> returns in the reader's tab; <c>"refused"</c> for a tab no extension may read.</param>
    /// <param name="level">The level of the last answer, as stored.</param>
    /// <param name="permitted">False when the permission was taken away in Chrome.</param>
    /// <param name="ownLevel">Serves the extension as one written for this level.</param>
    /// <param name="answer">The <see cref="Answer"/> from the start, for a page that sends when it opens.</param>
    public static async Task<ExtensionPage> OpenAsync(
        BrowserFixture browser, string file, string? code = Code, object? tab = null, int level = 1, bool permitted = true,
        string brand = "Microsoft Edge", int? ownLevel = null,
        Func<IRequest, RouteFulfillOptions?>? answer = null)
    {
        var context = await browser.NewContextAsync();
        var page = await context.NewPageAsync();
        var extension = new ExtensionPage(context, page) { _ownLevel = ownLevel };
        if (answer is not null)
        {
            extension.Answer = answer;
        }

        await context.RouteAsync("**/*", extension.ServeAsync);
        object?[] stored = [code, tab, level, permitted, brand, Address, Pattern];
        await context.AddInitScriptAsync($"({_chrome})({JsonSerializer.Serialize(stored)})");
        await page.GotoAsync(_files + file);
        return extension;
    }

    /// <param name="level">The answer's <c>Tokama-Api</c>; null for an answer that isn't Tokama's.</param>
    public static RouteFulfillOptions Reply(int status, string? body = null, string? retryAfter = null, string? level = "1")
    {
        var headers = new Dictionary<string, string>
        {
            // Chrome asks neither of an extension with the permission; this page stands in for one.
            ["Access-Control-Allow-Origin"] = "*",
            ["Access-Control-Expose-Headers"] = "Tokama-Api, Retry-After",
        };
        if (level is not null)
        {
            headers["Tokama-Api"] = level;
        }

        if (retryAfter is not null)
        {
            headers["Retry-After"] = retryAfter;
        }

        return new RouteFulfillOptions { Status = status, Body = body, ContentType = "application/json", Headers = headers };
    }

    /// <summary>A click as a reader makes it: a new view takes no press for its first 500 ms.</summary>
    public async Task PressAsync(string button)
    {
        var found = Page.GetByRole(AriaRole.Button, new() { Name = button });
        await Assertions.Expect(found).ToBeVisibleAsync();
        await Page.WaitForTimeoutAsync(550);
        await found.ClickAsync();
    }

    public Task<string?> StoredCodeAsync() => Page.EvaluateAsync<string?>("() => window.stored.code ?? null");

    /// <summary>A list of <c>window.asked</c>.</summary>
    public Task<string[]> AskedAsync(string name) => Page.EvaluateAsync<string[]>("name => window.asked[name]", name);

    /// <summary>Sets the list of episodes, and tells the page, once it listens.</summary>
    public async Task EpisodesAsync(params object[] jobs)
    {
        // The popup listens once its script ran, and has its first view then.
        await Assertions.Expect(Page.Locator("#view > *").First).ToBeAttachedAsync();
        await Page.EvaluateAsync("jobs => window.episodes(JSON.parse(jobs))", JsonSerializer.Serialize(jobs));
    }

    /// <summary>What was sent to background.js, but for the word that the popup is open.</summary>
    public async Task<string[]> MessagesAsync() =>
        await Page.EvaluateAsync<string[]>("() => window.asked.messages.filter((m) => m.cmd !== 'open').map((m) => JSON.stringify(m))");

    public ValueTask DisposeAsync() => _context.DisposeAsync();

    /// <summary>The request as the browser built it, with its method, its code and its body.</summary>
    private static async Task<RouteFulfillOptions> ForwardAsync(HttpClient host, IRequest request)
    {
        using var message = new HttpRequestMessage(new HttpMethod(request.Method), new Uri(request.Url).PathAndQuery);
        var headers = await request.AllHeadersAsync();
        message.Headers.TryAddWithoutValidation("Authorization", headers["authorization"]);
        if (request.PostDataBuffer is { } body)
        {
            message.Content = new ByteArrayContent(body);
            message.Content.Headers.TryAddWithoutValidation("Content-Type", headers["content-type"]);
        }

        using var response = await host.SendAsync(message);
        return Reply(
            (int)response.StatusCode, await response.Content.ReadAsStringAsync(),
            level: response.Headers.TryGetValues("Tokama-Api", out var level) ? level.Single() : null);
    }

    private async Task ServeAsync(IRoute route)
    {
        var url = route.Request.Url;
        if (url.StartsWith(_files, StringComparison.Ordinal))
        {
            var file = url[_files.Length..];
            if (file == "tokama.js" && _ownLevel is { } own)
            {
                var script = await File.ReadAllTextAsync(ExtensionFiles.Path(file));
                Assert.Contains("export const LEVEL = 1;", script, StringComparison.Ordinal);
                await route.FulfillAsync(new RouteFulfillOptions
                {
                    ContentType = "text/javascript; charset=utf-8",
                    Body = script.Replace("export const LEVEL = 1;", $"export const LEVEL = {own};", StringComparison.Ordinal),
                });
                return;
            }

            await route.FulfillAsync(new RouteFulfillOptions { Path = ExtensionFiles.Path(file) });
        }
        else if (new Uri(url).AbsolutePath.StartsWith("/api/", StringComparison.Ordinal))
        {
            // Every host, so that a test sees a request that goes to the wrong one.
            Requests.Add(route.Request);
            await Hold;
            if ((Host is null ? Answer(route.Request) : await ForwardAsync(Host, route.Request)) is { } answer)
            {
                await route.FulfillAsync(answer);
            }
            else
            {
                await route.AbortAsync();
            }
        }
        else
        {
            await route.AbortAsync();
        }
    }
}
