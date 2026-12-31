using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Playwright;
using Tokama.Shared.Versioning;
using Tokama.Tests.Infrastructure;

namespace Tokama.Tests.Features.Updates;

/// <summary>
/// The update button and the running version in a real browser: each shows once, and the bar on top stays one line.
/// </summary>
public sealed class UpdateChipLayoutTests(TestDb db, BrowserFixture browser)
    : IClassFixture<TestDb>, IClassFixture<BrowserFixture>
{
    private const string _version = "10.12.103";

    [Theory]
    [InlineData(320)]
    [InlineData(390)]
    [InlineData(720)]
    [InlineData(721)]
    [InlineData(1280)]
    public async Task One_button_shows_and_the_bar_stays_one_line(int width)
    {
        await using var session = await OpenAsync(width);
        var page = session.Page;

        var button = page.GetByRole(AriaRole.Link, new() { Name = $"Update to {_version}", Exact = true });
        Assert.Equal(1, await button.CountAsync());
        Assert.Equal($"Update to {_version}", await button.InnerTextAsync());
        await AssertOneLineAsync(page);
        // Solid green, not the pale wash of a tag.
        Assert.True(await button.EvaluateAsync<bool>(
            """
            b => {
              const probe = document.body.appendChild(document.createElement('span'));
              probe.style.color = 'var(--color-ok)';
              return getComputedStyle(b).backgroundColor === getComputedStyle(probe).color;
            }
            """));
    }

    [Theory]
    [InlineData(320)]
    [InlineData(360)]
    [InlineData(390)]
    [InlineData(720)]
    [InlineData(721)]
    [InlineData(768)]
    [InlineData(1024)]
    [InlineData(1280)]
    public async Task One_version_shows_and_the_bar_stays_one_line(int width)
    {
        await using var session = await OpenAsync(width, running: _version);
        var page = session.Page;

        var link = page.GetByRole(AriaRole.Link, new() { Name = $"Tokama {_version}, about", Exact = true });
        Assert.Equal(1, await link.CountAsync());
        Assert.Equal(_version, await link.InnerTextAsync());
        var box = await link.BoundingBoxAsync();
        Assert.True(box!.Width >= 44 && box.Height >= (width <= 720 ? 44 : 36), $"{box.Width} x {box.Height}");
        await AssertOneLineAsync(page);
    }

    // Nothing in the bar is on a second line or pushed out: the bar keeps its height.
    private static async Task AssertOneLineAsync(IPage page) =>
        Assert.True(await page.EvaluateAsync<bool>(
            """
            () => {
              const bar = document.querySelector('.shell__bar');
              const end = bar.querySelector('.shell__end').getBoundingClientRect();
              return bar.getBoundingClientRect().height <= (innerWidth <= 720 ? 56 : 64)
                && bar.scrollWidth <= bar.clientWidth
                && end.right <= bar.getBoundingClientRect().right
                && document.documentElement.scrollWidth <= document.documentElement.clientWidth;
            }
            """));

    [Theory]
    [InlineData(ReducedMotion.NoPreference, "nav-update-pulse 1")]
    [InlineData(ReducedMotion.Reduce, "none 1")]
    public async Task The_button_pulses_once_unless_motion_is_reduced(ReducedMotion motion, string animation)
    {
        await using var session = await OpenAsync(1280);
        await session.Page.EmulateMediaAsync(new() { ReducedMotion = motion });

        Assert.Equal(animation, await session.Page.Locator(".nav__update:visible").EvaluateAsync<string>(
            "button => getComputedStyle(button).animationName + ' ' + getComputedStyle(button).animationIterationCount"));
    }

    /// <summary>With <paramref name="running"/>, that version is up to date; without, a newer one is out.</summary>
    private async Task<BrowserSession> OpenAsync(int width, string? running = null)
    {
        var ct = TestContext.Current.CancellationToken;
        await using (var context = db.NewContext())
        {
            await context.UpdateStates.ExecuteUpdateAsync(set => set.SetProperty(row => row.LatestVersion, _version), ct);
        }

        var session = await browser.OpenAsync(
            db.ConnectionString,
            running is null ? null : services => services.AddSingleton(AppVersion.Parse(running)!));
        await session.Page.SetViewportSizeAsync(width, 800);
        await session.Page.GotoAsync("/settings/about");
        return session;
    }
}
