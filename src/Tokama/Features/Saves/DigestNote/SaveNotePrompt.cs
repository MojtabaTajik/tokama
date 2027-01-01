using System.Text;
using Tokama.Shared.Ai;
using Tokama.Shared.Data.Entities;

namespace Tokama.Features.Saves.DigestNote;

/// <summary>
/// What the model reads about one saved page. The system prompt is <c>SaveNotePrompt.md</c>. The user message holds the
/// reader's interests, when they have saved a list, and the page's kind, title and text: no address and no ids.
/// </summary>
internal static class SaveNotePrompt
{
    private const string _resource = "Tokama.Features.Saves.DigestNote.SaveNotePrompt.md";

    /// <summary>
    /// The most the text takes in the message, escapes included: twice a page's own cap. Ordinary text stays under
    /// it, also an episode's longer one. A page of emoji or of <c>&lt;</c> is cut, so that it cannot make a call many times as dear.
    /// </summary>
    public const int MaxTextJsonChars = 200_000;

    public static string System { get; } = ReadSystem();

    public static string BuildUser(string? interests, SaveKind kind, string title, string text) =>
        (string.IsNullOrWhiteSpace(interests) ? "" : PromptText.InterestsBlock(interests) + "\n\n")
        + $"<kind>\n{Name(kind)}\n</kind>\n\n"
        + $"<title>\n{PromptText.Json(title)}\n</title>\n\n"
        + $"<text>\n{PromptText.Json(PromptText.CutToJsonLength(text, MaxTextJsonChars))}\n</text>\n";

    private static string Name(SaveKind kind) => kind switch
    {
        SaveKind.Video => "video",
        SaveKind.Episode => "episode",
        _ => "page",
    };

    private static string ReadSystem()
    {
        using var stream = typeof(SaveNotePrompt).Assembly.GetManifestResourceStream(_resource)
            ?? throw new InvalidOperationException($"The embedded resource {_resource} is missing.");
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd().Replace("\r\n", "\n", StringComparison.Ordinal);
    }
}
