using System.Text.Json;
using System.Text.Json.Serialization;

namespace Tokama.Features.Books.Epub;

/// <summary>The cover photos and their list, which ship in the assembly, and the reader of its other book files.</summary>
public static class BookFiles
{
    private const string _prefix = "Tokama.Features.Books.";

    private static readonly JsonSerializerOptions _json = new(JsonSerializerDefaults.Web);

    /// <summary>Every photo the app ships. A retired one is not offered, and the books that have it keep it.</summary>
    public static IReadOnlyList<CoverPhoto> Covers { get; } =
        JsonSerializer.Deserialize<List<CoverPhoto>>(Read("Covers.covers.json"), _json)!;

    /// <summary>Null for a book without a photo.</summary>
    public static EpubCover? Cover(string? name) => Cover(Covers, name);

    /// <summary>A retired photo is found too: the books that have it keep it.</summary>
    internal static EpubCover? Cover(IReadOnlyList<CoverPhoto> covers, string? name) =>
        covers.FirstOrDefault(c => c.Name == name) is { } photo ? new EpubCover(Read($"Covers.{photo.Name}"), photo.Credit) : null;

    internal static byte[] Read(string file)
    {
        using var stream = typeof(BookFiles).Assembly.GetManifestResourceStream(_prefix + file)
            ?? throw new InvalidOperationException($"The embedded resource {file} is missing.");
        using var bytes = new MemoryStream();
        stream.CopyTo(bytes);
        return bytes.ToArray();
    }
}

/// <param name="Name">The file's name in <c>Covers/</c>, as <c>books.cover</c> stores it.</param>
/// <param name="Offered">Whether a new book can get it.</param>
/// <param name="Credit">The line its licence asks for, if any.</param>
public sealed record CoverPhoto([property: JsonPropertyName("file")] string Name, bool Offered, string? Credit = null);

/// <summary>Which photo a new book gets.</summary>
public static class CoverPick
{
    /// <param name="used">The photos of the reader's books.</param>
    /// <param name="newest">The photo of the reader's newest book.</param>
    /// <param name="random">A number from 0 up to, and not, the one it is given.</param>
    /// <returns>One that no book of the reader has; when all are used, any but the newest. Null when none is offered.</returns>
    public static string? Choose(IReadOnlyCollection<string> offered, IReadOnlyCollection<string?> used, string? newest, Func<int, int> random)
    {
        ArgumentNullException.ThrowIfNull(random);
        var free = offered.Where(name => !used.Contains(name)).ToList();
        if (free.Count == 0)
        {
            free = [.. offered.Where(name => name != newest)];
        }

        if (free.Count == 0)
        {
            free = [.. offered];
        }

        return free.Count == 0 ? null : free[random(free.Count)];
    }
}
