using System.Diagnostics;
using System.Globalization;
using System.Security.Claims;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.DataProtection.Repositories;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Configuration.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Console;
using Microsoft.Extensions.Options;
using Tokama.Shared.Auth;
using Tokama.Shared.Data;
using Tokama.Shared.Secrets;
using Tokama.Shared.Versioning;
using Tokama.Shared.Web;
using Tokama.Shared.Web.Components.Nav;
using Tokama.Shared.Web.Slots;
using Tokama.Shared.Web.Styling;

namespace Tokama.Shared.Hosting;

/// <summary>The composition of the app. <c>Program</c> lists the features; everything else is here.</summary>
public static partial class TokamaHost
{
    /// <summary>
    /// The body of <c>Main</c>: creates the host and runs it. Any failure (including one while the host
    /// is created or started) is written to <paramref name="error"/> (default: stderr) and to the logger when there
    /// is one, and the result is exit code 1. Without this, a failed start can leave the process hanging in a container.
    /// </summary>
    /// <returns>0 after a clean shutdown, 1 after a failure.</returns>
    public static int Run(Func<IHost> create, TextWriter? error = null)
    {
        ILogger? logger = null;
        try
        {
            using var host = create();
            logger = host.Services.GetService<ILoggerFactory>()?.CreateLogger("Tokama.Host");
            host.Run();
            return 0;
        }
        catch (Exception ex) when (IsForTheOwner(ex))
        {
            // Fixed text for the owner. The exception itself has nothing more to tell, and the host has logged it.
            (error ?? Console.Error).WriteLine($"Tokama host failed: {ex.Message}");
            return 1;
        }
#pragma warning disable CA1031 // The process boundary: every failure becomes exit code 1.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            (error ?? Console.Error).WriteLine($"Tokama host failed: {ex}");
            if (logger is not null)
            {
                LogHostFailed(logger, ex);
            }

            return 1;
        }
    }

    /// <summary>
    /// The setting of a command's app: it writes no log. A command prints its own line, and a logged failure of the
    /// database names the server and the database of the connection string.
    /// </summary>
    public const string QuietConsole = "--Logging:Console:LogLevel:Default=None";

    /// <summary>
    /// Runs one command with the app's services. The app is built and never started: no port and no worker. What fails is
    /// named by its type only, because a message can quote a setting.
    /// </summary>
    /// <returns>0 when the command ran, 1 after a failure.</returns>
    public static int RunCommand(
        Func<IHost> create, Func<IServiceProvider, Task<string>> command, TextWriter? output = null, TextWriter? error = null)
    {
        ArgumentNullException.ThrowIfNull(create);
        ArgumentNullException.ThrowIfNull(command);
        try
        {
            using var host = create();
            using var scope = host.Services.CreateScope();
            (output ?? Console.Out).WriteLine(command(scope.ServiceProvider).GetAwaiter().GetResult());
            return 0;
        }
        catch (Exception ex) when (IsForTheOwner(ex))
        {
            // Fixed text for the owner.
            (error ?? Console.Error).WriteLine(ex.Message);
            return 1;
        }
#pragma warning disable CA1031 // The process boundary: every failure becomes exit code 1.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            (error ?? Console.Error).WriteLine(
                $"The command failed ({ex.GetType().Name}). Check the data folder and that the app's settings are set.");
            return 1;
        }
    }

    /// <summary>A refused database or data folder: its message is a fixed sentence that says what to do.</summary>
    private static bool IsForTheOwner(Exception exception) =>
        exception is DatabaseStartException
        || (exception is OptionsValidationException refused && refused.OptionsType == typeof(DataFolderOptions));

    /// <summary>The usage line, when it was asked for: exit code 0.</summary>
    public static int Help(string usage, TextWriter? output = null)
    {
        (output ?? Console.Out).WriteLine(usage);
        return 0;
    }

    /// <summary>A command that there is none of: one line, exit code 2.</summary>
    public static int UnknownCommand(string usage, TextWriter? error = null)
    {
        (error ?? Console.Error).WriteLine(usage);
        return 2;
    }

    [LoggerMessage(Level = LogLevel.Critical, Message = "Tokama host failed")]
    private static partial void LogHostFailed(ILogger logger, Exception exception);

    public static void AddTokamaWeb(this WebApplicationBuilder builder, params IFeature[] features)
    {
        // No HTTP client of this process sends traceparent, tracestate or baggage to the sites it calls.
        DistributedContextPropagator.Current = DistributedContextPropagator.CreateNoOutputPropagator();

        // The framework's switch trusts X-Forwarded-For from anyone who reaches the port: a new client address for every
        // try against a limit per address.
        if (bool.TryParse(builder.Configuration["ForwardedHeaders_Enabled"], out var forwarded) && forwarded)
        {
            throw new InvalidOperationException("ASPNETCORE_FORWARDEDHEADERS_ENABLED must not be true: Tokama reads no forwarding headers.");
        }

        var services = builder.Services;
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton(AppVersion.Running);
        services.AddSingleton<WorkerPulse>();
        services.AddTokamaData();

        // At Information, EF writes the full text of every command, and ASP.NET Core several lines for every request: a
        // scan then fills the log and lines are dropped. Defaults below every other configuration source, not
        // AddFilter: a filter from code would win over the environment variable that turns the lines on again.
        builder.Configuration.Sources.Insert(0, new MemoryConfigurationSource
        {
            InitialData =
            [
                new("Logging:LogLevel:Microsoft.EntityFrameworkCore.Database.Command", "Warning"),
                new("Logging:LogLevel:Microsoft.AspNetCore", "Warning"),
            ],
        });

        if (!builder.Environment.IsDevelopment())
        {
            builder.Logging.ClearProviders();
            builder.Logging.AddConsole(options => options.FormatterName = JsonLogFormatter.FormatterName);
            services.AddSingleton<ConsoleFormatter, JsonLogFormatter>();
        }

        ((IHostApplicationBuilder)builder).ConfigureContainer(
            new DefaultServiceProviderFactory(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true }));

        var duplicate = features
            .GroupBy(FeatureContext.NameOf, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault(g => g.Count() > 1);
        if (duplicate is not null)
        {
            throw new InvalidOperationException($"Feature '{duplicate.Key}' is listed more than once.");
        }

        var slots = new PageSlotRegistry();
        services.AddSingleton(slots);
        var navLinks = new NavLinks();
        services.AddSingleton(navLinks);

        var enabled = new List<IFeature>();
        foreach (var feature in features)
        {
            var name = FeatureContext.NameOf(feature);
            if (!IsOn(builder.Configuration, $"{name}:Enabled"))
            {
                continue;
            }

            feature.AddServices(new FeatureContext(name, services, builder.Configuration, slots, navLinks));
            enabled.Add(feature);
        }

        slots.Freeze();

        var set = new FeatureSet(enabled);
        services.AddSingleton(set);
        services.AddHostedService<StartupLogger>();

        // The largest form is the OPML import. Without this, every anonymous form post takes up to 30 MB.
        builder.WebHost.ConfigureKestrel(kestrel => kestrel.Limits.MaxRequestBodySize = 2 * 1024 * 1024);

        // The request-start line of this category carries the path and the query string, and both can hold a secret:
        // no request line is written on web.
        builder.Logging.AddFilter("Microsoft.AspNetCore.Hosting.Diagnostics", LogLevel.Warning);
        builder.Services.AddSingleton(StyleBundle.Load(typeof(TokamaHost).Assembly, set.IsEnabled));

        builder.Services
            .AddRazorPages(options =>
            {
                options.RootDirectory = "/";
                options.Conventions.Add(new DisabledFeaturePagesConvention(set));
            })
            .AddApplicationPart(typeof(TokamaHost).Assembly);
        AddKeyRing(builder.Services);
        builder.Services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            options.OnRejected = (context, _) =>
            {
                if (context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter))
                {
                    context.HttpContext.Response.Headers.RetryAfter =
                        ((int)Math.Ceiling(retryAfter.TotalSeconds)).ToString(CultureInfo.InvariantCulture);
                }

                return ValueTask.CompletedTask;
            };
        });
        builder.Services.AddProblemDetails();
        // A request that does not bind is the sender's fault: 400 in every environment. By default Development throws,
        // and a refused antiforgery check on a minimal endpoint with form fields then answers 500 and logs an error.
        builder.Services.Configure<RouteHandlerOptions>(options => options.ThrowOnBadRequest = false);
        builder.Services.AddSingleton<DatabaseHealthCheck>(); // one for the host: it keeps the last answer
        builder.Services.AddHealthChecks().AddCheck<DatabaseHealthCheck>("database").AddCheck<WorkerHealthCheck>("workers");
        builder.Services.AddTokamaAuth();
    }

    /// <summary>The Data Protection keys, as files in the data folder, and the protector of stored secrets.</summary>
    private static void AddKeyRing(IServiceCollection services)
    {
        DataFolder.Add(services);
        services.AddDataProtection().SetApplicationName("tokama");

        // Not PersistKeysToFileSystem: that needs the path now, while settings can still be added.
        services.AddOptions<KeyManagementOptions>().Configure<DataFolder, ILoggerFactory>((options, folder, loggers) =>
            options.XmlRepository = new FileSystemXmlRepository(new DirectoryInfo(folder.Keys), loggers));
        services.AddSingleton<ISecretProtector, SecretProtector>();
    }

    public static void UseTokama(this WebApplication app)
    {
        // Outermost, because it writes nothing itself: every response gets the headers.
        app.UseMiddleware<SecurityHeadersMiddleware>();
        // Both before everything that reads or writes a cookie.
        app.UseCookiePolicy(SchemeCookies.Policy());
        app.Use(SchemeCookies.ReadOwnNamesOnly);
        app.UseExceptionHandler("/error");
        app.UseStatusCodePagesWithReExecute("/error/{0}");
        app.UseMiddleware<ApiRepliesMiddleware>(); // after the two above: it keeps /api out of both
        // Static files are the same for every visitor. no-cache = stored, revalidated with the ETag on every use.
        app.UseStaticFiles(new StaticFileOptions
        {
            OnPrepareResponse = file =>
            {
                // The fonts and the paper have the version in the file name, so they never change under a URL.
                var path = file.Context.Request.Path;
                var versioned = path.StartsWithSegments("/_content/Tokama/shared/fonts", StringComparison.Ordinal)
                    || path.StartsWithSegments("/_content/Tokama/shared/paper", StringComparison.Ordinal);
                file.Context.Response.Headers.CacheControl = versioned ? "public, max-age=31536000, immutable" : "no-cache";
            },
        });
        app.UseRouting();   // after static files: the fallback endpoint below must not hide them
        app.UseAuthentication();
        // A session check that failed is an error, not a signed-out visitor: without this the reader would be sent to
        // /signin. The error page itself passes, as a signed-out page.
        app.Use((context, next) =>
            SessionCheck.Failure(context) is { } failure && context.Features.Get<IExceptionHandlerFeature>() is null
                ? Task.FromException(failure)
                : next(context));
        app.UseRateLimiter();
        app.UseAuthorization();
        app.UseAntiforgery();

        // There is no public home page: / only sends the reader on. Fixed local paths, and no returnUrl.
        app.MapGet("/", (ClaimsPrincipal user, NavLinks nav) => Results.LocalRedirect(
            user.Identity?.IsAuthenticated == true
                ? HomeLink.For(nav, signedInChrome: true)?.Href ?? "/settings/account"
                : "/signin")).AllowAnonymous();
        app.MapHealthChecks("/health").AllowAnonymous();
        app.MapStyleBundle();
        app.MapRazorPages();

        // Unmatched paths would get the fallback policy's answer (302 or 401). This gives them an anonymous 404.
        // Paths that exist and need a user still answer 302 or 401.
        app.MapFallback("{**path}", () => Results.NotFound()).AllowAnonymous();

        foreach (var feature in app.Services.GetRequiredService<FeatureSet>().Enabled)
        {
            feature.MapEndpoints(app);
        }
    }

    /// <summary>A switch that is on unless set to false. A value that is neither true nor false stops the start.</summary>
    private static bool IsOn(ConfigurationManager configuration, string key)
    {
        var value = configuration[key];
        if (string.IsNullOrEmpty(value))
        {
            return true;
        }

        return bool.TryParse(value, out var enabled)
            ? enabled
            : throw new InvalidOperationException($"Configuration key '{key}' must be true or false, but is '{value}'.");
    }
}
