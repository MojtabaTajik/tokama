using System.Globalization;
using System.Text;
using System.Text.Json.Serialization;
using Tokama.Shared.Ai;

namespace Tokama.Features.Digests.Ranking;

/// <summary>
/// The text the model reads. The system prompt is <c>DigestPrompt.md</c>; the user message is built
/// here. All wording lives in this folder.
/// </summary>
internal static class DigestPrompt
{
    /// <summary>
    /// The longest prompt that is sent, by <see cref="PromptText.WireLength"/> of both messages. The caps count characters
    /// of text, and escaping makes one up to twelve: four such digests at once used up the service's memory. A full window
    /// of a script outside ASCII is about 1,600,000.
    /// </summary>
    public const int MaxWireChars = 2_000_000;

    private const string _resource = "Tokama.Features.Digests.Ranking.DigestPrompt.md";

    public static string System { get; } = ReadSystem();

    /// <summary>
    /// The user message. A prompt that would be too long first loses feedback: <see cref="RankingInput.WithLessFeedback"/>.
    /// </summary>
    public static string BuildUser(RankingInput input, string? previousAnswer, IReadOnlyList<string>? rejections)
    {
        var user = Compose(input, previousAnswer, rejections);
        while (PromptText.WireLength(System) + PromptText.WireLength(user) > MaxWireChars
            && input.WithLessFeedback() is { } less)
        {
            (input, user) = (less, Compose(less, previousAnswer, rejections));
        }

        return user;
    }

    private static string Compose(RankingInput input, string? previousAnswer, IReadOnlyList<string>? rejections)
    {
        var parts = new List<string>
        {
            "<today>" + Day(input.Today) + "</today>",
            PromptText.InterestsBlock(input.Interests),
            Block("recent_picks", PromptText.Json(input.RecentPicks.Select(p =>
                new RecentPickJson(Day(p.Date), p.Tab, p.Host.Length == 0 ? null : p.Host, p.Title, p.Summary)))),
        };
        if (input.NotInterested.Count > 0)
        {
            parts.Add(Block("not_interested", PromptText.Json(input.NotInterested.Select(p => new NotInterestedJson(p.Title, p.Reason, p.Summary)))));
        }

        if (input.Liked.Count > 0)
        {
            parts.Add(Block("liked", PromptText.Json(input.Liked.Select(a => new LikedJson(a.Title, a.Topic, a.Summary)))));
        }

        parts.Add(Block("items", PromptText.Json(input.Items.Select((item, i) => new ItemJson(
            RankingInput.PromptId(i),
            item.Title,
            item.Source,
            item.Published?.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
            item.Summary,
            item.Author)))));
        if (previousAnswer is not null)
        {
            parts.Add(Block("previous_picks", PromptText.Escape(previousAnswer)));
            parts.Add(Block("rejections", string.Join('\n', (rejections ?? []).Select(PromptText.Escape))));
        }

        return string.Join("\n\n", parts) + "\n";
    }

    private static string Block(string tag, string content) => $"<{tag}>\n{content}\n</{tag}>";

    private static string Day(DateOnly day) => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static string ReadSystem()
    {
        using var stream = typeof(DigestPrompt).Assembly.GetManifestResourceStream(_resource)
            ?? throw new InvalidOperationException($"The embedded resource {_resource} is missing.");
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd().Replace("\r\n", "\n", StringComparison.Ordinal);
    }

    private sealed record RecentPickJson(
        [property: JsonPropertyName("date")] string Date,
        [property: JsonPropertyName("tab")] string Tab,
        [property: JsonPropertyName("host"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Host,
        [property: JsonPropertyName("title")] string Title,
        [property: JsonPropertyName("summary"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Summary);

    private sealed record NotInterestedJson(
        [property: JsonPropertyName("title")] string Title,
        [property: JsonPropertyName("reason")] string Reason,
        [property: JsonPropertyName("summary"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Summary);

    private sealed record LikedJson(
        [property: JsonPropertyName("title")] string Title,
        [property: JsonPropertyName("topic"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Topic,
        [property: JsonPropertyName("summary"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Summary);

    private sealed record ItemJson(
        [property: JsonPropertyName("id")] string Id,
        [property: JsonPropertyName("title")] string Title,
        [property: JsonPropertyName("source")] string Source,
        [property: JsonPropertyName("published"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Published,
        [property: JsonPropertyName("summary")] string Summary,
        [property: JsonPropertyName("author"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Author);
}
