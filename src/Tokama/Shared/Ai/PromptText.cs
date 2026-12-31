using System.Text.Encodings.Web;
using System.Text.Json;

namespace Tokama.Shared.Ai;

/// <summary>How untrusted text goes into a user message: no value can open or close a block.</summary>
internal static class PromptText
{
    // The relaxed encoder is what keeps the text readable (letters outside ASCII stay as they are), so the model can
    // copy quotes from it. "Unsafe" means unsafe inside HTML, and this text goes into a prompt, never into HTML. The one
    // character that can open or close a block is '<', and it is replaced after serialization, so no field can miss it.
    private static readonly JsonSerializerOptions _json = new()
    {
        WriteIndented = true,
        IndentSize = 1,
        NewLine = "\n",
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static string Json<T>(T value) => Escape(JsonSerializer.Serialize(value, _json));

    /// <summary>
    /// The longest start of <paramref name="text"/> whose <see cref="Json{T}"/> form has at most
    /// <paramref name="limit"/> characters, never ending in half a surrogate pair. Escaping makes one character up to
    /// twelve, so a cap on the text alone does not cap what is sent. <paramref name="wireLimit"/> caps the
    /// <see cref="WireLength"/> of that form too.
    /// </summary>
    public static string CutToJsonLength(string text, int limit, int wireLimit = int.MaxValue)
    {
        bool Fits(string start) => Json(start) is var json && json.Length <= limit && WireLength(json) <= wireLimit;
        if (Fits(text))
        {
            return text;
        }

        var (fits, tooLong) = (0, Math.Min(text.Length, limit));
        while (tooLong - fits > 1)
        {
            var middle = (fits + tooLong) / 2;
            (fits, tooLong) = Fits(text[..middle]) ? (middle, tooLong) : (fits, middle);
        }

        return text[..(fits > 0 && char.IsHighSurrogate(text[fits - 1]) ? fits - 1 : fits)];
    }

    /// <summary>
    /// The length of <paramref name="text"/> as a JSON string with every character outside printable ASCII escaped: what
    /// a request body costs in memory. An upper estimate of what a provider's client writes, on purpose.
    /// </summary>
    public static int WireLength(string text)
    {
        var length = 0;
        foreach (var c in text)
        {
            length += c is '"' or '\\' ? 2 : c is >= ' ' and <= '~' ? 1 : 6;
        }

        return length;
    }

    /// <summary>
    /// The reader's list as a block, whole. It is the reader's own text, so it stays as written; only what would close
    /// the block is changed.
    /// </summary>
    public static string InterestsBlock(string interests) =>
        $"<interests>\n{interests.Replace("</interests>", "<\\/interests>", StringComparison.Ordinal)}\n</interests>";

    public static string Escape(string text) => text.Replace("<", "\\u003c", StringComparison.Ordinal);
}
