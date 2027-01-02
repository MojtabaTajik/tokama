using System.Net;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Mvc.Testing.Handlers;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;
using Tokama.Features.Books.Kindle;
using Tokama.Features.Books.Writing;
using Tokama.Features.Digests.Run;
using Tokama.Features.Fetching;
using Tokama.Features.Fetching.Pages;
using Tokama.Features.Icons;
using Tokama.Features.Interests.PickQuiz;
using Tokama.Features.Interests.Suggest;
using Tokama.Features.Notifications;
using Tokama.Features.Notifications.Push;
using Tokama.Features.Pruning;
using Tokama.Features.Saves.DigestNote;
using Tokama.Features.Updates;
using Tokama.Shared.Data;
using Tokama.Shared.Hosting;
using Tokama.Tests.Fakes;

namespace Tokama.Tests.Infrastructure;

/// <summary>
/// Builds hosts the way <c>Program</c> does, with test settings. A test host runs no <see cref="LoopWorker"/> unless the
/// test asks for it: every one would claim, fetch, send or rank the rows the test just made. No email leaves a test host: a database has no mail account until a test stores one that
/// points at a <see cref="FakeSmtp"/>. A null value of a setting removes it.
/// </summary>
public static class TestHosts
{
    private static readonly Type[] _fetching = [typeof(FetchWorker), typeof(IconWorker), typeof(PageWorker)];

    private static readonly Type[] _digesting =
    [
        typeof(BookWorker), typeof(KindleWorker), typeof(DigestWorker),
        typeof(NotificationWorker), typeof(PushWorker), typeof(PruningWorker), typeof(SaveNoteWorker), typeof(SuggestWorker), typeof(TryWorker),
        typeof(UpdateWorker),
    ];

    /// <summary>Removes the workers that are not in <paramref name="keep"/>. Other hosted services stay.</summary>
    public static void KeepWorkers(IServiceCollection services, params Type[] keep)
    {
        for (var i = services.Count - 1; i >= 0; i--)
        {
            var descriptor = services[i];
            // The tests' database is migrated already, and the folder lock would refuse a second host on it.
            if (descriptor.ImplementationType == typeof(DatabaseStartup))
            {
                services.RemoveAt(i);
                continue;
            }

            if (descriptor.ServiceType == typeof(IHostedService) && !descriptor.IsKeyedService
                && descriptor.ImplementationType is { } type && type.IsAssignableTo(typeof(LoopWorker)) && !keep.Contains(type))
            {
                services.RemoveAt(i);
            }
        }
    }

    /// <summary>
    /// The app with the fetching workers only, in Production. <paramref name="services"/> runs after <c>Program</c> has
    /// registered everything and before the host is built, so what it registers wins over the real registrations.
    /// </summary>
    public static IHost BuildFetcher(
        string connectionString, IReadOnlyDictionary<string, string?>? settings = null, Action<IServiceCollection>? services = null) =>
        Build(Environments.Production, connectionString, settings, _fetching, builder => services?.Invoke(builder.Services));

    /// <summary>Same, in the named hosting environment.</summary>
    public static IHost BuildFetcher(string environment, string connectionString, IReadOnlyDictionary<string, string?>? settings) =>
        Build(environment, connectionString, settings, _fetching);

    /// <summary>
    /// The app with the other workers only (books, Kindle, digests, email, push, pruning, save notes, tries, updates), in Production.
    /// <paramref name="configure"/> runs before the host is built.
    /// </summary>
    public static IHost BuildDigest(
        string connectionString, IReadOnlyDictionary<string, string?>? settings = null, Action<WebApplicationBuilder>? configure = null) =>
        Build(Environments.Production, connectionString, settings, _digesting, configure);

    /// <summary>The app as <c>Program</c> lists it, with every worker, in Production.</summary>
    public static IHost BuildWithAllWorkers(string connectionString) =>
        Build(Environments.Production, connectionString, null, [.. _fetching, .. _digesting]);

    /// <summary>
    /// A web host with the given features (instead of the ones in <c>Program</c>), on a test server with
    /// header-based sign-in. The caller disposes the returned app.
    /// </summary>
    public static Task<WebApplication> StartWebAsync(
        string connectionString, IReadOnlyDictionary<string, string?>? settings, params IFeature[] features) =>
        StartWebAsync(Environments.Development, connectionString, settings, TestSignIn.Header, null, features);

