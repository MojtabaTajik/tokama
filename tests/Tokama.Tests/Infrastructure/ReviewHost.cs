using System.Globalization;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Tokama.Shared.Auth;
using Tokama.Shared.Web.Components.Nav;
using Tokama.Tests.Features.ApiKeys;
using Tokama.Tests.Features.Books;
using Tokama.Tests.Features.DigestPage;
using Tokama.Tests.Features.Feeds;
using Tokama.Tests.Features.Saves;
using Tokama.Tests.Features.Schedules;
using Tokama.Tests.Features.Updates;

namespace Tokama.Tests.Infrastructure;

/// <summary>
/// The shared screenshot tool, not a test: it serves the real web host on loopback so a page can be opened in a
/// browser and tried. The design boards are written by <c>Design/BoardTests</c>, not from here. Run it with
/// <c>dotnet test tests/Tokama.Tests --filter "FullyQualifiedName~ReviewHost" --explicit only</c>.
/// <list type="bullet">
/// <item><c>https://localhost:5180</c>: signed out. <c>https://localhost:5181</c>: signed in as the owner.
/// <c>https://localhost:5182</c>: a new installation, for <c>/setup</c>. Set <c>TOKAMA_REVIEW_PORT=n</c> to use
/// <c>n</c>, <c>n+1</c> and <c>n+2</c> (parallel worktrees). The password is <c>TestAccount.Password</c>.</item>
/// <item>https uses the ASP.NET Core development certificate (<c>dotnet dev-certs https --trust</c>), so forms post.</item>
/// <item>It runs the real feature list. The links the features will register are added only
/// while no feature has registered that href, so the shell looks complete before every slice exists.</item>
/// <item>A slice that needs rows for its page adds <c>Features/&lt;Name&gt;/&lt;Name&gt;ReviewData.cs</c> and one line
/// to <see cref="SeedAsync"/>. There is no sign-in bypass in <c>src/</c>, and no assertion or screenshot here.</item>
/// </list>
/// </summary>
public sealed class ReviewHost(TestDb db, DatabaseFixture databases) : IClassFixture<TestDb>
{
    private const int _defaultPort = 5180;

    private static readonly (string Label, string Href, int Order, NavArea Area, string Icon)[] _probeLinks =
    [
        ("Today", "/today", 10, NavArea.Main, "newspaper"),
        ("Feeds", "/feeds", 20, NavArea.Main, "rss"),
        ("Interests", "/interests", 30, NavArea.Main, "heart"),
        ("Schedule", "/settings/schedule", 10, NavArea.Settings, "clock"),
        ("API key", "/settings/api-key", 20, NavArea.Settings, "key"),
        ("Account", "/settings/account", 50, NavArea.Settings, "user"),
    ];

    [Fact(Explicit = true)]
    public async Task Serve_for_a_visual_review()
    {
        var port = int.TryParse(Environment.GetEnvironmentVariable("TOKAMA_REVIEW_PORT"), CultureInfo.InvariantCulture, out var p) ? p : _defaultPort;
        await SeedAsync(db.ConnectionString);

        await using var signedOut = Start(db.ConnectionString, port, signedIn: false);
        await using var signedIn = Start(db.ConnectionString, port + 1, signedIn: true);
        var empty = new TestDb(databases);
        await empty.InitializeAsync();
        await using (var context = empty.NewContext())
        {
            await TestAccount.ClearAsync(context);
        }

        await using var fresh = Start(empty.ConnectionString, port + 2, signedIn: false);
        Console.WriteLine($"Review host: https://localhost:{port} (signed out), https://localhost:{port + 1} (signed in), https://localhost:{port + 2} (new installation). Stop it with Ctrl+C.");

        try
        {
            await Task.Delay(TimeSpan.FromMinutes(30), TestContext.Current.CancellationToken);
        }
        catch (OperationCanceledException)
        {
        }

        await empty.DisposeAsync();
    }

    /// <summary>One line per slice that has sample rows: <c>await FeedsReviewData.InsertAsync(connectionString);</c>.</summary>
    private static async Task SeedAsync(string connectionString)
    {
        var today = Variable("TOKAMA_REVIEW_TODAY");
        await FeedsReviewData.InsertAsync(connectionString, activity: today is null);
        await ApiKeyReviewData.InsertAsync(connectionString, Variable("TOKAMA_REVIEW_API_KEY_STATE") ?? "none");
        await ScheduleReviewData.InsertAsync(
            connectionString, int.TryParse(Variable("TOKAMA_REVIEW_SCHEDULE_DIGESTS"), CultureInfo.InvariantCulture, out var digests) ? digests : null);
        await DigestPageReviewData.InsertAsync(connectionString, today);
        await SavesReviewData.InsertAsync(connectionString);
        await BooksReviewData.InsertAsync(connectionString, Variable("TOKAMA_REVIEW_BOOK") ?? "on", Variable("TOKAMA_REVIEW_KINDLE") == "on");
        await UpdatesReviewData.InsertAsync(connectionString);
    }

    private static string? Variable(string name) => Environment.GetEnvironmentVariable(name);

    private static WebApplicationFactory<Tokama.Web.Program> Start(string connectionString, int port, bool signedIn)
    {
        var factory = new TokamaWebFactory(connectionString);
        var configured = factory.WithWebHostBuilder(b => b.ConfigureServices(services =>
        {
            // The test host challenges with 401. A reviewer should see the production redirect to /signin.
            services.PostConfigure<AuthenticationOptions>(o => o.DefaultChallengeScheme = AuthSchemes.Cookie);
            services.AddSingleton<IStartupFilter>(new ReviewStartupFilter(signedIn));
        }));
        configured.UseKestrel(o => o.ListenLocalhost(port, listen => listen.UseHttps()));
        configured.StartServer();
        return configured;
    }

    private sealed class ReviewStartupFilter(bool signedIn) : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            var links = app.ApplicationServices.GetRequiredService<NavLinks>();
            foreach (var (label, href, order, area, icon) in _probeLinks)
            {
                if (!links.For(area).Any(l => l.Href == href))
                {
                    links.Add(new NavLink(label, href, order, area, icon));
                }
            }

            if (signedIn)
            {
                app.Use((context, nextMiddleware) =>
                {
                    context.Request.Headers[TestAuthHandler.HeaderName] = "1";
                    return nextMiddleware(context);
                });
            }

            next(app);
        };
    }
}
