using System.Net;
using System.Text.RegularExpressions;
using Tokama.Features.Notifications;
using Tokama.Shared.Hosting;
using Tokama.Shared.Web;
using Tokama.Shared.Web.Components.Nav;
using Tokama.Tests.Infrastructure;
using Tokama.Tests.MainOnlyProbe;
using Tokama.Tests.NavLinkProbe;
using Tokama.Tests.ShellFlagProbe;
using Tokama.Tests.ShellProbe;

namespace Tokama.Tests.Shared.Web;

public sealed partial class ShellTests(TestDb db) : IClassFixture<TestDb>
{
    private const string _email = "/settings/notifications";

    [Fact]
    public async Task Signed_in_with_one_settings_feature_has_the_tab_bar_and_the_settings_link()
    {
        var html = await GetAsync(_email, signedIn: true, new NotificationsFeature());

        var nav = Single(html, NavRegex());
        var settings = Anchor(nav, "href=\"/settings/notifications\"");
        Assert.Contains("class=\"nav__link\"", settings, StringComparison.Ordinal);
        Assert.Contains("aria-current=\"page\"", settings, StringComparison.Ordinal);
        Assert.Contains("class=\"icon nav__icon\"", settings, StringComparison.Ordinal);
        var subnav = Single(html, SubnavRegex());
        var email = Anchor(subnav, "href=\"/settings/notifications\"");
        Assert.Contains("aria-current=\"page\"", email, StringComparison.Ordinal);
        Assert.Contains("class=\"icon subnav__icon\"", email, StringComparison.Ordinal);
        Assert.Contains("<body class=\"shell shell--tabbar\">", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Signed_out_has_the_logo_and_no_nav_or_settings_menu()
    {
        var html = await GetAsync("/no-such-page", signedIn: false);

        Assert.Contains("class=\"logo\" href=\"/\"", html, StringComparison.Ordinal);
        Assert.DoesNotContain("class=\"nav\"", html, StringComparison.Ordinal);
        Assert.DoesNotContain("subnav", html, StringComparison.Ordinal);
        Assert.DoesNotContain("shell--tabbar", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Home_screen_icons_and_name_are_there_for_a_signed_out_visitor()
    {
        await using var factory = new TokamaWebFactory(db.ConnectionString);
        using var client = factory.CreateClient();

        var html = await client.GetStringAsync("/signin", TestContext.Current.CancellationToken);

        Assert.Contains("<meta name=\"apple-mobile-web-app-title\" content=\"Tokama\">", html, StringComparison.Ordinal);
        foreach (var (rel, file, type) in new[]
        {
            ("icon", "favicon.ico", "image/x-icon"),
            ("icon", "favicon.svg", "image/svg+xml"),
            ("apple-touch-icon", "apple-touch-icon.png", "image/png"),
        })
        {
            var href = $"/_content/Tokama/shared/{file}";
            Assert.Contains($"<link rel=\"{rel}\" href=\"{href}\"", html, StringComparison.Ordinal);
            var response = await client.GetAsync(href, TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal(type, response.Content.Headers.ContentType?.MediaType);
        }
    }

    [Fact]
    public async Task Signed_in_with_every_link_lists_them_in_order_and_the_settings_link_points_to_the_first_setting()
    {
        var html = await GetAsync(_email, signedIn: true, new NotificationsFeature(), new ShellProbeFeature());

        var nav = Single(html, NavRegex());
        Assert.Equal(["Today", "Feeds", "Interests", "Settings"], Labels(nav));
        Assert.All(AnchorsOf(nav), a => Assert.Contains("class=\"icon nav__icon\"", a, StringComparison.Ordinal));
        Assert.Contains("href=\"/settings/schedule\"", AnchorsOf(nav)[^1], StringComparison.Ordinal);
        Assert.Contains("aria-current=\"page\"", AnchorsOf(nav)[^1], StringComparison.Ordinal);
        Assert.Equal(["Schedule", "API key", "Notifications", "Account"], Labels(Single(html, SubnavRegex())));
        Assert.Contains("class=\"logo\" href=\"/today\"", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Main_links_without_settings_links_have_no_settings_link()
    {
        var html = await GetAsync("/no-such-page", signedIn: true, new MainOnlyProbeFeature());

        Assert.Equal(["Today", "Feeds", "Interests"], Labels(Single(html, NavRegex())));
    }

    [Fact]
    public async Task Moment_flag_adds_the_moment_class()
    {
        var html = await GetAsync(_email, signedIn: true, new NotificationsFeature(), new ShellFlagProbeFeature(ShellFlags.Moment));

        Assert.Contains("<body class=\"shell shell--moment shell--tabbar\">", html, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(NavArea.Main, null)]
    [InlineData(NavArea.Main, "no-such-icon")]
    [InlineData(NavArea.Settings, null)]
    public async Task Nav_link_with_a_missing_or_unknown_icon_stops_startup(NavArea area, string? icon)
    {
        var feature = new NavLinkProbeFeature(area, icon);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => TestHosts.StartWebAsync(db.ConnectionString, null, feature));
    }

    private async Task<string> GetAsync(string path, bool signedIn, params IFeature[] features)
    {
        await using var app = await TestHosts.StartWebAsync(db.ConnectionString, null, features);
        using var client = TestHosts.Client(app, signedIn);
        using var response = await client.GetAsync(path, TestContext.Current.CancellationToken);
        return await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
    }

    private static string Single(string html, Regex regex)
    {
        var match = regex.Match(html);
        Assert.True(match.Success, $"{regex} found nothing in:\n{html}");
        return match.Value;
    }

    private static List<string> AnchorsOf(string html) => [.. AnchorRegex().Matches(html).Select(m => m.Value)];

    private static string Anchor(string html, string attribute) =>
        Assert.Single(AnchorsOf(html), a => a.Contains(attribute, StringComparison.Ordinal));

    private static List<string> Labels(string html) =>
        [.. AnchorsOf(html).Select(a => SpanOrTextRegex().Match(a).Groups[1].Value)];

    [GeneratedRegex("<nav class=\"nav\" aria-label=\"Main\">.*?</nav>", RegexOptions.Singleline)]
    private static partial Regex NavRegex();

    [GeneratedRegex("<nav class=\"subnav\" aria-label=\"Settings\">.*?</nav>", RegexOptions.Singleline)]
    private static partial Regex SubnavRegex();

    [GeneratedRegex("<a [^>]*>.*?</a>", RegexOptions.Singleline)]
    private static partial Regex AnchorRegex();

    [GeneratedRegex("<span>(.*?)</span>")]
    private static partial Regex SpanOrTextRegex();
}