    /// <summary>Same, in the named hosting environment (for example <c>Production</c>).</summary>
    public static Task<WebApplication> StartWebAsync(
        string environment, string connectionString, IReadOnlyDictionary<string, string?>? settings, params IFeature[] features) =>
        StartWebAsync(environment, connectionString, settings, TestSignIn.Header, null, features);

    /// <summary>
    /// Same, in Development, with the given way to sign in. A test with a real cookie jar passes the real current time
    /// as <paramref name="clockStart"/>.
    /// </summary>
    public static Task<WebApplication> StartWebAsync(
        string connectionString, IReadOnlyDictionary<string, string?>? settings, TestSignIn signIn, DateTimeOffset? clockStart, params IFeature[] features) =>
        StartWebAsync(Environments.Development, connectionString, settings, signIn, clockStart, features);

    /// <summary>The full form. Only <see cref="TestSignIn.Header"/> adds a test scheme.</summary>
    public static async Task<WebApplication> StartWebAsync(
        string environment, string connectionString, IReadOnlyDictionary<string, string?>? settings, TestSignIn signIn,
        DateTimeOffset? clockStart, params IFeature[] features)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = environment,
            ContentRootPath = AppContext.BaseDirectory,
        });
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(Settings(connectionString, settings));
        builder.AddTokamaWeb(features);
        builder.Services.AddSingleton<TimeProvider>(clockStart is { } start ? new FakeTimeProvider(start) : new FakeTimeProvider());
        if (signIn == TestSignIn.Header)
        {
            builder.Services.AddAuthentication(TestAuthHandler.SchemeName)
                .AddScheme<AuthenticationSchemeOptions, TestAuthHandler>(TestAuthHandler.SchemeName, _ => { });
        }

        if (signIn == TestSignIn.Cookie)
        {
            TestCookieSignIn.Register(builder.Services);
        }

        KeepWorkers(builder.Services);
        var app = builder.Build();
        app.UseTokama();
        await app.StartAsync();
        return app;
    }

    /// <summary>
    /// A browser for a test web host: cookies kept, redirects not followed (a test follows each hop), https. Unlike
    /// <see cref="Client"/> it sends no test header.
    /// </summary>
    public static HttpClient Browser(WebApplication app)
    {
        var handler = new CookieContainerHandler(new CookieContainer()) { InnerHandler = app.GetTestServer().CreateHandler() };
        return new HttpClient(handler) { BaseAddress = new Uri("https://localhost") };
    }

    /// <summary>A client for a test web host, on https like production (Secure cookies need it).</summary>
    public static HttpClient Client(WebApplication app, bool signedIn = false)
    {
        var client = app.GetTestClient();
        client.BaseAddress = new Uri("https://localhost");
        if (signedIn)
        {
            client.DefaultRequestHeaders.Add(TestAuthHandler.HeaderName, "1");
        }

        return client;
    }

    private static WebApplication Build(
        string environment, string connectionString, IReadOnlyDictionary<string, string?>? settings, Type[] workers,
        Action<WebApplicationBuilder>? configure = null)
    {
        var all = Settings(connectionString, settings);

        // A feature is chosen while the builder is created, before the settings are added.
        var builder = Tokama.Web.Program.CreateBuilder(
            [
                "--environment", environment,
                .. all.Where(s => s.Key.EndsWith(":Enabled", StringComparison.Ordinal)).Select(s => $"--{s.Key}={s.Value}"),
            ]);
        builder.WebHost.UseTestServer(); // no port: many of these hosts run at once
        builder.Configuration.AddInMemoryCollection(all);
        builder.Services.ConfigureDbContext<TokamaDbContext>(o => o.AddInterceptors(WaitingWriters.Of(connectionString)));
        configure?.Invoke(builder);
        KeepWorkers(builder.Services, workers);
        return builder.Build();
    }

    private static Dictionary<string, string?> Settings(string connectionString, IReadOnlyDictionary<string, string?>? settings)
    {
        var all = new Dictionary<string, string?>();
        all["Shared:DataFolder"] = TestDataFolder.For(connectionString);
        foreach (var (key, value) in settings ?? new Dictionary<string, string?>())
        {
            if (value is null)
            {
                all.Remove(key);
            }
            else
            {
                all[key] = value;
            }
        }

        return all;
    }
}
