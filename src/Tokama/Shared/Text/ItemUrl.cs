using System.Text;
namespace Tokama.Shared.Text;

internal static class ItemUrl
{
    private static readonly string[] _trackingNames = ["fbclid", "gclid", "mc_cid", "mc_eid", "ref"];

    /// <summary>
    /// The form that two links to one page share: lowercase scheme and host, no default port, no fragment, no tracking
    /// parameters (<c>utm_*</c>, <c>fbclid</c>, <c>gclid</c>, <c>mc_cid</c>, <c>mc_eid</c>, <c>ref</c>), and no trailing
    /// slash on a path longer than <c>/</c>. The remaining query stays in order and as written. Null for a link that is
    /// not http or https, or has user info.
    /// </summary>
    public static string? Canonical(Uri? link)
    {
        if (link is not { IsAbsoluteUri: true, Scheme: "http" or "https", UserInfo.Length: 0 })
        {
            return null;
        }

        var feedForm = CanonicalUrl.ForFeed(link);
        var question = feedForm.IndexOf('?', StringComparison.Ordinal);
        var left = question < 0 ? feedForm : feedForm[..question];
        var authorityEnd = left.IndexOf('/', left.IndexOf("://", StringComparison.Ordinal) + 3);
        var origin = left[..authorityEnd];
        var path = left[authorityEnd..];
        while (path.Length > 1 && path[^1] == '/')
        {
            path = path[..^1];
        }

        var kept = new StringBuilder();
        if (question >= 0)
        {
            foreach (var piece in feedForm[(question + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                if (!IsTracking(piece))
                {
                    kept.Append(kept.Length == 0 ? '?' : '&').Append(piece);
                }
            }
        }

        return origin + path + kept;
    }

    /// <summary>The same for an address as a feed wrote it; null when it can't be written back as a URL.</summary>
    public static string? CanonicalOf(string? link) =>
        CanonicalUrl.TryCreate(link, UriKind.Absolute, out var uri) && CanonicalUrl.CanWriteBack(uri) ? Canonical(uri) : null;

    private static bool IsTracking(string piece)
    {
        var equals = piece.IndexOf('=', StringComparison.Ordinal);
        var name = Uri.UnescapeDataString(equals < 0 ? piece : piece[..equals]);
        return name.StartsWith("utm_", StringComparison.OrdinalIgnoreCase) ||
               _trackingNames.Contains(name, StringComparer.OrdinalIgnoreCase);
    }
}
