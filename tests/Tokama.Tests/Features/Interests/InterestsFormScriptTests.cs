using Microsoft.EntityFrameworkCore;
using Microsoft.Playwright;
using Tokama.Features.Interests;
using Tokama.Shared.Data.Entities;
using Tokama.Tests.Infrastructure;
using static Microsoft.Playwright.Assertions;

namespace Tokama.Tests.Features.Interests;

/// <summary>What only a real browser shows about the form: Enter, the focus, the sticky bar, no script.</summary>
public sealed class InterestsFormScriptTests(TestDb db, BrowserFixture browser) : IClassFixture<TestDb>, IClassFixture<BrowserFixture>
{
    private static ILocator Button(IPage page, string name) => page.GetByRole(AriaRole.Button, new() { Name = name, Exact = true });

    [Fact]
    public async Task Enter_saves_and_the_other_buttons_show_the_right_values()
    {
        await using var session = await browser.OpenAsync(db.ConnectionString);
        var page = session.Page;
        await page.GotoAsync("/interests");

        await page.Locator("#tab-1-topic-1").FillAsync("Heat pumps");
        await page.Locator("#tab-1-topic-1").PressAsync("Enter");
        await Expect(page.GetByText("Saved. Tokama read 5 topics")).ToBeVisibleAsync();
        await Expect(page.Locator(".interests__tab")).ToHaveCountAsync(3);

        await page.Locator("#tab-3").GetByRole(AriaRole.Button, new() { Name = "Move up" }).ClickAsync();
        await Expect(page.Locator("#tab-2-label")).ToHaveValueAsync("Cooking");
        session.Clock.Advance(TimeSpan.FromMinutes(1)); // the reader reads before removing
        await Button(page, "Remove Heat pumps").ClickAsync();
        await Expect(page.Locator("#tab-1-topic-1")).ToHaveValueAsync("Product recalls");
    }

