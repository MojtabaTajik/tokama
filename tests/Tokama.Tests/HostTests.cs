using System.Diagnostics;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Tokama.Shared.Data;
using Tokama.Shared.Data.Entities;
using Tokama.Shared.Hosting;
using Tokama.Tests.Infrastructure;

namespace Tokama.Tests;

/// <summary>
/// The app builds, starts and stops. Building proves <c>ValidateOnBuild</c> (every registration can be resolved);
/// starting proves the options validation.
/// </summary>
public sealed class HostTests(TestDb db) : IClassFixture<TestDb>
{
    [Fact]
    public void The_app_has_exactly_these_workers_each_once()
    {
        var builder = Tokama.Web.Program.CreateBuilder([]);

        var workers = builder.Services
            .Where(d => d.ServiceType == typeof(IHostedService) && d.ImplementationType?.IsAssignableTo(typeof(LoopWorker)) == true)
            .Select(d => d.ImplementationType!.Name)
            .Order(StringComparer.Ordinal);

        Assert.Equal(
            [
                "BookWorker", "DigestWorker", "FetchWorker", "IconWorker", "KindleWorker",
                "NotificationWorker", "PageWorker", "PruningWorker", "PushWorker", "SaveNoteWorker",
                "SuggestWorker", "TryWorker", "UpdateWorker",
            ],
            workers);
    }

    [Fact]
    public async Task The_app_starts_and_stops_with_every_worker()
    {
        using var host = TestHosts.BuildWithAllWorkers(db.ConnectionString);

        Assert.Equal(13, host.Services.GetServices<IHostedService>().OfType<LoopWorker>().Count());
        await host.StartAsync(TestContext.Current.CancellationToken);
        await host.StopAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task A_second_app_on_the_folder_does_not_start_and_the_stopped_app_leaves_one_file()
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = Directory.CreateTempSubdirectory("tokama-test-");
        try
        {
            var log = Path.Combine(folder.FullName, "tokama.db-wal");
            await using var first = App(folder.FullName);
            await first.StartAsync(ct);

            await using (var second = App(folder.FullName))
            {
                var refused = await Assert.ThrowsAsync<DatabaseStartException>(() => second.StartAsync(ct));
                Assert.Equal("Another Tokama is using this data folder. Stop it first.", refused.Message);
            }

            await using (var scope = first.Services.CreateAsyncScope())
            {
                var context = scope.ServiceProvider.GetRequiredService<TokamaDbContext>();
                context.Feeds.Add(new Feed { Url = "https://one.example/", FetchInterval = TimeSpan.FromHours(1) });
                await context.SaveChangesAsync(ct);
            }

            Assert.True(File.Exists(log));
            await first.StopAsync(ct);
            Assert.False(File.Exists(log));
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    /// <summary>The app as <c>Program</c> builds it, with its database start and without its workers.</summary>
    private static WebApplication App(string dataFolder)
    {
        var builder = Tokama.Web.Program.CreateBuilder(["--environment", "Production"]);
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection([new("Shared:DataFolder", dataFolder)]);
        foreach (var worker in builder.Services.Where(d => d.ImplementationType?.IsAssignableTo(typeof(LoopWorker)) == true).ToList())
        {
            builder.Services.Remove(worker);
        }

        return builder.Build();
    }

    [Fact]
    public async Task A_test_web_host_runs_no_worker()
    {
        await using var factory = new TokamaWebFactory(db.ConnectionString);

        Assert.Empty(factory.Services.GetServices<IHostedService>().OfType<LoopWorker>());
    }

    [Fact]
    public async Task The_fetching_host_starts_and_stops()
    {
        using var host = TestHosts.BuildFetcher(db.ConnectionString);

        await host.StartAsync(TestContext.Current.CancellationToken);
        await host.StopAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task The_digesting_host_starts_and_stops()
    {
        using var host = TestHosts.BuildDigest(db.ConnectionString);

        await host.StartAsync(TestContext.Current.CancellationToken);
        await host.StopAsync(TestContext.Current.CancellationToken);
    }

    [Theory]
    [InlineData("reset-pasword")]
    [InlineData("reset-password", "now")]
    [InlineData("help")]
    public async Task A_word_that_is_no_command_prints_one_line_and_exits_with_2(params string[] args)
    {
        var (exitCode, output, error) = await RunProgramAsync(db.ConnectionString, args);

        Assert.Equal(2, exitCode);
        Assert.Equal("", output);
        Assert.Equal("Unknown command. Usage: tokama [reset-password | restore [<name> | -]]", error.TrimEnd());
    }

    [Theory]
    [InlineData("--help")]
    [InlineData("-h")]
    public async Task Asking_for_help_prints_the_usage_and_starts_nothing(string word)
    {
        var (exitCode, output, error) = await RunProgramAsync(db.ConnectionString, word);

        Assert.Equal("", error);
        Assert.Equal("Usage: tokama [reset-password | restore [<name> | -]]", output.TrimEnd());
        Assert.Equal(0, exitCode);
    }

    [Fact]
    public async Task The_program_runs_reset_password_says_one_thing_and_ends()
    {
        var (exitCode, output, error) = await RunProgramAsync(db.ConnectionString, "reset-password");

        Assert.Equal("", error);
        Assert.Equal(Tokama.Features.Auth.PasswordReset.Done, output.TrimEnd());
        Assert.Equal(0, exitCode);
    }

    [Fact]
    public async Task Reset_password_without_a_database_makes_none_and_exits_with_1()
    {
        var folder = Directory.CreateTempSubdirectory("tokama-test-");
        try
        {
            var (exitCode, output, error) = await RunProgramInAsync(folder.FullName, ["reset-password"]);

            Assert.Equal(1, exitCode);
            Assert.Equal("", output);
            Assert.Equal("Start Tokama once before you reset the password.", error.TrimEnd());
            Assert.False(File.Exists(Path.Combine(folder.FullName, "tokama.db")));
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Fact]
    public void A_command_starts_nothing_of_the_app()
    {
        var started = false;
        using var host = TestHosts.BuildFetcher(db.ConnectionString);
        var lifetime = host.Services.GetRequiredService<IHostApplicationLifetime>();
        using var registration = lifetime.ApplicationStarted.Register(() => started = true);

        var exitCode = TokamaHost.RunCommand(() => host, _ => Task.FromResult("done"), TextWriter.Null);

        Assert.Equal(0, exitCode);
        Assert.False(started);
    }

    /// <summary>The built program as a process of its own, in Production, which is how a container runs it.</summary>
    private static Task<(int ExitCode, string Output, string Error)> RunProgramAsync(string connectionString, params string[] args) =>
        RunProgramInAsync(TestDataFolder.For(connectionString), args);

    private static async Task<(int ExitCode, string Output, string Error)> RunProgramInAsync(string dataFolder, string[] args)
    {
        var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = AppContext.BaseDirectory,
        };
        start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "Tokama.Web.dll"));
        foreach (var arg in args)
        {
            start.ArgumentList.Add(arg);
        }

        start.Environment["ASPNETCORE_ENVIRONMENT"] = "Production";
        start.Environment["Shared__DataFolder"] = dataFolder;
        using var process = Process.Start(start)!;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        limit.CancelAfter(TimeSpan.FromMinutes(1));
        try
        {
            var output = process.StandardOutput.ReadToEndAsync(limit.Token);
            var error = process.StandardError.ReadToEndAsync(limit.Token);
            await process.WaitForExitAsync(limit.Token);
            return (process.ExitCode, await output, await error);
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(); // it started a server instead of ending
            }
        }
    }

