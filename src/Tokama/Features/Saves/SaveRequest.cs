namespace Tokama.Features.Saves;

/// <summary>The body of <c>POST /api/saves</c>. A page sends <c>Text</c>, a video sends <c>Segments</c>.</summary>
internal sealed record SaveRequest(
    string? Url = null, string? Title = null, string? Kind = null, string? Text = null, IReadOnlyList<SaveSegment?>? Segments = null);

/// <param name="T">Whole seconds from the start of the video or the episode.</param>
internal sealed record SaveSegment(int? T = null, string? Text = null);

/// <summary>The body of <c>POST /api/saves/episodes</c>. Without <c>Segments</c>, Tokama looks for a ready transcript.</summary>
/// <param name="Url">The page's address.</param>
/// <param name="Sound">The sound's address. It names the episode and is never requested.</param>
/// <param name="Duration">Whole seconds.</param>
/// <param name="Feeds">Up to 3 feed addresses that the page links.</param>
internal sealed record EpisodeRequest(
    string? Url = null, string? Sound = null, string? Title = null, int? Duration = null,
    IReadOnlyList<string?>? Feeds = null, IReadOnlyList<SaveSegment?>? Segments = null);
