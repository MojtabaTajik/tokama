using Microsoft.EntityFrameworkCore;
using Microsoft.Playwright;
using Tokama.Features.Interests;
using Tokama.Features.Interests.PickQuiz;
using Tokama.Shared.Data.Entities;
using Tokama.Tests.Features.Digests;
using Tokama.Tests.Infrastructure;
using static Microsoft.Playwright.Assertions;

namespace Tokama.Tests.Features.Interests.PickQuiz;

/// <summary>"Try it" in a real browser: a result that dates as the reader types, and the bar on a phone.</summary>
public sealed class TryScriptTests(TestDb db, BrowserFixture browser) : IClassFixture<TestDb>, IClassFixture<BrowserFixture>
{
    private static string List(string details) => InterestsLayout.Write(new InterestsDocument(
        "", "", [new InterestsTab("AI", [new InterestsTopicRow("Local models", "high", details)])], "", "", ""));

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A key, two saved versions, a finished quiz, and a finished try that is still open.</summary>
    private async Task SeedAsync()
    {
        var now = new DateTimeOffset(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);
        var world = await DigestWorld.CreateAsync(db, interests: false);
        await world.InterestsAsync(List("older"), now.AddDays(-9));
        await world.InterestsAsync(List(""), now.AddDays(-8));
        await QuizSeed.InsertAsync(db, picked: 10, leftOut: 10, now.AddDays(-2));
        await using var context = db.NewContext();
        await QuizStore.StartAsync(context, 0, now, Ct);
        await context.QuizArticles.ExecuteUpdateAsync(s => s.SetProperty(a => a.Answer, a => (bool?)a.Picked), Ct);
        var quiz = await context.Quizzes.Select(q => q.Id).SingleAsync(Ct);
        var baseId = await context.Interests.MaxAsync(i => i.Id, Ct);
        InterestTry Run(string text, long? baseline) => new()
        {
            QuizId = quiz,
            Text = text,
            BaseId = baseId,
            BaselineId = baseline,
            Status = TryStatus.Ok,
            CreatedAt = now,
            CalledAt = now,
            Provider = "anthropic",
            Model = DigestWorld.Model,
        };
        var before = Run(List(""), null);
        context.InterestTries.Add(before);
        await context.SaveChangesAsync(Ct);
        context.InterestTries.Add(Run(List("what runs at home"), before.Id));
        await context.SaveChangesAsync(Ct);
    }

    private static ILocator Button(IPage page, string name) =>
        page.GetByRole(AriaRole.Button, new() { Name = name, Exact = true });

    [Fact]
    public async Task Typing_dates_the_result_undoing_it_does_not_and_discarding_asks_nothing()
    {
        await SeedAsync();
        await using var session = await browser.OpenAsync(db.ConnectionString);
        var page = session.Page;
        var asked = false;
        page.Dialog += async (_, dialog) =>
        {
            asked = true;
            await dialog.DismissAsync();
        };
        await page.GotoAsync("/interests");
        var box = page.Locator(".interests-check");
        var topic = page.Locator("#tab-1-topic-1-details");
        await Expect(box).ToBeFocusedAsync();
        await Expect(box.GetByText("Out of date")).ToBeHiddenAsync();

        await topic.PressSequentiallyAsync("!");

        await Expect(box.GetByText("Out of date")).ToBeVisibleAsync();
        await Expect(box.GetByText("About the same")).ToBeHiddenAsync();
        await Expect(box.GetByText("Press Save to keep what is in the form now.")).ToBeVisibleAsync();

        await topic.PressAsync("Backspace");

        await Expect(box.GetByText("Out of date")).ToBeHiddenAsync();
        await Expect(box.GetByText("About the same")).ToBeVisibleAsync();

        await Button(page, "Discard changes").ClickAsync();

        await Expect(box.GetByRole(AriaRole.Heading)).ToContainTextAsync("Your saved list agrees with you on");
        await Expect(topic).ToHaveValueAsync("");
        Assert.False(asked);
    }

    [Theory]
    [InlineData(320)]
    [InlineData(360)]
    [InlineData(390)]
    public async Task The_bar_of_a_phone_has_two_rows(int width)
    {
        await SeedAsync();
        await using var session = await browser.OpenAsync(db.ConnectionString);
        var page = session.Page;
        await page.SetViewportSizeAsync(width, 844);

        await page.GotoAsync("/interests");

        // Read at one moment: the page can still be scrolling to the box, which has the focus.
        var tops = await page.Locator(".interests__actions button").EvaluateAllAsync<double[]>(
            "buttons => buttons.map(b => b.getBoundingClientRect().top)");

        // Save and "Try it", then "Restore previous" and "Edit as text".
        Assert.Equal(4, tops.Length);
        Assert.Equal(tops[0], tops[1], 1d);
        Assert.Equal(tops[2], tops[3], 1d);
        Assert.True(tops[2] > tops[0]);
    }
}
