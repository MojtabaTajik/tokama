using Tokama.Tests.Infrastructure;

namespace Tokama.Tests.Features.Saves;

/// <summary>How <c>recognizer/models.js</c> fetches a file of the listening model.</summary>
public sealed class ExtensionModelTests(BrowserFixture browser) : IClassFixture<BrowserFixture>
{
    [Fact]
    public async Task A_fetch_that_gets_no_data_for_a_minute_is_given_up()
    {
        await using var context = await browser.NewContextAsync();
        var page = await context.NewPageAsync();
        // https, as an extension page: the cache that keeps the model is there.
        await context.RouteAsync("**/*", route => route.Request.Url.EndsWith("/models.js", StringComparison.Ordinal)
            ? route.FulfillAsync(new()
            {
                ContentType = "text/javascript; charset=utf-8",
                Path = ExtensionFiles.Path("recognizer/models.js"),
            })
            : route.FulfillAsync(new() { ContentType = "text/html; charset=utf-8", Body = "<title>model</title>" }));
        await page.Clock.InstallAsync();
        await page.GotoAsync("https://extension.test/");

        await page.EvaluateAsync(
            """
            async () => {
              window.fetch = (address, { signal } = {}) =>
                new Promise((_, refused) => signal?.addEventListener('abort', () => refused(signal.reason)));
              const { model } = await import('/models.js');
              window.outcome = 'waiting';
              model('tinylid.bin.gz', () => {}).catch((error) => { window.outcome = error.message; });
            }
            """);
        await page.Clock.RunForAsync(59_000);
        Assert.Equal("waiting", await page.EvaluateAsync<string>("() => window.outcome"));
        await page.Clock.RunForAsync(2_000);

        await page.WaitForFunctionAsync("() => window.outcome === 'model: no data'");
    }
}
