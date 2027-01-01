using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.RazorPages;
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

    /// <summary>
    /// Holds what came with the press, if the answer shows a page again: a redirect or the page itself. A refused request
    /// leaves nothing behind. The digest's form is held over a redirect only: a page that answers a press itself shows
    /// that form, and what was held for it would turn up one visit later.
    /// </summary>
    public static void Hold(PageHandlerExecutedContext context, ITempDataDictionary tempData)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(tempData);
        var request = context.HttpContext.Request;
        if (context.Result is not (PageResult or LocalRedirectResult) || !request.HasFormContentType)
        {
            return;
        }

        Keep(Book);
        if (context.Result is LocalRedirectResult)
        {
            Keep(Digest);
        }

        void Keep(string name)
        {
            if (request.Form[name] is [{ Length: > 0 and <= _maxLength } typed])
            {
                tempData[name] = typed;
            }
        }
    }

    /// <summary>The held form's fields, once. Null when nothing was held.</summary>
    public static IReadOnlyDictionary<string, StringValues>? Take(ITempDataDictionary tempData, string name)
    {
        ArgumentNullException.ThrowIfNull(tempData);
        return tempData[name] is string typed ? QueryHelpers.ParseQuery(typed) : null;
    }
}
