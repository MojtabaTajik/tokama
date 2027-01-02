using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Microsoft.Playwright;

namespace Tokama.Tests.Infrastructure;

/// <summary>
/// One headless Chromium per test class, for page scripts that hold state. A machine needs the browser once:
/// <c>pwsh tests/Tokama.Tests/bin/Debug/net10.0/playwright.ps1 install chromium</c>.
/// </summary>
public sealed class BrowserFixture : IAsyncLifetime
{
    private IPlaywright? _playwright;
    private IBrowser? _browser;

    public async ValueTask InitializeAsync()
    {
        _playwright = await Playwright.CreateAsync();
        _browser = await _playwright.Chromium.LaunchAsync();
    }

    public async ValueTask DisposeAsync()
    {
        if (_browser is not null)
        {
            await _browser.DisposeAsync();
        }

        _playwright?.Dispose();
    }

    /// <summary>An empty browser context, for pages that the web host does not serve.</summary>
    public Task<IBrowserContext> NewContextAsync(BrowserNewContextOptions? options = null) => _browser!.NewContextAsync(options);

    /// <summary>
    /// The real web host on a loopback port, and a browser page signed in by the test header. https with a
    /// certificate made here: the antiforgery cookie is Secure, and CI has no development certificate.
    /// </summary>
    public Task<BrowserSession> OpenAsync(string connectionString, Action<IServiceCollection>? testServices = null) =>
        StartAsync(
            new TokamaWebFactory(connectionString, testServices: testServices),
            new Dictionary<string, string> { [TestAuthHandler.HeaderName] = "1" });

    /// <summary>As <see cref="OpenAsync"/>, for a reader with scripts turned off.</summary>
    public Task<BrowserSession> OpenWithoutScriptsAsync(string connectionString) =>
        StartAsync(
            new TokamaWebFactory(connectionString),
            new Dictionary<string, string> { [TestAuthHandler.HeaderName] = "1" },
            scripts: false);

    /// <summary>
    /// A signed-out visitor in <paramref name="timeZone"/>, with the app's own session cookie scheme, so that the real
    /// sign-in form works. The host has the real time, as the browser's cookie jar does.
    /// </summary>
    public Task<BrowserSession> OpenSignedOutAsync(string connectionString, string timeZone) =>
        StartAsync(new TokamaWebFactory(connectionString, signIn: TestSignIn.Cookie, clockStart: TestNames.Now), [], timeZone);

    /// <summary>
    /// A visitor, signed out unless <paramref name="signedIn"/>, on plain http under <paramref name="hostName"/>, which this browser resolves to loopback.
    /// The <paramref name="channel"/> "chromium" is the full browser, for what the headless shell lacks: notifications.
    /// </summary>
    public async Task<BrowserSession> OpenPlainHttpAsync(
        string connectionString, string hostName, string timeZone, Action<IServiceCollection>? testServices = null,
        DateTimeOffset? clockStart = null, string? channel = null, bool signedIn = false)
    {
        var factory = new TokamaWebFactory(
            connectionString, signIn: signedIn ? TestSignIn.Header : TestSignIn.Cookie,
            clockStart: clockStart ?? TestNames.Now, testServices: testServices);
        factory.UseKestrel(o => o.Listen(IPAddress.Loopback, 0));
        factory.StartServer();
        var port = new Uri(factory.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single()).Port;
        var browser = await _playwright!.Chromium.LaunchAsync(
            new() { Channel = channel, Args = [$"--host-resolver-rules=MAP {hostName} 127.0.0.1"] });
        var context = await browser.NewContextAsync(new BrowserNewContextOptions
        {
            BaseURL = $"http://{hostName}:{port}",
            TimezoneId = timeZone,
            ExtraHTTPHeaders = signedIn ? new Dictionary<string, string> { [TestAuthHandler.HeaderName] = "1" } : null,
        });
        return new BrowserSession(factory, null, context, await context.NewPageAsync(), browser);
    }

    private async Task<BrowserSession> StartAsync(
        TokamaWebFactory factory, Dictionary<string, string> headers, string? timeZone = null, bool scripts = true)
    {
        var certificate = Certificate();
        factory.UseKestrel(o => o.Listen(IPAddress.Loopback, 0, listen => listen.UseHttps(certificate)));
        factory.StartServer();
        var address = factory.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();

        var context = await _browser!.NewContextAsync(new BrowserNewContextOptions
        {
            BaseURL = address,
            IgnoreHTTPSErrors = true,
            TimezoneId = timeZone,
            ExtraHTTPHeaders = headers,
            JavaScriptEnabled = scripts,
        });
        return new BrowserSession(factory, certificate, context, await context.NewPageAsync());
    }

    internal static X509Certificate2 Certificate()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256);
        using var made = request.CreateSelfSigned(DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddYears(200));
        // Re-read from PKCS#12: SChannel and macOS do not use an ephemeral key for TLS.
        return X509CertificateLoader.LoadPkcs12(made.Export(X509ContentType.Pkcs12), password: null);
    }
}

public sealed class BrowserSession(
    TokamaWebFactory factory, X509Certificate2? certificate, IBrowserContext context, IPage page, IBrowser? ownBrowser = null)
    : IAsyncDisposable
{
    public IPage Page { get; } = page;

    /// <summary>The browser's cookie jar and its other tabs.</summary>
    public IBrowserContext Context => context;

    /// <summary>The host's clock. It stands still until a test moves it.</summary>
    public FakeTimeProvider Clock => factory.Clock;

    public async ValueTask DisposeAsync()
    {
        await context.DisposeAsync();
        await factory.DisposeAsync();
        certificate?.Dispose();
        if (ownBrowser is not null)
        {
            await ownBrowser.DisposeAsync();
        }
    }
}
