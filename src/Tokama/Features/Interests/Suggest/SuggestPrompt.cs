using System.Globalization;
using System.Text;
using System.Text.Json.Serialization;
using Tokama.Shared.Ai;
using Tokama.Shared.Data.Entities;
using Tokama.Shared.Interests;

namespace Tokama.Features.Interests.Suggest;

/// <summary>
/// What the model reads for suggestions. The system prompt is <c>SuggestPrompt.md</c>. The user message holds the saved
/// list and the quiz's articles with what Tokama did and what the reader said: no address, no feedback, no history.
/// Unlike a try, it holds the reader's answers, which is what it is for.
/// </summary>
internal static class SuggestPrompt
{
    private const string _resource = "Tokama.Features.Interests.Suggest.SuggestPrompt.md";

    public static string System { get; } = ReadSystem();

    /// <param name="list">The saved list.</param>
    /// <param name="quiz">The quiz's articles, with the text that is sent.</param>
    /// <param name="rows">What Tokama did and the reader said, by the article's place.</param>
    public static string BuildUser(string list, IReadOnlyList<QuizArticle> quiz, IReadOnlyList<SuggestArticle> rows)
    {
        var topics = InterestsParser.Parse(list).Topics.Select(t => TopicTuning.Key(t.Name)).ToHashSet(StringComparer.Ordinal);
        var articles = quiz.Join(rows, a => a.Position, r => r.Position, (a, r) => new Article(
            a.Position.ToString(CultureInfo.InvariantCulture),
            a.Title,
            a.Source,
            a.PublishedAt.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            a.Author,
            a.Excerpt,
            r.Topic is { } topic && topics.Contains(TopicTuning.Key(topic)) ? topic : null,
            r.Picked ? "picked" : "left_out",
            r.Wanted ? "wanted" : "not_wanted"));
        return $"<interests>\n{PromptText.Json(list)}\n</interests>\n\n<articles>\n{PromptText.Json(articles.ToList())}\n</articles>\n";
    }

    private static string ReadSystem()
    {
        using var stream = typeof(SuggestPrompt).Assembly.GetManifestResourceStream(_resource)
            ?? throw new InvalidOperationException($"The embedded resource {_resource} is missing.");
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd().Replace("\r\n", "\n", StringComparison.Ordinal);
    }

    private sealed record Article(
        [property: JsonPropertyName("id")] string Id,
        [property: JsonPropertyName("title")] string Title,
        [property: JsonPropertyName("source")] string Source,
        [property: JsonPropertyName("date")] string Date,
        [property: JsonPropertyName("author"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Author,
        [property: JsonPropertyName("text")] string Text,
        [property: JsonPropertyName("picked_under"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? PickedUnder,
        [property: JsonPropertyName("tokama")] string Tokama,
        [property: JsonPropertyName("reader")] string Reader);
}
