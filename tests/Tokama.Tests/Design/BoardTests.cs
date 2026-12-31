using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Playwright;
using Tokama.Shared.Versioning;
using Tokama.Shared.Web.Styling;
using Tokama.Tests.Architecture;
using Tokama.Tests.Infrastructure;

namespace Tokama.Tests.Design;

/// <summary>
/// The design boards in <c>docs/design/screens</c> are written from the running app with made-up rows: a board is a
/// page's own markup without its scripts, and one file serves both themes and every width. What is on them is in
/// <c>BoardList.cs</c>. This fails when a board differs from what the app renders now.
/// </summary>
public sealed partial class BoardTests(DatabaseFixture databases, BrowserFixture browser) : IClassFixture<BrowserFixture>
{
    private const string _folder = "docs/design/screens";

    private const string _write =
        "dotnet test --project tests/Tokama.Tests -- --filter-method '*BoardTests.Write_the_boards' --explicit only";

    // Every page shows the version that runs; it is made up, so that a release changes no board.
    private const string _version = "1.4.0";

    private const string _origin = "https://tokama.example";

    private static readonly string[] _appStyles = ["app.css"];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_boards_are_what_the_app_renders()
    {
        var folder = Path.Combine(ArchitectureTests.FindRepositoryRoot(), _folder);
        var made = await BuildAsync();
        var committed = Directory.Exists(folder) ? Boards(folder).Select(f => Path.GetFileName(f)!).ToList() : [];

        string[] wrong =
        [
            .. made.Where(f => !committed.Contains(f.Key)).Select(f => $"missing: {f.Key}"),
            .. committed.Where(name => !made.ContainsKey(name)).Select(name => $"no longer made: {name}"),
            .. made.Where(f => committed.Contains(f.Key)
                    && File.ReadAllText(Path.Combine(folder, f.Key)).ReplaceLineEndings("\n") != f.Value)
                .Select(f => $"stale: {f.Key}{FirstDifference(File.ReadAllText(Path.Combine(folder, f.Key)).ReplaceLineEndings("\n"), f.Value)}"),
        ];

        Assert.True(wrong.Length == 0, $"""
            The boards in {_folder} are not what the app renders. Do not edit them by hand; write them again with:
            {_write}
            {string.Join('\n', wrong.Order(StringComparer.Ordinal))}
            """);
    }

    [Fact(Explicit = true)]
    public async Task Write_the_boards()
    {
        var folder = Path.Combine(ArchitectureTests.FindRepositoryRoot(), _folder);
        var made = await BuildAsync();
        Directory.CreateDirectory(folder);
        foreach (var old in Boards(folder).Where(f => !made.ContainsKey(Path.GetFileName(f))))
        {
            File.Delete(old);
        }

        foreach (var (name, content) in made)
        {
            await File.WriteAllTextAsync(Path.Combine(folder, name), content, Ct);
        }
    }

    // Only the kinds of file that are written here: a file manager leaves files of its own in a folder it opened.
    private static IEnumerable<string> Boards(string folder) =>
        Directory.GetFiles(folder).Where(f => Path.GetExtension(f) is ".html" or ".css");

    private static string FirstDifference(string was, string now)
    {
        var at = was.AsSpan().CommonPrefixLength(now);
        string From(string text) => text.Substring(Math.Max(0, at - 40), Math.Min(120, text.Length - Math.Max(0, at - 40))).ReplaceLineEndings(" ");
        return $"\n  was: {From(was)}\n  now: {From(now)}";
    }

    /// <summary>File name to content. The scenes run side by side, each with a database and a host of its own.</summary>
    private async Task<Dictionary<string, string>> BuildAsync()
    {
        var made = new ConcurrentDictionary<string, string>(StringComparer.Ordinal);
        var failed = new ConcurrentBag<string>();
        var scenes = Scenes();
        Func<Task>[] work = [() => RenderExtensionAsync(made, failed), .. scenes.Select(s => (Func<Task>)(() => RenderAsync(s, made, failed)))];
        await Parallel.ForEachAsync(
            work,
            new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = Ct },
            async (render, _) => await render());
        Assert.True(failed.IsEmpty, "Boards could not be made:\n" + string.Join('\n', failed.Order(StringComparer.Ordinal)));

