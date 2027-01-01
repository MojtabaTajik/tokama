using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Playwright;

namespace Tokama.Tests.Features.Saves;

/// <summary>A request to Tokama as it arrived.</summary>
internal sealed record Sent(string Method, string Path, string? Authorization, string? ContentType, string Body);

/// <summary>
/// The extension as Chromium runs it, with its service worker and its hidden document, for an episode. Two things are
/// not the released ones: the recognizer is a fake that makes words up, and the sound's site is granted in the manifest,
/// since nobody answers Chrome's question here. Tokama and the sounds' sites are one loopback server under their names;
/// as Tokama it lets every origin in, which stands for the permission that the reader gave when connecting.
/// </summary>
internal sealed class ExtensionRun : IAsyncDisposable
{
    public const string SoundSite = "http://sound.example";

    /// <summary>A site that allows no other origin to read it, and that the manifest grants nothing.</summary>
    public const string ClosedSite = "http://closed.example";

    // The protocol of recognizer/engine.js. MODE: "talks" gives words for each piece of sound, "quiet" gives none,
    // "run-on" gives one piece of 2,500 characters without a space, and "language" gives up as on a language that Tokama doesn't transcribe.
    private const string _engine =
        """
        let pieces = 0;
        onmessage = async ({ data }) => {
          if (data.pcm) await new Promise((done) => setTimeout(done, DELAY));
          if (data.pcm && MODE === 'language') return postMessage({ failed: 'language' });
          const words = data.pcm && MODE === 'talks' ? [{ start: pieces++ * 31.4, text: 'made up words '.repeat(20).trim() }] : [];
          if (data.pcm && MODE === 'run-on' && !pieces++) words.push({ start: 0, text: 'x'.repeat(2500) });
          postMessage({ segments: words });
        };
        """;

    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("tokama-run-");
    private IPlaywright _playwright = null!;
    private WebApplication _server = null!;
    private IBrowserContext _context = null!;
    private IPage _watch = null!;
    private string _id = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>The requests to Tokama, in order.</summary>
    public ConcurrentQueue<Sent> Requests { get; } = new();

    /// <summary>The paths of the sounds that were asked for.</summary>
    public ConcurrentQueue<string> Sounds { get; } = new();

    /// <summary>Tokama's answer; a status of 0 drops the connection.</summary>
    public Func<Sent, (int Status, string? Body)> Answer { get; set; } = sent =>
        sent.Body.Contains("\"segments\"", StringComparison.Ordinal)
            ? (201, """{"id":7,"state":"saved"}""")
            : (200, """{"state":"no_transcript"}""");

    /// <summary>The level that Tokama's answers name.</summary>
    public string Level { get; set; } = "1";

    /// <summary>When set, Tokama's requests go to this host and <see cref="Answer"/> is not used.</summary>
    public HttpClient? Host { get; set; }

    public static async Task<ExtensionRun> StartAsync(string mode = "talks", int delay = 0, string code = ExtensionPage.Code)
    {
        var run = new ExtensionRun();
        await run.ServeAsync();
        run.Pack(mode, delay);
        run._playwright = await Playwright.CreateAsync();
        await run.OpenBrowserAsync();
        await run.EvaluateAsync<object?>(
            "([address, code]) => chrome.storage.local.set({ address, code, level: 1 })", new[] { ExtensionPage.Address, code });
        return run;
    }

    /// <summary>The browser is closed and started again on the same profile.</summary>
    public async Task RestartBrowserAsync()
    {
        await _context.CloseAsync();
        await OpenBrowserAsync();
    }

    /// <summary>Chrome ends an idle service worker; this does it at once.</summary>
    public async Task StopWorkerAsync()
    {
        var cdp = await _context.NewCDPSessionAsync(_watch);
        await cdp.SendAsync("ServiceWorker.enable");
        await cdp.SendAsync("ServiceWorker.stopAllWorkers");
        await cdp.DetachAsync();
    }

    public Task<T> EvaluateAsync<T>(string script, object? argument = null) => _watch.EvaluateAsync<T>(script, argument);

    /// <summary>A message to background.js, as the popup sends it.</summary>
    public Task SendAsync(object message) => EvaluateAsync<object?>("message => chrome.runtime.sendMessage(message)", message);

    public Task SaveAsync(
        string sound, string title = "Why easy miles make you faster", string page = "https://show.example/p/easy-miles",
        int seconds = 0) =>
        SendAsync(new
        {
            to = "background",
            cmd = "save",
            episode = new { url = page, sound, title, seconds, feeds = Array.Empty<string>() },
        });

