using System.Text.Json;

namespace Tokama.Tests.Features.Digests;

/// <summary>The interests, item texts and model answers the digest tests share.</summary>
internal static class DigestAnswers
{
    public const string InterestsText =
        "## AI\n- [high] LLM evaluations: how models are measured\n"
        + "## Security\n- [high] Exploited vulnerabilities that affect Kubernetes\n"
        + "Production stack: Kubernetes, PostgreSQL.\n";

    public const string Topic = "LLM evaluations";

    /// <summary>A quote that every text of <see cref="Text"/> holds.</summary>
    public const string Quote = "measured the models on a new benchmark";

    public const string Unsupported = "this sentence is in no item at all";

    /// <summary>Over the validator's floor of 80 characters, and distinct per <paramref name="marker"/>.</summary>
    public static string Text(string marker) =>
        $"The {marker} team measured the models on a new benchmark and published the scores of every run. "
        + "The method and the data are open so that anyone can repeat it.";

    public static Dictionary<string, object> Pick(string id, string quote = Quote, string rule = Topic) => new()
    {
        ["id"] = id,
        ["rule"] = rule,
        ["evidence"] = new[] { quote },
        ["summary"] = $"Summary of item {id}.",
        ["why"] = $"Why item {id} matters.",
    };

    /// <summary><see cref="Json"/> with one story for each group of prompt ids.</summary>
    public static string WithStories(string[][] groups, params Dictionary<string, object>[] picks) => JsonSerializer.Serialize(
        new Dictionary<string, object>
        {
            ["stories"] = groups.Select(ids => new Dictionary<string, object> { ["event"] = "One thing happened", ["ids"] = ids }),
            ["headline"] = "The headline",
            ["picks"] = picks,
        });

    public static string Json(params Dictionary<string, object>[] picks) =>
        JsonSerializer.Serialize(new Dictionary<string, object> { ["headline"] = "The headline", ["picks"] = picks });
}
