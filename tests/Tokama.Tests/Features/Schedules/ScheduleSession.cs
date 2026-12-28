using System.Net;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Tokama.Shared.Data.Entities;
using Tokama.Tests.Infrastructure;

namespace Tokama.Tests.Features.Schedules;

/// <summary>One signed-in user of the web host and the page helpers the Schedules tests share.</summary>
internal sealed partial class ScheduleSession : IAsyncDisposable
{
    public const string Page = "/settings/schedule";

    private readonly TestDb _db;

    private ScheduleSession(TestDb db, TokamaWebFactory factory, HttpClient client, long userId)
    {
        _db = db;
        Factory = factory;
        Client = client;
        UserId = userId;
    }

    public TokamaWebFactory Factory { get; }

    public HttpClient Client { get; }

    public long UserId { get; }

    public static async Task<ScheduleSession> StartAsync(TestDb db, IReadOnlyDictionary<string, string?>? settings = null)
    {
        var factory = new TokamaWebFactory(db.ConnectionString, settings);
        var userId = TestOwner.Id;

        var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, BaseAddress = new Uri("https://localhost") });
        client.DefaultRequestHeaders.Add(TestAuthHandler.HeaderName, "1");
        return new ScheduleSession(db, factory, client, userId);
    }

    public async Task<string> GetHtmlAsync(string url = Page)
    {
        var response = await Client.GetAsync(url, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
    }

    /// <summary>Posts the fields with the antiforgery token of a fresh GET.</summary>
    public async Task<HttpResponseMessage> PostAsync(params (string Name, string Value)[] fields)
    {
        var token = TokenRegex().Match(await GetHtmlAsync()).Groups[1].Value;
        Assert.NotEmpty(token);
        var form = fields.Select(f => new KeyValuePair<string, string>(f.Name, f.Value)).Append(new("__RequestVerificationToken", token));
        return await Client.PostAsync(Page, new FormUrlEncodedContent(form), TestContext.Current.CancellationToken);
    }

    public async Task<string> PostHtmlAsync(params (string Name, string Value)[] fields)
    {
        var response = await PostAsync(fields);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
    }

    /// <summary>Saves through the page and returns the redirect target.</summary>
    public async Task<string> SaveAsync(string days, string[] times, string zone)
    {
        var response = await PostAsync(Form(days, times, zone));
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        return response.Headers.Location!.OriginalString;
    }

    public async Task<Schedule?> RowAsync()
    {
        await using var context = _db.NewContext();
        return await context.Schedules.AsNoTracking().SingleOrDefaultAsync(TestContext.Current.CancellationToken);
    }

    /// <summary>Writes the due time and the lease of the schedule row directly, as a run or "Run now" would.</summary>
    public async Task SetAsync(DateTimeOffset nextDueAt, DateTimeOffset? lockedUntil = null)
    {
        await using var context = _db.NewContext();
        await context.Schedules.ExecuteUpdateAsync(
            set => set.SetProperty(s => s.NextDueAt, nextDueAt).SetProperty(s => s.LockedUntil, lockedUntil),
            TestContext.Current.CancellationToken);
    }

    /// <summary>The fields of a form: <paramref name="days"/> as digits, one <c>times</c> field per time.</summary>
    public static (string Name, string Value)[] Form(string days, string[] times, string zone) =>
    [
        .. days.Select(d => ("days", d.ToString())),
        .. times.Select(t => ("times", t)),
        ("timeZone", zone),
    ];

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        await Factory.DisposeAsync();
    }

    [GeneratedRegex("name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"")]
    private static partial Regex TokenRegex();
}

/// <summary>Reads what the page rendered, by regex: the markup is small and every tag is on one line.</summary>
internal static partial class ScheduleHtml
{
    public static IReadOnlyList<string> Inputs(string html, string name) =>
        [.. Regex.Matches(html, $"<input[^>]*\\bname=\"{name}\"[^>]*>").Select(m => m.Value)];

    public static string? Attr(string tag, string attribute) =>
        Regex.Match(tag, $"\\b{attribute}=\"([^\"]*)\"") is { Success: true } m ? m.Groups[1].Value : null;

    public static IReadOnlyList<int> CheckedDays(string html) =>
        [.. Inputs(html, "days").Where(t => t.Contains(" checked", StringComparison.Ordinal)).Select(t => int.Parse(Attr(t, "value")!, System.Globalization.CultureInfo.InvariantCulture))];

    public static IReadOnlyList<string> Times(string html) => [.. Inputs(html, "times").Select(t => Attr(t, "value")!)];

    /// <summary>The opening tag of the time zone picker.</summary>
    public static string ZoneSelect(string html) => Regex.Matches(html, "<select[^>]*\\bname=\"timeZone\"[^>]*>").Single().Value;

    /// <summary>The id of the selected option of the time zone picker, or null when none is selected.</summary>
    public static string? SelectedZone(string html) =>
        Regex.Matches(html, "<option[^>]*\\sselected=[^>]*>").SingleOrDefault() is { } option ? Attr(option.Value, "value") : null;

    /// <summary>The "Next digest" time, or null when the box is not shown.</summary>
    public static string? BoxTime(string html) =>
        BoxTimeRegex().Match(html) is { Success: true } m ? m.Groups[1].Value : null;

    public static string? BoxIn(string html) =>
        BoxInRegex().Match(html) is { Success: true } m ? m.Groups[1].Value : null;

    public static string? PressedPreset(string html)
    {
        var pressed = Regex.Matches(html, "<button[^>]*name=\"preset\"[^>]*aria-pressed=\"true\"[^>]*>").Select(m => m.Value).SingleOrDefault();
        return pressed is null ? null : Attr(pressed, "value");
    }

    /// <summary>The one line about cost.</summary>
    public static string CostText(string html) =>
        WebUtility.HtmlDecode(Regex.Matches(html, "<p class=\"page__note\">([^<]*)</p>").Single().Groups[1].Value);

    public static int Count(string html, string text) => Regex.Count(html, Regex.Escape(text));

    /// <summary>How many elements carry the boolean attribute (it renders as <c>autofocus="autofocus"</c>).</summary>
    public static int Autofocus(string html) => Regex.Count(html, " autofocus=");

    [GeneratedRegex("<span class=\"schedules__next-time\">([^<]*)</span>")]
    private static partial Regex BoxTimeRegex();

    [GeneratedRegex("<span class=\"schedules__next-in\">([^<]*)</span>")]
    private static partial Regex BoxInRegex();
}