    /// <summary>The list that background.js keeps.</summary>
    public async Task<JsonElement[]> JobsAsync()
    {
        var jobs = await EvaluateAsync<JsonElement>("async () => (await chrome.storage.local.get(['episodes'])).episodes ?? []");
        return [.. jobs.EnumerateArray()];
    }

    /// <summary>The hidden documents that are open.</summary>
    public Task<int> DocumentsAsync() =>
        EvaluateAsync<int>("async () => (await chrome.runtime.getContexts({ contextTypes: ['OFFSCREEN_DOCUMENT'] })).length");

    /// <summary>Waits until <paramref name="wanted"/> holds.</summary>
    public static async Task UntilTrueAsync(Func<Task<bool>> wanted)
    {
        for (var i = 0; i < 600 && !await wanted(); i++)
        {
            await Task.Delay(50, Ct);
        }

        Assert.True(await wanted());
    }

    public Task<string> BadgeAsync() => EvaluateAsync<string>("() => chrome.action.getBadgeText({})");

    public async Task<JsonElement> UntilAsync(Func<JsonElement, bool> wanted, int index = 0)
    {
        JsonElement[] jobs = [];
        for (var i = 0; i < 600; i++)
        {
            jobs = await JobsAsync();
            if (jobs.Length > index && wanted(jobs[index]))
            {
                return jobs[index];
            }

            await Task.Delay(50, Ct);
        }

        throw new TimeoutException("The episode stayed at " + string.Join(", ", jobs.Select(job => job.GetRawText())));
    }

    public Task<JsonElement> UntilStateAsync(string state, int index = 0) =>
        UntilAsync(job => job.GetProperty("state").GetString() == state, index);

    /// <summary>The popup as a page of its own: its box about the episode.</summary>
    public async Task<string> PopupTextAsync()
    {
        var popup = await _context.NewPageAsync();
        await popup.GotoAsync($"chrome-extension://{_id}/popup.html");
        var box = popup.Locator("#job");
        await Assertions.Expect(box).Not.ToBeEmptyAsync();
        var text = await box.InnerTextAsync();
        await popup.CloseAsync();
        return text;
    }

    /// <summary>An MP3 of silent frames, 26 ms each: 128 kbit/s, or 32 so that hours of it stay small.</summary>
    private static byte[] Mp3(int frames, bool low)
    {
        var (rate, length) = low ? ((byte)0x10, 104) : ((byte)0x90, 417);
        var bytes = new byte[frames * length];
        for (var i = 0; i < bytes.Length; i += length)
        {
            (bytes[i], bytes[i + 1], bytes[i + 2]) = (0xFF, 0xFB, rate);
        }

        return bytes;
    }

    public async ValueTask DisposeAsync()
    {
        await _context.DisposeAsync();
        _playwright.Dispose();
        await _server.DisposeAsync();
        _folder.Delete(recursive: true);
    }

    private string Extension => Path.Combine(_folder.FullName, "extension");

    // A copy of the folder, with the fake engine and the granted hosts.
    private void Pack(string mode, int delay)
    {
        var source = ExtensionFiles.Path("");
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(Extension, Path.GetRelativePath(source, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target);
        }

        File.WriteAllText(
            Path.Combine(Extension, "recognizer", "engine.js"),
            _engine.Replace("DELAY", delay.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)
                .Replace("MODE", $"'{mode}'", StringComparison.Ordinal));
        File.WriteAllText(Path.Combine(Extension, "watch.html"), "<!doctype html><title>watch</title>");
        var manifest = Path.Combine(Extension, "manifest.json");
        var text = File.ReadAllText(manifest);
        const string key = "\"optional_host_permissions\"";
        Assert.Contains(key, text, StringComparison.Ordinal);
        File.WriteAllText(manifest, text.Replace(
            key, $"\"host_permissions\": [\"{SoundSite}/*\"],\n  {key}", StringComparison.Ordinal));
    }

    private async Task OpenBrowserAsync()
    {
        var server = new Uri(_server.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single());
        var to = $"127.0.0.1:{server.Port}";
        _context = await _playwright.Chromium.LaunchPersistentContextAsync(Path.Combine(_folder.FullName, "profile"), new()
        {
            // The full Chromium: the headless shell loads no extensions.
            Channel = "chromium",
            Args =
            [
                $"--load-extension={Extension}",
                $"--disable-extensions-except={Extension}",
                $"--host-resolver-rules=MAP tokama.example {to}, MAP sound.example {to}, MAP closed.example {to}",
            ],
        });
        _watch = await _context.NewPageAsync();
        _id = await IdAsync();
        await _watch.GotoAsync($"chrome-extension://{_id}/watch.html");
    }