    [Fact]
    public async Task Leaving_after_a_change_to_a_field_asks()
    {
        await using var session = await browser.OpenAsync(db.ConnectionString);
        var page = session.Page;
        await page.GotoAsync("/interests");
        var asked = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        page.Dialog += async (_, dialog) =>
        {
            var type = dialog.Type;
            await dialog.DismissAsync();
            asked.TrySetResult(type);
        };

        await page.Locator("#tab-1-topic-1-weight").SelectOptionAsync("low");
        await page.GetByRole(AriaRole.Link, new() { Name = "Feeds", Exact = true }).ClickAsync();

        Assert.Equal("beforeunload", await asked.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
    }

    /// <summary>
    /// The second click of a double click lands on the page the first one brought, where another button is under the
    /// pointer. Playwright's own double click sends both clicks to the old page, so they are made one by one.
    /// </summary>
    [Fact]
    public async Task A_double_click_on_remove_removes_one_topic()
    {
        await SavedAsync(InterestsLayout.Write(new(
            "", "",
            [.. Enumerable.Range(1, 4).Select(t => new InterestsTab($"Tab {t}",
                [.. Enumerable.Range(1, 5).Select(n => new InterestsTopicRow($"Topic {t}{n}", "med", "x"))]))],
            "", "", "")));
        await using var session = await browser.OpenAsync(db.ConnectionString);
        var page = session.Page;
        await page.SetViewportSizeAsync(1440, 900);
        await page.GotoAsync("/interests");
        // The first Remove of tab 3, scrolled to where "Remove tab" of that tab is after the answer.
        var remove = Button(page, "Remove Topic 31");
        var (x, y) = (1150f, 75f);
        await remove.EvaluateAsync("(b, y) => scrollBy(0, b.getBoundingClientRect().top + b.offsetHeight / 2 - y)", y);
        session.Clock.Advance(TimeSpan.FromMinutes(1));
        var box = (await remove.BoundingBoxAsync())!;
        Assert.True(box.X < x && x < box.X + box.Width && box.Y < y && y < box.Y + box.Height);

        await page.Mouse.ClickAsync(x, y);
        await Expect(page.Locator("#tab-3 .interests__topic")).ToHaveCountAsync(4);
        await page.WaitForLoadStateAsync();
        Assert.Equal("Remove tab", await page.EvaluateAsync<string?>("p => document.elementFromPoint(p[0], p[1]).closest('button')?.textContent.trim()", new[] { x, y }));
        await page.RunAndWaitForResponseAsync(() => page.Mouse.ClickAsync(x, y), r => r.Request.Method == "POST");
        await page.WaitForLoadStateAsync();

        await Expect(page.Locator("#tab-3 .interests__topic")).ToHaveCountAsync(4);
        await Expect(page.Locator(".interests__tab")).ToHaveCountAsync(4);
        await Expect(page.Locator("#tab-4 .interests__topic")).ToHaveCountAsync(5);
    }

    /// <summary>The question before the send takes time, which must not count as the reader's.</summary>
    [Fact]
    public async Task A_slow_line_does_not_turn_a_quick_press_into_a_removal()
    {
        await SavedAsync(InterestsLayout.Write(new(
            "", "", [new("Home", [new("Alpha", "med", "a"), new("Beta", "low", "b")])], "", "", "")));
        await using var session = await browser.OpenAsync(db.ConnectionString);
        var page = session.Page;
        await page.GotoAsync("/interests");
        var drawn = page.Locator("input[name=drawn]");
        var before = await drawn.InputValueAsync();
        await page.RouteAsync("**/api/interests/session", async route =>
        {
            await Task.Delay(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
            session.Clock.Advance(TimeSpan.FromSeconds(2));
            await route.ContinueAsync();
        });

        await Button(page, "Remove Alpha").ClickAsync();

        // The answer is a page drawn anew.
        await Expect(drawn).Not.ToHaveValueAsync(before);
        await Expect(page.Locator(".interests__topic")).ToHaveCountAsync(2);
    }

    /// <summary>The fields are named by position, so values the browser remembers must not come back on Back.</summary>
    [Fact]
    public async Task Back_after_a_removed_topic_shows_and_saves_the_stored_values()
    {
        await SavedAsync(InterestsLayout.Write(new(
            "", "",
            [new("Home", [new("Alpha", "med", "a"), new("Beta", "low", "b"), new("Gamma", "med", "g")])],
            "", "", "")));
        await using var session = await browser.OpenAsync(db.ConnectionString);
        var page = session.Page;
        await page.GotoAsync("/interests");
        session.Clock.Advance(TimeSpan.FromMinutes(1));
        await page.Locator("#tab-1-topic-1-details").FillAsync("changed for Alpha");
        await page.Locator("#tab-1-topic-1-weight").SelectOptionAsync("high");
        await Button(page, "Remove Alpha").ClickAsync();
        await Expect(page.Locator(".interests__topic")).ToHaveCountAsync(2);
        await Button(page, "Save").ClickAsync();
        await Expect(page.GetByText("Saved. Tokama read 2 topics")).ToBeVisibleAsync();

        // Back twice in one step: the page between is the answer to a post, which Chromium does not show again.
        await page.EvaluateAsync("history.go(-2)");
        // Both pages have the same address: only the one from before the save has no "Saved".
        await Expect(page.GetByText("Saved. Tokama read")).ToHaveCountAsync(0);
        await page.WaitForLoadStateAsync();
        await Expect(page.Locator("#tab-1-topic-1-weight")).ToHaveValueAsync("low");
        await Expect(page.Locator("#tab-1-topic-1-details")).ToHaveValueAsync("b");
        await Expect(page.Locator("#tab-1-topic-2-weight")).ToHaveValueAsync("med");
        await Expect(page.Locator("#tab-1-topic-2-details")).ToHaveValueAsync("g");
        await Button(page, "Save").ClickAsync();
        await Expect(page.GetByText("Saved. Tokama read 2 topics")).ToBeVisibleAsync();
        await using var context = db.NewContext();
        var latest = await context.Interests.OrderByDescending(i => i.SavedAt).ThenByDescending(i => i.Id)
            .Select(i => i.Text).FirstAsync(TestContext.Current.CancellationToken);
        Assert.Contains("- [low] Beta: b\n- [med] Gamma: g\n", latest, StringComparison.Ordinal);
    }

    /// <summary>With two saved versions the bar has "Restore previous", and two rows on a phone.</summary>
    [Theory]
    [InlineData(1280, 720)]
    [InlineData(390, 844)]
    public async Task Tabbing_through_the_form_never_puts_the_focus_under_the_action_bar(int width, int height)
    {
        await SavedAsync(InterestsTemplate.Text.Replace("Bread", "Sourdough", StringComparison.Ordinal), InterestsTemplate.Text);
        await using var session = await browser.OpenAsync(db.ConnectionString);
        var page = session.Page;
        await page.SetViewportSizeAsync(width, height);
        await page.GotoAsync("/interests");
        var covered = new List<string>();
        var seen = 0;
        for (var i = 0; i < 80; i++)
        {
            await page.Keyboard.PressAsync("Tab");
            var focused = await page.EvaluateAsync<string?>("""
                () => {
                  const e = document.activeElement, bar = document.querySelector('.interests__actions');
                  if (!e.closest('#interests-form') || bar.contains(e) || e.classList.contains('u-visually-hidden')) return null;
                  const name = e.id || e.textContent.trim() || e.getAttribute('aria-label');
                          return e.getBoundingClientRect().bottom > bar.getBoundingClientRect().top + 1 ? 'covered ' + name : name;
                }
                """);
            if (focused is not null)
            {
                seen++;
                if (focused.StartsWith("covered ", StringComparison.Ordinal))
                {
                    covered.Add(focused);
                }
            }
        }

        Assert.InRange(seen, 30, 80);
        Assert.Empty(covered);
    }

    private async Task SavedAsync(params string[] versions)
    {
        await using var context = db.NewContext();
        context.Interests.AddRange(versions.Select((text, i) => new Interest { Text = text, SavedAt = DateTimeOffset.UnixEpoch.AddDays(i) }));
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);
    }

    [Theory]
    [InlineData(1440, 700)]
    [InlineData(390, 844)]
    public async Task The_new_row_has_the_focus_above_the_action_bar(int width, int height)
    {
        await using var session = await browser.OpenAsync(db.ConnectionString);
        var page = session.Page;
        await page.SetViewportSizeAsync(width, height);
        await page.GotoAsync("/interests");

        await page.Locator("#tab-3").GetByRole(AriaRole.Button, new() { Name = "Add topic" }).ClickAsync();

        await Expect(page.Locator("#tab-3-topic-3")).ToBeFocusedAsync();
        var field = (await page.Locator("#tab-3-topic-3").BoundingBoxAsync())!;
        var bar = (await page.Locator(".interests__actions").BoundingBoxAsync())!;
        Assert.InRange(field.Y, 0, bar.Y - field.Height);
    }

    [Fact]
    public async Task The_form_works_without_script()
    {
        await using var session = await browser.OpenAsync(db.ConnectionString);
        var page = session.Page;
        await page.RouteAsync("**/*.js", route => route.AbortAsync());
        await page.GotoAsync("/interests");

        await Button(page, "Add tab").ClickAsync();
        await page.Locator("#tab-4-label").FillAsync("Garden");
        await page.Locator("#tab-4-topic-1").FillAsync("Tomatoes");
        await page.Locator("#tab-4-topic-1-weight").SelectOptionAsync("high");
        await Button(page, "Save").ClickAsync();

        await Expect(page.GetByText("Saved. Tokama read 6 topics in 4 tabs: Home, Running, Cooking, Garden.")).ToBeVisibleAsync();
        await using var context = db.NewContext();
        Assert.Contains(context.Interests, i => i.Text.Contains("### Garden\n- [high] Tomatoes", StringComparison.Ordinal));
    }
}
