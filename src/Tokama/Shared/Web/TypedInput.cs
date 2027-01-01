using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Primitives;

namespace Tokama.Shared.Web;

/// <summary>
/// What was typed, and not saved, in a form of the schedule page while another form of it was pressed.
/// <c>keep-typed.js</c> sends it with the press as one field for each form, a URL-encoded string. The page that takes
/// the press holds it in TempData for the next render, and only the form's owner reads what is in it. It is never saved.
/// </summary>
public static class TypedInput
{
    public const string Digest = "kept-digest";
    public const string Book = "kept-book";

    // Far above what either form sends, and small enough for the TempData cookie.
    private const int _maxLength = 500;

    public static void Hold(ITempDataDictionary tempData, string name, string? typed)
    {
        ArgumentNullException.ThrowIfNull(tempData);
        if (typed is { Length: > 0 and <= _maxLength })
        {
            tempData[name] = typed;
        }
    }

    /// <summary>The held form's fields, once. Null when nothing was held.</summary>
    public static IReadOnlyDictionary<string, StringValues>? Take(ITempDataDictionary tempData, string name)
    {
        ArgumentNullException.ThrowIfNull(tempData);
        return tempData[name] is string typed ? QueryHelpers.ParseQuery(typed) : null;
    }
}