    // Chrome derives the id from the folder's path; the running service worker says it.
    private async Task<string> IdAsync()
    {
        var cdp = await _context.NewCDPSessionAsync(_watch);
        for (var i = 0; i < 200; i++)
        {
            var targets = await cdp.SendAsync("Target.getTargets");
            var worker = targets!.Value.GetProperty("targetInfos").EnumerateArray()
                .Select(target => new Uri(target.GetProperty("url").GetString()!))
                .FirstOrDefault(url => url.AbsolutePath == "/background.js");
            if (worker is not null)
            {
                await cdp.DetachAsync();
                return worker.Host;
            }

            await Task.Delay(50, Ct);
        }

        throw new TimeoutException("The extension did not start.");
    }

    private async Task ServeAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        _server = builder.Build();
        _server.Run(HandleAsync);
        await _server.StartAsync(Ct);
    }

    private async Task HandleAsync(HttpContext http)
    {
        var path = http.Request.Path.Value!;
        var headers = http.Response.Headers;
        if (http.Request.Host.Host != new Uri(ExtensionPage.Address).Host)
        {
            Sounds.Enqueue(path);
            if (http.Request.Host.Host == new Uri(SoundSite).Host)
            {
                headers.AccessControlAllowOrigin = "*";
            }

            // A sound that says it is over 300 MB: nothing more of it needs to arrive.
            if (path == "/huge.mp3")
            {
                http.Response.ContentLength = (300L * 1024 * 1024) + 1;
                await http.Response.Body.WriteAsync(Mp3(1, low: true), Ct);
                await http.Response.Body.FlushAsync(Ct);
                await Task.Delay(Timeout.Infinite, http.RequestAborted).ContinueWith(_ => { }, TaskScheduler.Default);
                return;
            }

            // The name says what is there: "/3000.mp3" is 3000 frames, "/3000.m4a" is not sound, any other is not there.
            if (!int.TryParse(Path.GetFileNameWithoutExtension(path), out var frames))
            {
                http.Response.StatusCode = 404;
                return;
            }

            var sound = path.EndsWith(".mp3", StringComparison.Ordinal) ? Mp3(frames, http.Request.QueryString.Value == "?low") : new byte[frames];
            await http.Response.Body.WriteAsync(sound, Ct);
            return;
        }

        headers.AccessControlAllowOrigin = "*";
        headers.AccessControlAllowHeaders = "Authorization, Content-Type";
        headers.AccessControlAllowMethods = "GET, POST, DELETE";
        headers.AccessControlExposeHeaders = "Tokama-Api, Retry-After";
        if (HttpMethods.IsOptions(http.Request.Method))
        {
            http.Response.StatusCode = 204;
            return;
        }

        using var reader = new StreamReader(http.Request.Body, Encoding.UTF8);
        var sent = new Sent(
            http.Request.Method, path, http.Request.Headers.Authorization, http.Request.ContentType, await reader.ReadToEndAsync(Ct));
        Requests.Enqueue(sent);
        int status;
        string? body;
        if (Host is null)
        {
            (status, body) = Answer(sent);
            headers["Tokama-Api"] = Level;
        }
        else
        {
            using var message = new HttpRequestMessage(new HttpMethod(sent.Method), path);
            message.Headers.TryAddWithoutValidation("Authorization", sent.Authorization);
            message.Content = new StringContent(sent.Body, Encoding.UTF8);
            message.Content.Headers.ContentType = null;
            message.Content.Headers.TryAddWithoutValidation("Content-Type", sent.ContentType);
            using var response = await Host.SendAsync(message, Ct);
            (status, body) = ((int)response.StatusCode, await response.Content.ReadAsStringAsync(Ct));
            if (response.Headers.TryGetValues("Tokama-Api", out var level))
            {
                headers["Tokama-Api"] = level.Single();
            }
        }

        if (status == 0)
        {
            http.Abort();
            return;
        }

        http.Response.StatusCode = status;
        if (body is not null)
        {
            http.Response.ContentType = "application/json";
            await http.Response.WriteAsync(body, Ct);
        }
    }
}
