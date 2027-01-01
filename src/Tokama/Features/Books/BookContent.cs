using System.Text.Json;
using System.Text.Json.Serialization;

namespace Tokama.Features.Books;

/// <summary>
/// What <c>books.content</c> holds: the writer stores it, the e-book and the list read it. Numbers point at
/// <c>book_sources.number</c>. While a book is being written it holds the chapter titles only.
/// </summary>
/// <param name="LeftOut">The pieces of the chapters that were left out; null when none was.</param>
public sealed record BookContent(IReadOnlyList<BookChapter> Chapters, int? LeftOut = null)
{
    private static readonly JsonSerializerOptions _json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
    };

    /// <summary>The minutes of the chapters together, so that the list adds up.</summary>
    [JsonIgnore]
    public int Minutes => Chapters.Sum(c => c.Minutes);

    public string ToJson() => JsonSerializer.Serialize(this, _json);

    public static BookContent Parse(string json) =>
        JsonSerializer.Deserialize<BookContent>(json, _json) ?? throw new JsonException("books.content is null.");
}

/// <param name="Words">Of its texts and quotes.</param>
/// <param name="Full">"Worth reading in full".</param>
/// <param name="Checked">
/// Whether the fact check gave a usable answer. Null for a book written before the check.
/// </param>
public sealed record BookChapter(
    string Title, int Words, IReadOnlyList<BookBlock> Blocks, IReadOnlyList<BookFurther> Full, bool? Checked = null)
{
    private const int _wordsPerMinute = 220;

    [JsonIgnore]
    public int Minutes => Math.Max(1, (Words + _wordsPerMinute - 1) / _wordsPerMinute);
}

/// <summary>A paragraph (<see cref="Text"/> and <see cref="Sources"/>) or a quote (<see cref="Quote"/> and <see cref="Source"/>).</summary>
/// <param name="Seconds">Only for a quote from a video or an episode: where it starts.</param>
/// <param name="Transcript">True for a quote from an episode's transcript.</param>
public sealed record BookBlock(
    string? Text = null, IReadOnlyList<int>? Sources = null, string? Quote = null, int? Source = null, int? Seconds = null,
    bool? Transcript = null);

public sealed record BookFurther(int Source, string Why);
