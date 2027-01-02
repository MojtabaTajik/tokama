using System.Diagnostics;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.FileProviders;
using Microsoft.Playwright;
using Tokama.Shared.Versioning;
using Tokama.Tests.Architecture;
using Tokama.Tests.Infrastructure;

namespace Tokama.Tests.Site;

/// <summary>
/// The project page as <c>site/build.sh</c> builds it, served under <c>/tokama/</c> as on github.io. Its links are
/// relative, so what works there also works at the root of a domain.
/// </summary>
public sealed partial class ProjectPageTests(BrowserFixture browser) : IClassFixture<BrowserFixture>, IAsyncLifetime
{
    private static readonly string _root = ArchitectureTests.FindRepositoryRoot();
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("tokama-site-");
    private LocalHttpServer? _server;

    // The Chrome Web Store holds the address of the privacy page: it never moves.
    public static TheoryData<string> Pages => ["", "privacy/"];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string Out => Path.Combine(_folder.FullName, "out");

    public async ValueTask InitializeAsync()
    {
        using var build = Process.Start(new ProcessStartInfo("bash", [Path.Combine(_root, "site", "build.sh"), Out])
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        })!;
        var output = build.StandardOutput.ReadToEndAsync(Ct);
        var errors = build.StandardError.ReadToEndAsync(Ct);
        await build.WaitForExitAsync(Ct);
        Assert.True(build.ExitCode == 0, await output + await errors);
        _server = await LocalHttpServer.StartAsync(app => app.UseFileServer(new FileServerOptions
        {
            RequestPath = "/tokama",
            FileProvider = new PhysicalFileProvider(Out),
        }));
    }

    public async ValueTask DisposeAsync()
    {
        if (_server is not null)
        {
            await _server.DisposeAsync();
        }

        _folder.Delete(recursive: true);
    }

    [Theory]
    [MemberData(nameof(Pages))]
    public async Task A_page_loads_only_its_own_files_and_none_is_missing(string path)
    {
        foreach (var scheme in new[] { ColorScheme.Light, ColorScheme.Dark })
        {
            await using var context = await browser.NewContextAsync();
            var page = await context.NewPageAsync();
            List<string> bad = [];
            page.Request += (_, r) => { if (!r.Url.StartsWith(Url("").AbsoluteUri, StringComparison.Ordinal)) { bad.Add(r.Url); } };
            page.Response += (_, r) => { if (r.Status >= 400) { bad.Add($"{r.Status} {r.Url}"); } };
            page.Console += (_, m) => { if (m.Type is "error") { bad.Add(m.Text); } };
            await OpenAsync(page, path, scheme, 1280);

            Assert.Empty(bad);
            Assert.True(await page.EvaluateAsync<bool>("() => document.fonts.check('16px Inter') && document.fonts.size > 0"));
            Assert.Equal(0, await page.Locator("script, style, [style], iframe, form").CountAsync());
        }
    }

    [Theory]
    [MemberData(nameof(Pages))]
    public async Task A_page_has_the_apps_colours_in_both_themes_and_fits_a_phone(string path)
    {
        foreach (var (scheme, theme) in new[] { (ColorScheme.Light, "light"), (ColorScheme.Dark, "dark") })
        {
            await using var context = await browser.NewContextAsync();
            var page = await context.NewPageAsync();
            await OpenAsync(page, path, scheme, 360);

            var css = await File.ReadAllTextAsync(
                Path.Combine(_root, "src", "Tokama", "Styles", "Shared", "Tokens", "Themes", theme + ".css"), Ct);
            Assert.Equal(
                Background().Match(css).Groups[1].Value,
                await page.EvaluateAsync<string>("() => getComputedStyle(document.documentElement).getPropertyValue('--color-bg').trim()"));
            Assert.True(await page.EvaluateAsync<bool>("() => document.documentElement.scrollWidth <= innerWidth"), theme);
        }
    }

    [Fact]
    public async Task Every_link_leads_to_a_page_here_or_to_the_repo()
    {
        await using var context = await browser.NewContextAsync();
        var page = await context.NewPageAsync();
        foreach (var path in Pages)
        {
            await OpenAsync(page, path, ColorScheme.Light, 1280);
            foreach (var link in await page.EvaluateAsync<string[]>("() => [...document.querySelectorAll('a')].map(a => a.href)"))
            {
                if (link.StartsWith(SourceRepo.Url, StringComparison.Ordinal))
                {
                    var parts = link[SourceRepo.Url.Length..].Split('#', 2);
                    var file = parts[0];
                    Assert.True(
                        file is "" or "/issues" or "/releases"
                        || (file.StartsWith("/blob/main/", StringComparison.Ordinal) && File.Exists(Path.Combine(_root, file["/blob/main/".Length..]))),
                        link);
                    if (parts.Length == 2)
                    {
                        var headings = Heading().Matches(await File.ReadAllTextAsync(Path.Combine(_root, file["/blob/main/".Length..]), Ct))
                            .Select(m => m.Groups[1].Value.Trim().ToLowerInvariant().Replace(' ', '-'));
                        Assert.Contains(parts[1], headings);
                    }
                }
                else
                {
                    var parts = link.Split('#', 2);
                    Assert.Contains(parts[0], new[] { Url("").AbsoluteUri, Url("privacy/").AbsoluteUri });
                    if (parts.Length == 2)
                    {
                        Assert.Equal(1, await page.Locator($"[id='{parts[1]}']").CountAsync());
                    }
                }
            }
        }
    }

    // The page takes the app's styles at each build: a token or a class renamed there must not pass unseen.
    [Fact]
    public async Task Every_token_and_class_the_pages_use_is_in_the_built_stylesheet()
    {
        var css = Comment().Replace(await File.ReadAllTextAsync(Path.Combine(Out, "site.css"), Ct), "");
        var defined = Definition().Matches(css).Select(m => m.Groups[1].Value).ToHashSet();
        Assert.Empty(Use().Matches(css).Select(m => m.Groups[1].Value).Where(token => !defined.Contains(token)).Distinct());

        List<string> unstyled = [];
        foreach (var path in Pages)
        {
            var html = await File.ReadAllTextAsync(Path.Combine(Out, path, "index.html"), Ct);
            unstyled.AddRange(ClassList().Matches(html)
                .SelectMany(m => m.Groups[1].Value.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                .Where(name => !Regex.IsMatch(css, $@"\.{Regex.Escape(name)}(?![\w-])")));
        }

        Assert.Empty(unstyled.Distinct());
    }

    [Fact]
    public async Task Each_command_on_the_page_is_also_in_the_install_guide()
    {
        await using var context = await browser.NewContextAsync();
        var page = await context.NewPageAsync();
        await OpenAsync(page, "", ColorScheme.Light, 1280);
        var commands = await page.Locator("code.site__command").AllTextContentsAsync();
        var guide = await File.ReadAllTextAsync(Path.Combine(_root, "docs", "install.md"), Ct);
        var lines = ShellBlock().Matches(guide)
            .SelectMany(m => m.Groups[1].Value.Split('\n', StringSplitOptions.TrimEntries))
            .ToHashSet();

        // The line twice and the three steps by hand.
        Assert.Equal(5, commands.Count);
        Assert.All(commands, command => Assert.Contains(command, lines));
    }

    // No browser loads this picture with the page: only the sites that show a link to it do.
    [Fact]
    public async Task The_picture_for_a_link_to_the_page_is_there()
    {
        await using var context = await browser.NewContextAsync();
        var page = await context.NewPageAsync();
        await OpenAsync(page, "", ColorScheme.Light, 1280);

        var picture = await page.Locator("meta[property='og:image']").GetAttributeAsync("content");

        // The other sites need the whole address. A relative one is no absolute Uri and throws here.
        var address = new Uri(picture!, UriKind.Absolute);
        Assert.True(File.Exists(Path.Combine(Out, address.AbsolutePath.TrimStart('/'))), picture);
    }

    private Uri Url(string path) => _server!.Url("tokama/" + path);

    private async Task OpenAsync(IPage page, string path, ColorScheme scheme, int width)
    {
        await page.EmulateMediaAsync(new() { ColorScheme = scheme });
        await page.SetViewportSizeAsync(width, 900);
        // Pictures below the fold load late: the whole page has to have been in view.
        await page.GotoAsync(Url(path).AbsoluteUri);
        await page.EvaluateAsync("() => document.querySelectorAll('img').forEach(i => i.loading = 'eager')");
        await page.WaitForLoadStateAsync(LoadState.NetworkIdle);
    }

    [GeneratedRegex(@"--color-bg:\s*([^;]+);")]
    private static partial Regex Background();

    [GeneratedRegex(@"/\*.*?\*/", RegexOptions.Singleline)]
    private static partial Regex Comment();

    [GeneratedRegex(@"(?<![\w-])(--[\w-]+)\s*:")]
    private static partial Regex Definition();

    [GeneratedRegex(@"var\(\s*(--[\w-]+)")]
    private static partial Regex Use();

    [GeneratedRegex(@"^```sh\r?\n(.*?)^```", RegexOptions.Multiline | RegexOptions.Singleline)]
    private static partial Regex ShellBlock();

    [GeneratedRegex(@"^#+ (.+)$", RegexOptions.Multiline)]
    private static partial Regex Heading();

    [GeneratedRegex("class=\"([^\"]*)\"")]
    private static partial Regex ClassList();
}