    [Fact]
    public void Run_returns_1_and_reports_when_the_host_cannot_be_created()
    {
        var error = new StringWriter();

        var exitCode = TokamaHost.Run(() => throw new InvalidOperationException("no host today"), error);

        Assert.Equal(1, exitCode);
        Assert.Contains("no host today", error.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("reset-password")]
    public async Task A_refused_data_folder_is_one_sentence_without_a_stack(string? command)
    {
        // A file in the place of the data folder: nothing can be written there.
        var file = Path.GetTempFileName();
        try
        {
            var (exitCode, _, error) = await RunProgramInAsync(file, command is null ? [] : [command]);

            Assert.Equal(1, exitCode);
            var said = "Tokama can't write to its data folder. Check the volume and that user 1654 owns it.";
            Assert.Equal(command is null ? $"Tokama host failed: {said}" : said, error.Trim());
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public void Run_returns_1_when_the_host_fails_to_start()
    {
        var error = new StringWriter();

        // A data folder inside the app's own files is refused at start.
        var exitCode = TokamaHost.Run(
            () => TestHosts.BuildFetcher(db.ConnectionString, new Dictionary<string, string?> { ["Shared:DataFolder"] = AppContext.BaseDirectory }),
            error);

        Assert.Equal(1, exitCode);
        Assert.Contains("data folder", error.ToString(), StringComparison.Ordinal);
    }
}
