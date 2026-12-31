using Microsoft.EntityFrameworkCore;
using Microsoft.Playwright;
using Tokama.Features.Interests;
using Tokama.Features.Interests.PickQuiz;
using Tokama.Shared.Data.Entities;
using Tokama.Tests.Features.Digests;
using Tokama.Tests.Features.Interests.PickQuiz;
using Tokama.Tests.Infrastructure;
using static Microsoft.Playwright.Assertions;

namespace Tokama.Tests.Features.Interests.Suggest;

/// <summary>The card of suggested changes in a real browser: its buttons send a form that they are not part of.</summary>
public sealed class SuggestScriptTests(TestDb db, BrowserFixture browser) : IClassFixture<TestDb>, IClassFixture<BrowserFixture>
{
    private static readonly string _list = InterestsLayout.Write(new InterestsDocument(
        "", "", [new InterestsTab("AI", [new InterestsTopicRow("Local models", "med", "")])], "", "", ""));

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A key, a saved list, a finished quiz and a finished request with one change.</summary>
    private async Task SeedAsync()
    {
        var now = new DateTimeOffset(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);
        var world = await DigestWorld.CreateAsync(db, interests: false);
        await world.InterestsAsync(_list, now.AddDays(-8));
        await QuizSeed.InsertAsync(db, picked: 10, leftOut: 10, now.AddDays(-2));
        await using var context = db.NewContext();
        await QuizStore.StartAsync(context, 0, now, Ct);
        await context.QuizArticles.ExecuteUpdateAsync(s => s.SetProperty(a => a.Answer, (bool?)true), Ct);
        var articles = await context.QuizArticles.AsNoTracking().OrderBy(a => a.Position).ToListAsync(Ct);
        context.InterestSuggestions.Add(new InterestSuggestion
        {
            QuizId = articles[0].QuizId,
            ListText = _list,
            FormText = _list,
            BaseId = await context.Interests.MaxAsync(i => i.Id, Ct),
            Articles = [.. articles.Select(a => new SuggestArticle(a.Position, a.Picked, true, a.Topic))],
            Changes =
            [
                new SuggestedChange
                {
                    Kind = ChangeKind.Raise,
                    Topic = "Local models",
                    Tab = "AI",
                    Weight = "med",
                    NewWeight = "high",
                    Reason = "You wanted more of it.",
                    Articles = [articles.First(a => !a.Picked).Position],
                },
            ],
            Status = TryStatus.Ok,
            CreatedAt = now,
            CalledAt = now,
            Provider = "anthropic",
            Model = DigestWorld.Model,
        });
        await context.SaveChangesAsync(Ct);
    }

    private static ILocator Button(IPage page, string name) =>
        page.GetByRole(AriaRole.Button, new() { Name = name, Exact = true });

    [Fact]
    public async Task Enter_in_a_field_saves_and_accepts_nothing()
    {
        await SeedAsync();
        await using var session = await browser.OpenAsync(db.ConnectionString);
        var page = session.Page;
        await page.GotoAsync("/interests");
        await Expect(page.Locator("#suggest")).ToBeFocusedAsync();

        await page.Locator("#tab-1-topic-1-details").FillAsync("what runs at home");
        await page.Locator("#tab-1-topic-1-details").PressAsync("Enter");

        // Saved: another list, so the suggestions for the one before are gone.
        await Expect(page.Locator("#suggest")).ToHaveCountAsync(0);
        await Expect(page.Locator("#tab-1-topic-1-weight")).ToHaveValueAsync("med");
        await Expect(page.Locator("#tab-1-topic-1-details")).ToHaveValueAsync("what runs at home");
    }

    [Fact]
    public async Task An_accepted_change_is_asked_about_before_the_page_is_left()
    {
        await SeedAsync();
        await using var session = await browser.OpenAsync(db.ConnectionString);
        var page = session.Page;
        var asked = 0;
        page.Dialog += async (_, dialog) =>
        {
            asked++;
            await dialog.DismissAsync();
        };
        await page.GotoAsync("/interests");

        await Button(page, "Accept").ClickAsync();

        await Expect(page.Locator("#suggest")).ToContainTextAsync("In the form");
        await Expect(page.Locator("#tab-1-topic-1-weight")).ToHaveValueAsync("high");
        Assert.Equal(0, asked);
        await page.GetByRole(AriaRole.Link, new() { Name = "Saved" }).First.ClickAsync();
        await page.WaitForTimeoutAsync(500);
        Assert.Equal(1, asked);
        Assert.EndsWith("/interests?handler=Accept&run=1&change=0#suggest", page.Url, StringComparison.Ordinal);
    }
}
