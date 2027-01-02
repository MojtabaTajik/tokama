namespace Tokama.Features.Notifications.Push;

/// <summary>
/// The name of a device's row, like "Chrome on macOS". The User-Agent only picks from these texts: none of its own
/// text reaches the database or a page. Not every browser tells what it is: Brave reads as Chrome, and an iPad as a Mac.
/// </summary>
internal static class PushDeviceNames
{
    // The order counts: most browsers also name Chrome or Safari.
    private static readonly (string Token, string Name)[] _browsers =
    [
        ("Edg/", "Microsoft Edge"), ("EdgA/", "Microsoft Edge"), ("EdgiOS/", "Microsoft Edge"),
        ("OPR/", "Opera"), ("OPT/", "Opera"),
        ("SamsungBrowser/", "Samsung Internet"),
        ("Firefox/", "Firefox"), ("FxiOS/", "Firefox"),
        ("Chrome/", "Chrome"), ("CriOS/", "Chrome"),
        ("Safari/", "Safari"),
    ];

    // Android and ChromeOS also say Linux; an iPhone also says Mac OS X.
    private static readonly (string Token, string Name)[] _systems =
    [
        ("iPhone", "iPhone"), ("iPad", "iPad"), ("Android", "Android"), ("CrOS", "ChromeOS"),
        ("Macintosh", "macOS"), ("Windows", "Windows"), ("Linux", "Linux"),
    ];

    /// <param name="standalone">Opened from the home screen: it is Tokama's own icon there, not a browser.</param>
    public static string Of(string userAgent, bool standalone)
    {
        var browser = standalone ? "Tokama" : Find(_browsers, userAgent);
        var system = Find(_systems, userAgent);
        return (browser, system) switch
        {
            (null, null) => "A browser",
            (null, _) => $"A browser on {system}",
            (_, null) => browser,
            _ => $"{browser} on {system}",
        };
    }

    private static string? Find((string Token, string Name)[] known, string userAgent) =>
        known.FirstOrDefault(k => userAgent.Contains(k.Token, StringComparison.Ordinal)).Name;
}
