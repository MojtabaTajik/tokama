using Microsoft.Playwright;
using Tokama.Tests.Infrastructure;
using static Microsoft.Playwright.Assertions;

namespace Tokama.Tests.Features.Auth;

/// <summary>The account page in a real browser: what only its script does.</summary>
public sealed class AccountBrowserTests(DatabaseFixture databases, BrowserFixture browser) : IClassFixture<BrowserFixture>
{
    [Fact]
    public async Task Show_the_passwords_shows_both_fields_and_hides_them_again()
    {
        await using var db = new TestDb(databases);
        await db.InitializeAsync();
        await using var session = await browser.OpenPlainHttpAsync(db.ConnectionString, "tokama.test", "UTC");
        var page = session.Page;
        var current = page.Locator("#current");
        var next = page.Locator("#new");
        var show = page.GetByLabel("Show the passwords");

        await page.GotoAsync("/signin");
        await page.Locator("input[name=password]").FillAsync(TestAccount.Password);
        await page.GetByRole(AriaRole.Button, new() { Name = "Sign in" }).ClickAsync();
        await page.WaitForURLAsync("**/today");
        await page.GotoAsync("/settings/account");

        // A shown password is a text field to the browser: it stays as narrow as the hidden one.
        await page.SetViewportSizeAsync(1440, 900);
        var width = (await next.BoundingBoxAsync())!.Width;

        await show.CheckAsync();
        Assert.Equal(width, (await next.BoundingBoxAsync())!.Width);
        await Expect(current).ToHaveAttributeAsync("type", "text");
        await Expect(next).ToHaveAttributeAsync("type", "text");
        await show.UncheckAsync();
        await Expect(current).ToHaveAttributeAsync("type", "password");
        await Expect(next).ToHaveAttributeAsync("type", "password");
    }
}
