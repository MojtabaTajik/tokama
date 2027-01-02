namespace Tokama.Shared.Versioning;

/// <summary>
/// Where Tokama's source and releases are. The only place in src/ that names it, and not a setting: nobody who runs
/// Tokama should change it. Installed copies keep asking this address, so it must be final before 1.0.0.
/// </summary>
public static class SourceRepo
{
    public const string Path = "MojtabaTajik/tokama";

    public const string Url = "https://github.com/" + Path;

    /// <summary>How many releases the check asks for, in its one request.</summary>
    public const int ReleasesAsked = 20;

    public const string ReleasesUrl = Url + "/releases";

    public const string IssuesUrl = Url + "/issues";

    public static string ReleasesApiUrl { get; } = $"https://api.github.com/repos/{Path}/releases?per_page={ReleasesAsked}";

    public static string ReleaseUrl(AppVersion version) => $"{Url}/releases/tag/v{version}";

    public static string ExtensionZipUrl(AppVersion version) => $"{Url}/releases/download/v{version}/save-to-tokama.zip";
}
