using Microsoft.Playwright;
using Tokama.Tests.Infrastructure;
using static Microsoft.Playwright.Assertions;

namespace Tokama.Tests.Shared.Web;

/// <summary>What only a real browser shows on a phone and on a low screen.</summary>
public sealed class SmallScreenTests(TestDb db, BrowserFixture browser) : IClassFixture<TestDb>, IClassFixture<BrowserFixture>
{
    private async Task<BrowserSession> OpenAsync(int width, int height)
    {
        var session = await browser.OpenAsync(db.ConnectionString);
        await session.Page.SetViewportSizeAsync(width, height);
        return session;
    }

    /// <summary>True when every element of <paramref name="selectors"/> is in the viewport and above the tab bar.</summary>
    private static Task<bool> InViewAsync(IPage page, params string[] selectors) => page.EvaluateAsync<bool>(
        """
        selectors => {
          const floor = document.querySelector('.nav').getBoundingClientRect().top;
          return selectors.every(s => {
            const box = document.querySelector(s).getBoundingClientRect();
            return box.top >= 0 && box.bottom <= floor;
          });
        }
        """,
        selectors);

    // Neither value reaches a provider or a website: both are refused for their shape.
    [Theory]
    [InlineData("/settings/api-key", "key", "not a key", "Check and save")]
    [InlineData("/feeds", "feed-url", "not an address", "Add feed")]
    public async Task A_refused_field_is_in_view_with_its_label_and_its_message(string path, string id, string value, string button)
    {
        await using var session = await OpenAsync(390, 844);
        var page = session.Page;
        await page.GotoAsync(path);
        await page.Locator("#" + id).FillAsync(value);
        await page.GetByRole(AriaRole.Button, new() { Name = button }).ClickAsync();

        var field = page.Locator("#" + id);
        await Expect(field).ToBeFocusedAsync();
        await Expect(page.Locator($"#{id}-error")).ToBeVisibleAsync();
        string[] parts = [$"label[for={id}]", "#" + id, $"#{id}-error"];
        Assert.True(await InViewAsync(page, parts));

        // The hard case: the control alone fits above the tab bar, so only the room around it makes the browser scroll
        // to a message of two lines and more. The screen is made just high enough for the control.
        await page.EvaluateAsync($"document.getElementById('{id}-error').insertAdjacentHTML('beforeend', '<br>A second line.')");
        var height = await page.EvaluateAsync<int>(
            $"Math.ceil(document.getElementById('{id}').getBoundingClientRect().bottom + scrollY + parseFloat(getComputedStyle(document.documentElement).scrollPaddingBottom)) + 2");
        await page.SetViewportSizeAsync(390, height);
        await field.BlurAsync();
        await page.EvaluateAsync("scrollTo(0, 0)");
        await field.EvaluateAsync("control => control.focus()");
        Assert.True(await InViewAsync(page, parts), $"two lines at a height of {height}");
    }

    [Fact]
    public async Task With_no_day_picked_the_days_and_their_message_are_in_view()
    {
        await using var session = await OpenAsync(390, 844);
        var page = session.Page;
        await page.GotoAsync("/settings/schedule");
        foreach (var day in await page.Locator(".toggle").AllAsync())
        {
            if (await day.Locator("input").IsCheckedAsync())
            {
                await day.ClickAsync();
            }
        }

        await page.GetByRole(AriaRole.Button, new() { Name = "Save digest" }).Last.ClickAsync();

        await Expect(page.Locator("fieldset:has(#schedules-days-error)")).ToBeFocusedAsync();
        Assert.True(await InViewAsync(page, "fieldset:has(#schedules-days-error) legend", ".toggles", "#schedules-days-error"));
    }

    [Fact]
    public async Task In_the_text_view_the_last_line_is_typed_above_the_save_bar()
    {
        await using var session = await OpenAsync(820, 1180);
        var page = session.Page;
        await page.GotoAsync("/interests");
        await page.GetByRole(AriaRole.Button, new() { Name = "Edit as text" }).ClickAsync();
        var editor = page.Locator(".interests__editor");
        await editor.FillAsync(string.Join('\n', Enumerable.Range(1, 60).Select(i => $"- [high] Line {i}: x")));
        await editor.EvaluateAsync("e => { e.blur(); scrollTo(0, 0); }");
        for (var i = 0; i < 30 && !await editor.EvaluateAsync<bool>("e => e === document.activeElement"); i++)
        {
            await page.Keyboard.PressAsync("Tab");
        }

        await editor.EvaluateAsync("e => e.setSelectionRange(e.value.length, e.value.length)");
        await page.Keyboard.TypeAsync(" typed");

        Assert.True(await page.EvaluateAsync<bool>(
            "document.querySelector('.interests__editor').getBoundingClientRect().bottom <= document.querySelector('.interests__actions').getBoundingClientRect().top"));
        // For Shift+Tab, which only WebKit gets wrong without it.
        Assert.NotEqual("auto", await page.EvaluateAsync<string>("getComputedStyle(document.documentElement).scrollPaddingTop"));
    }

    /// <summary>The bar shows icons only: a finger has to hit each one, and a screen reader has to name it.</summary>
    [Fact]
    public async Task Each_icon_of_the_tab_bar_is_big_enough_and_has_a_name()
    {
        await using var session = await OpenAsync(390, 844);
        var page = session.Page;
        await page.GotoAsync("/interests");
        await page.EvaluateAsync("document.documentElement.style.fontSize = '24px'"); // large text
        var links = page.Locator(".nav__link");

        Assert.True(await links.CountAsync() >= 3);
        var end = 0f;
        foreach (var link in await links.AllAsync())
        {
            var box = (await link.BoundingBoxAsync())!;
            Assert.True(box is { Width: >= 44, Height: >= 44 }, $"{box.Width} by {box.Height}");
            Assert.True(box.X >= end, $"{box.X} is before {end}");
            end = box.X + box.Width;
        }

        await Expect(page.Locator(".nav").GetByRole(AriaRole.Link, new() { Name = "Interests", Exact = true })).ToHaveCountAsync(1);
    }

    [Theory]
    [InlineData(640, 450, "static")]
    [InlineData(640, 700, "sticky")]
    public async Task On_a_low_screen_the_save_bar_is_the_end_of_the_form(int width, int height, string position)
    {
        await using var session = await OpenAsync(width, height);
        var page = session.Page;
        await page.GotoAsync("/interests");

        Assert.Equal(position, await page.EvaluateAsync<string>("getComputedStyle(document.querySelector('.interests__actions')).position"));
        foreach (var field in new[] { "tab-1-topic-2", "tab-2-topic-1", "tab-3-topic-1-details" })
        {
            await page.Locator("#" + field).FocusAsync();
            Assert.True(await InViewAsync(page, "#" + field), field);
        }
    }
}
