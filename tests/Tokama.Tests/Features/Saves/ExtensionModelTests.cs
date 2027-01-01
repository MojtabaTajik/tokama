using Tokama.Tests.Infrastructure;

namespace Tokama.Tests.Features.Saves;

/// <summary>How <c>recognizer/models.js</c> fetches a file of the listening model.</summary>
public sealed class ExtensionModelTests(BrowserFixture browser) : IClassFixture<BrowserFixture>
{
    // A stream that breaks off may fail with the browser's own words: the reader still hears that it was the model.
    [Theory]
    [InlineData("new Promise((_, refused) => signal.addEventListener('abort', () => refused(signal.reason)))", "asked")]
    [InlineData("""
        Promise.resolve(new Response(new ReadableStream({ start(stream) {
          stream.enqueue(new Uint8Array(1000));
          signal.addEventListener('abort', () => stream.error(new DOMException('The user aborted a request.', 'AbortError')));
        } })))
        """, "arrived")]
    public async Task A_fetch_that_gets_no_data_for_a_minute_is_given_up(string answer, string begun)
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
            async (answer) => {
              const respond = new Function('signal', `return ${answer}`);
              window.fetch = (address, { signal }) => { window.asked = true; return respond(signal); };
              const { model } = await import('/models.js');
              window.outcome = 'waiting';
              model('tinylid.bin.gz', () => { window.arrived = true; }).catch((error) => { window.outcome = error.message; });
            }
            """,
            answer);
        // The minute counts from here: on a slow machine the clock would otherwise move before it is set.
        await page.WaitForFunctionAsync("name => window[name] === true", begun);
        await page.Clock.RunForAsync(59_000);
        Assert.Equal("waiting", await page.EvaluateAsync<string>("() => window.outcome"));
        await page.Clock.RunForAsync(2_000);

        // engine.js tells the reader about the model by this beginning.
        await page.WaitForFunctionAsync("() => window.outcome.startsWith('model:')");
    }
}
