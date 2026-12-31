namespace Tokama.Shared.Web;

/// <summary>
/// View-data keys a page sets to pick the shell: <c>ViewData[ShellFlags.Moment] = true;</c>.
/// </summary>
public static class ShellFlags
{
    /// <summary>A moment page (sign-in, first run, empty states, errors): what it says stands in the middle of the window.
    /// Independent of who is signed in.</summary>
    public const string Moment = "Shell.Moment";
}
