using Microsoft.EntityFrameworkCore;
using Microsoft.Playwright;
using Tokama.Tests.Infrastructure;
using static Microsoft.Playwright.Assertions;

namespace Tokama.Tests.Features.Interests.PickQuiz;

/// <summary>The quiz in a real browser: where the reader is after a press.</summary>
public sealed class PickQuizScriptTests(TestDb db, BrowserFixture browser) : IClassFixture<TestDb>, IClassFixture<BrowserFixture>
{
    [Fact]
    public async Task An_answer_keeps_the_scroll_place()
    {
        await QuizSeed.InsertAsync(db, picked: 10, leftOut: 10, new(2026, 12, 19, 7, 0, 0, TimeSpan.Zero));
        await using var session = await browser.OpenAsync(db.ConnectionString);
        var page = session.Page;
        await page.GotoAsync("/interests");
        await page.GetByRole(AriaRole.Button, new() { Name = "Check my picks" }).ClickAsync();
        await page.WaitForURLAsync("**/interests/check");
        var yes = page.Locator("#a10 button[value=yes]");
        // In the middle of the window, so that neither the bar nor the jump to #a10 puts it there again by chance.
        await yes.EvaluateAsync("e => e.scrollIntoView({ block: 'center', behavior: 'instant' })");
        var before = await page.EvaluateAsync<int>("Math.round(window.scrollY)");

        await yes.ClickAsync();

        await page.WaitForURLAsync("**/interests/check#a10");
        await Expect(yes).ToHaveAttributeAsync("aria-pressed", "true");
        await page.WaitForFunctionAsync("y => Math.abs(window.scrollY - y) < 2", before);
    }

    [Fact]
    public async Task Asking_for_the_result_too_early_focuses_the_message_and_its_link_leads_to_the_first_open_article()
    {
        await QuizSeed.InsertAsync(db, picked: 10, leftOut: 10, new(2026, 12, 19, 7, 0, 0, TimeSpan.Zero));
        await using var session = await browser.OpenAsync(db.ConnectionString);
        var page = session.Page;
        // So low that the bar does not stick: the message is at the end of the page.
        await page.SetViewportSizeAsync(390, 500);
        await page.GotoAsync("/interests");
        await page.GetByRole(AriaRole.Button, new() { Name = "Check my picks" }).ClickAsync();
        await page.WaitForURLAsync("**/interests/check");

        await page.GetByRole(AriaRole.Link, new() { Name = "See how Tokama did" }).ClickAsync();

        var message = page.GetByRole(AriaRole.Status);
        await Expect(message).ToBeFocusedAsync();
        await Expect(message).ToBeInViewportAsync();
        await page.GetByRole(AriaRole.Link, new() { Name = "Go to the next one" }).ClickAsync();
        await Expect(page.Locator("#a1 .row__title")).ToBeInViewportAsync();
    }

    /// <summary>The message of an early press is longer than the hint it replaces: the button must not move for it.</summary>
    [Theory]
    [InlineData(1280, 8)]
    [InlineData(1024, 8)]
    [InlineData(1024, 1)]
    [InlineData(390, 8)]
    public async Task The_result_button_stays_where_it_is_when_the_message_shows(int width, int open)
    {
        await QuizSeed.InsertAsync(db, picked: 10, leftOut: 10, new(2026, 12, 19, 7, 0, 0, TimeSpan.Zero));
        await using var session = await browser.OpenAsync(db.ConnectionString);
        var page = session.Page;
        await page.SetViewportSizeAsync(width, 844);
        await page.GotoAsync("/interests/check");
        await page.GetByRole(AriaRole.Button, new() { Name = "Check my picks" }).ClickAsync();
        await page.WaitForURLAsync("**/interests/check");

        await using (var context = db.NewContext())
        {
            await context.QuizArticles
                .ExecuteUpdateAsync(
                    set => set.SetProperty(a => a.Answer, a => a.Position > open ? true : (bool?)null),
                    TestContext.Current.CancellationToken);
        }

        await page.GotoAsync("/interests/check");
        var button = page.GetByRole(AriaRole.Link, new() { Name = "See how Tokama did" });
        var before = (await button.BoundingBoxAsync())!;

        await button.ClickAsync();

        await Expect(page.GetByRole(AriaRole.Status)).ToContainTextAsync(open == 1 ? "Answer the last one first." : "Answer the other 8 first.");
        var after = (await button.BoundingBoxAsync())!;
        Assert.Equal(before.X, after.X, 1f);
        Assert.Equal(before.Y, after.Y, 1f);
        Assert.Equal(before.Width, after.Width, 1f);
    }

    /// <summary>A long text is opened by keyboard: the answers stay in reach, and stay put over the answer.</summary>
    [Theory]
    [InlineData(1280, 900)]
    [InlineData(390, 844)]
    [InlineData(390, 500)]
    public async Task An_opened_article_keeps_its_answers_in_reach(int width, int height)
    {
        await QuizSeed.InsertAsync(db, picked: 10, leftOut: 10, new(2026, 12, 19, 7, 0, 0, TimeSpan.Zero));
        await using (var context = db.NewContext())
        {
            var text = string.Join(' ', Enumerable.Repeat(QuizSeed.Excerpt, 4));
            await context.Items.ExecuteUpdateAsync(
                set => set.SetProperty(i => i.Text, text), TestContext.Current.CancellationToken);
        }

        await using var session = await browser.OpenAsync(db.ConnectionString);
        var page = session.Page;
        await page.SetViewportSizeAsync(width, height);
        await page.GotoAsync("/interests/check");
        await page.GetByRole(AriaRole.Button, new() { Name = "Check my picks" }).ClickAsync();
        await page.WaitForURLAsync("**/interests/check");
        var title = await page.Locator("#t10").InnerTextAsync();
        var yes = page.Locator("#a10 button[value=yes]");
        // An opened article above the answered one closes with the reload too.
        foreach (var position in new[] { 9, 10 })
        {
            var summary = page.Locator($"#a{position} summary");
            await summary.EvaluateAsync("e => e.scrollIntoView({ block: 'center', behavior: 'instant' })");
            await summary.FocusAsync();
            await page.Keyboard.PressAsync("Enter");
            await Expect(page.Locator($"#a{position} details p")).ToBeVisibleAsync();
        }

        await Expect(page.Locator("#a10 summary")).ToHaveAccessibleNameAsync($"Show less of {title}");
        const string Uncovered = """
            button => {
              const r = button.getBoundingClientRect();
              return [r.top + 2, r.bottom - 2].every(y => button.contains(document.elementFromPoint(r.x + r.width / 2, y)));
            }
            """;
        Assert.True(await yes.EvaluateAsync<bool>(Uncovered), "The answer is out of sight while its text is open.");
        var before = (await yes.BoundingBoxAsync())!;

        await yes.ClickAsync();

        await page.WaitForURLAsync("**/interests/check#a10");
        await Expect(yes).ToHaveAttributeAsync("aria-pressed", "true");
        await page.WaitForLoadStateAsync(LoadState.Load);
        // The script puts the button back after the load, so the place is waited for.
        await page.WaitForFunctionAsync(Uncovered, await yes.ElementHandleAsync());
        // On a tall phone the progress bar comes back where the answers stood: they move up to stand above it.
        if (width != 390 || height != 844)
        {
            await page.WaitForFunctionAsync(
                "([button, y]) => Math.abs(button.getBoundingClientRect().top - y) < 2",
                new object[] { await yes.ElementHandleAsync(), before.Y });
        }
    }
}