        var css = StyleBundle.Load(typeof(StyleBundle).Assembly, _ => true).Css;
        made["app.css"] = Relative(css).ReplaceLineEndings("\n");
        made["index.html"] = Index(scenes);
        return new(made, StringComparer.Ordinal);
    }

    private async Task RenderAsync(Scene scene, ConcurrentDictionary<string, string> made, ConcurrentBag<string> failed)
    {
        await using var db = new TestDb(databases);
        await db.InitializeAsync();
        await scene.Seed(db);

        using var certificate = BrowserFixture.Certificate();
        await using var factory = new TokamaWebFactory(
            db.ConnectionString,
            signIn: scene.SignedOut ? TestSignIn.Cookie : TestSignIn.Header,
            testServices: services =>
            {
                services.AddSingleton(AppVersion.Parse(_version)!);
                scene.Services?.Invoke(services);
            });
        factory.UseKestrel(o => o.Listen(IPAddress.Loopback, 0, listen => listen.UseHttps(certificate)));
        factory.StartServer();
        var address = new Uri(factory.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single());

        if (scene.Started is not null)
        {
            await scene.Started(factory.Services, db);
        }

        foreach (var board in scene.Boards)
        {
            await using var context = await browser.NewContextAsync(new BrowserNewContextOptions
            {
                BaseURL = address.ToString(),
                IgnoreHTTPSErrors = true,
                TimezoneId = "Europe/Amsterdam",
                Locale = "en-GB",
                ViewportSize = new() { Width = 1440, Height = 900 },
                ExtraHTTPHeaders = scene.SignedOut ? [] : new Dictionary<string, string> { [TestAuthHandler.HeaderName] = "1" },
            });
            var page = await context.NewPageAsync();
            page.SetDefaultTimeout(15_000);
            try
            {
                var answer = await page.GotoAsync(board.Path);
                if (answer!.Status != board.Status)
                {
                    throw new InvalidOperationException($"The page answered {answer.Status}, not {board.Status}.");
                }

                if (board.Do is not null)
                {
                    await board.Do(page);
                }

                if (board.Shows is not null)
                {
                    await page.Locator(board.Shows).First.WaitForAsync();
                    await page.WaitForLoadStateAsync();
                }

                made[board.Name + ".html"] = Clean(await page.EvaluateAsync<string>(_snapshot, new { styles = _appStyles, drop = "" }), address);
            }
            catch (Exception e) when (e is PlaywrightException or TimeoutException or InvalidOperationException)
            {
                failed.Add($"{board.Name} ({board.Path}): {e.Message.ReplaceLineEndings(" ")}");
            }
        }
    }

    // The app's files are read where they are in the repo, so no board holds a copy of a font or a picture.
    private static string Relative(string text) => text.Replace("/_content/Tokama/", "../../../src/Tokama/wwwroot/", StringComparison.Ordinal);

    // What differs from run to run or from machine to machine is replaced, and what is left of it fails the build.
    private static string Clean(string markup, Uri address)
    {
        var text = Relative(markup)
            // The links to the project's own page: a board is a drawing and leads nowhere.
            .Replace("https://github.com/" + SourceRepo.Path, _origin + "/source", StringComparison.Ordinal)
            .Replace(address.GetLeftPart(UriPartial.Authority), _origin, StringComparison.Ordinal)
            .Replace(address.Authority, "tokama.example", StringComparison.Ordinal);
        text = SaveAddresses().Replace(Versions().Replace(text, ""), "/article");
        var left = MachineTraces().Match(text);
        if (left.Success)
        {
            throw new InvalidOperationException($"A board may not hold '{left.Value}': …{text.Substring(Math.Max(0, left.Index - 80), 80)}");
        }

        return "<!DOCTYPE html>\n" + text.ReplaceLineEndings("\n") + "\n";
    }

    [GeneratedRegex(@"\?v=[\w-]+")]
    private static partial Regex Versions();

    // The review rows give their saves a new address on every run.
    [GeneratedRegex("/[0-9a-f]{32}(?![0-9a-f])")]
    private static partial Regex SaveAddresses();

    [GeneratedRegex(@"127\.0\.0\.1:\d|localhost:\d|[0-9a-f]{32}|[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-|/Users/|(?<!#)/home/|/var/folders|/tmp/")]
    private static partial Regex MachineTraces();

    // The markup as it stands: what was typed, ticked or opened is written into it, and feed icons, which come from the
    // database, are put into the board itself. The script a board gets does what no markup can: the theme, a dialog that
    // covers the page, a tab strip or a held-back save scrolled into view, and the mark on the book a link led to.
    private const string _snapshot = """
        async ({ styles, drop }) => {
          for (const img of document.images) {
            const src = img.getAttribute('src');
            if (!src || src.startsWith('/_content/') || src.startsWith('data:')) continue;
            const blob = await (await fetch(src)).blob();
            img.setAttribute('src', await new Promise((done) => {
              const reader = new FileReader();
              reader.onload = () => done(reader.result);
              reader.readAsDataURL(blob);
            }));
          }
          for (const el of document.querySelectorAll('input')) {
            if (el.type === 'checkbox' || el.type === 'radio') el.toggleAttribute('checked', el.checked);
            else if (el.type !== 'password' && el.type !== 'hidden' && el.type !== 'file') el.setAttribute('value', el.value);
          }
          for (const el of document.querySelectorAll('option')) el.toggleAttribute('selected', el.selected);
          for (const el of document.querySelectorAll('textarea')) el.textContent = el.value;
          for (const el of document.querySelectorAll('dialog:modal')) el.setAttribute('data-modal', '');
          const root = document.documentElement.cloneNode(true);
          root.removeAttribute('data-theme');
          // A board that took the focus would scroll the index page to itself.
          root.querySelectorAll('[autofocus]').forEach((e) => e.removeAttribute('autofocus'));
          root.querySelectorAll('script, link, base, dialog:not([open]), [role="tabpanel"][hidden], input[name="__RequestVerificationToken"]')
            .forEach((e) => e.remove());
          if (drop) root.querySelectorAll(drop).forEach((e) => e.remove());
          // The book a link led to is marked by the address alone. Other fragments only name a tab, which the markup shows.
          const fragment = location.hash.startsWith('#book-') && `if (!location.hash) location.hash = '${location.hash}';`;
          const script = document.createElement('script');
          script.textContent = [
            "document.documentElement.dataset.theme = new URLSearchParams(location.search).get('theme') || 'light';",
            "addEventListener('load', () => {",
            "  const phone = matchMedia('(max-width: 720px)').matches;",
            "  for (const d of document.querySelectorAll('dialog[open]')) if (phone || d.hasAttribute('data-modal')) { d.close(); d.showModal(); }",
            "  for (const t of document.querySelectorAll('[role=tab][aria-selected=true]')) t.parentElement.scrollLeft = t.offsetLeft - 16;",
            "  document.querySelector('[data-held]:not([hidden])')?.scrollIntoView({ block: 'center' });",
            "});",
            fragment,
          ].filter(Boolean).join('\n');
          root.querySelector('head').append(script, ...styles.map((href) => {
            const style = document.createElement('link');
            style.rel = 'stylesheet';
            style.href = href;
            return style;
          }));
          return root.outerHTML;
        }
        """;

    private static string Index(IReadOnlyList<Scene> scenes)
    {
        var index = new StringBuilder("""
            <!DOCTYPE html>
            <html lang="en">
            <head>
            <meta charset="utf-8">
            <title>Tokama boards</title>
            <style>
            body { margin: 0; padding: 32px; background: #7a7f8a; font: 16px system-ui, sans-serif; }
            h2 { margin: 48px 0 8px; }
            .row { display: flex; flex-wrap: wrap; align-items: flex-start; gap: 24px; margin-bottom: 32px; }
            .desktop { width: 576px; height: 360px; overflow: hidden; }
            .desktop iframe { width: 1440px; height: 900px; transform: scale(0.4); transform-origin: 0 0; border: 0; }
            .phone iframe { width: 390px; height: 844px; border: 0; }
            .popup iframe { width: 360px; height: 420px; border: 0; }
            .options iframe { width: 700px; height: 640px; border: 0; }
            </style>
            </head>
            <body>

            """.ReplaceLineEndings("\n"));
        string? heading = null;
        foreach (var scene in scenes)
        {
            if (scene.Heading != heading)
            {
                heading = scene.Heading;
                index.Append(CultureInfo.InvariantCulture, $"<h2>{heading}</h2>\n");
            }

            foreach (var board in scene.Boards)
            {
                index.Append(CultureInfo.InvariantCulture, $"<h3 id=\"{board.Name}\">{WebUtility.HtmlEncode(board.Title)}</h3>\n<div class=\"row\">\n");
                foreach (var (size, theme) in new[] { ("desktop", "light"), ("desktop", "dark"), ("phone", "light"), ("phone", "dark") })
                {
                    index.Append(CultureInfo.InvariantCulture,
                        $"<div class=\"{size}\"><iframe src=\"{board.Name}.html?theme={theme}\" title=\"{size}, {theme}\" loading=\"lazy\"></iframe></div>\n");
                }

                index.Append("</div>\n");
            }
        }

        index.Append(CultureInfo.InvariantCulture, $"<h2>{_extension}</h2>\n");
        foreach (var board in ExtensionBoards())
        {
            var size = board.File == "popup.html" ? "popup" : "options";
            index.Append(CultureInfo.InvariantCulture,
                $"<h3 id=\"{board.Name}\">{WebUtility.HtmlEncode(board.Title)}</h3>\n<div class=\"{size}\"><iframe src=\"{board.Name}.html\" title=\"{size}\" loading=\"lazy\"></iframe></div>\n");
        }

        return index.Append("</body>\n</html>\n").ToString();
    }
}
