using System.Text;
using Tokama.Shared.Feeds;
using Tokama.Shared.SafeHttp;
using Tokama.Shared.Text;

namespace Tokama.Features.Saves.Episodes;

/// <summary>
/// The ready transcript that a podcast's own feed offers for an episode. Everything here came from a page that anyone can
/// write: every address goes through <see cref="SafeHttpClient"/> without the home network, and the sound's address is
/// never requested, also when it comes as a feed, as a transcript or as a redirect.
/// </summary>
internal sealed class EpisodeTranscripts(SafeHttpClient http, TimeProvider time)
{
    // For the whole lookup: at most 3 feeds and 1 transcript.
    private static readonly TimeSpan _budget = TimeSpan.FromSeconds(10);
    private const int _feedBytes = 8 * 1024 * 1024;
    private const int _transcriptBytes = 2 * 1024 * 1024;

    // A title that names an episode: shorter ones ("Episode 12") begin too many others.
    private const int _nameLength = 12;

    // A parsed feed of megabytes takes much memory: two at a time, whatever the extension sends.
    private static readonly SemaphoreSlim _gate = new(2);

    /// <summary>Empty when there is none: also when something fails, is too big or takes too long.</summary>
    public async Task<List<SaveSegment?>> FindAsync(EpisodeRequest request, CancellationToken ct)
    {
        var started = time.GetTimestamp();
        if (!await _gate.WaitAsync(_budget, ct))
        {
            return [];
        }

        try
        {
            var sound = Same(SaveContent.Address(request.Sound)!.Url);
            var entry = await EntryAsync(request, sound, started, ct);
            if (entry is null || Choose(entry) is not { } transcript)
            {
                return [];
            }

            var response = await GetAsync(
                transcript.Url, [sound, Same(entry.Sound?.AbsoluteUri)], _transcriptBytes, started, ct);
            return response is null
                ? []
                : Subtitles.Read(Encoding.UTF8.GetString(response.Body.Span), transcript.Type == "text/vtt");
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// The feed's entry of this sound that names a transcript: a page can link several feeds, and not each names one. When
    /// no feed has the sound, the entry of this page, but only when the feeds have exactly one and it has the episode's
    /// name: a page with a second sound must not get the first one's words.
    /// </summary>
    private async Task<ParsedEntry?> EntryAsync(EpisodeRequest request, string sound, long started, CancellationToken ct)
    {
        var page = SaveContent.Address(request.Url)!.Canonical;
        var ofPage = new Dictionary<string, ParsedEntry>(StringComparer.Ordinal);
        var heard = false;
        foreach (var address in (request.Feeds ?? []).Distinct(StringComparer.Ordinal))
        {
            if (SaveContent.Address(address) is not { } feed
                || await GetAsync(new Uri(feed.Url), [sound], _feedBytes, started, ct) is not { } response
                || FeedParser.Parse(response.Body, response.ContentType, response.FinalUrl) is not { } parsed)
            {
                continue;
            }

            foreach (var entry in parsed.Entries)
            {
                if (entry.Sound is null)
                {
                    continue;
                }

                var enclosure = Same(entry.Sound.AbsoluteUri);
                if (enclosure == sound)
                {
                    if (Choose(entry) is not null)
                    {
                        return entry;
                    }

                    heard = true;
                }
                else if (ItemUrl.Canonical(entry.Link) == page
                    && (!ofPage.TryGetValue(enclosure, out var known) || Choose(known) is null))
                {
                    ofPage[enclosure] = entry;
                }
            }
        }

        return !heard && ofPage.Count == 1 && SameName(ofPage.Values.Single().Title, HtmlText.CleanText(request.Title, int.MaxValue))
            ? ofPage.Values.Single()
            : null;
    }

    // A page's title is often the episode's with the show's name behind it.
    private static bool SameName(string entry, string sent) =>
        entry.Length > 0
        && (sent.Equals(entry, StringComparison.OrdinalIgnoreCase)
            || (entry.Length >= _nameLength && sent.StartsWith(entry, StringComparison.OrdinalIgnoreCase)));

    private static ParsedTranscript? Choose(ParsedEntry entry) =>
        entry.Transcripts?.FirstOrDefault(t => t.Type == "text/vtt")
        ?? entry.Transcripts?.FirstOrDefault(t => t.Type is "application/x-subrip" or "application/srt" or "text/srt");

    // Null for an address that is not to be requested and for anything but a whole success.
    private async Task<SafeResponse?> GetAsync(Uri url, string[] never, int maxBytes, long started, CancellationToken ct)
    {
        var left = _budget - time.GetElapsedTime(started);
        if (left <= TimeSpan.Zero || never.Contains(Same(url.AbsoluteUri)))
        {
            return null;
        }

        var response = await http.GetAsync(
            url,
            new SafeRequestOptions
            {
                Timeout = left,
                MaxBodyBytes = maxBytes,
                Follow = next => !never.Contains(Same(next.AbsoluteUri)),
            },
            ct);
        return response.IsSuccess ? response : null;
    }

    // One address whatever the scheme, the fragment and the tracking parameters.
    private static string Same(string? url) =>
        url is not null && Uri.TryCreate(url, UriKind.Absolute, out var uri) && ItemUrl.Canonical(uri) is { } canonical
            ? canonical[canonical.IndexOf(':', StringComparison.Ordinal)..]
            : "";
}
