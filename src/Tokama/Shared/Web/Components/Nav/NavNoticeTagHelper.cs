using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.AspNetCore.Razor.TagHelpers;
using Tokama.Shared.Web.Components.Icon;

namespace Tokama.Shared.Web.Components.Nav;

/// <summary>
/// <c>&lt;tk-nav-notice /&gt;</c>: the running version in the bar on top, or a button for a newer one. Renders nothing
/// without a notice.
/// </summary>
[HtmlTargetElement("tk-nav-notice", TagStructure = TagStructure.WithoutEndTag)]
public sealed class NavNoticeTagHelper(IEnumerable<INavNotice> notices) : TagHelper
{
    [ViewContext]
    [HtmlAttributeNotBound]
    public ViewContext ViewContext { get; set; } = null!;

    public override async Task ProcessAsync(TagHelperContext context, TagHelperOutput output)
    {
        ArgumentNullException.ThrowIfNull(output);

        var http = ViewContext.HttpContext;
        if (http.User.Identity?.IsAuthenticated != true || await FirstAsync(notices, http.RequestAborted) is not { } notice)
        {
            output.SuppressOutput();
            return;
        }

        output.TagName = null;
        output.Content.AppendHtml(notice.IsNewer ? Button(notice) : Version(notice));
    }

    internal static async Task<NavNotice?> FirstAsync(IEnumerable<INavNotice> notices, CancellationToken ct)
    {
        foreach (var source in notices)
        {
            if (await source.CurrentAsync(ct) is { } notice)
            {
                return notice;
            }
        }

        return null;
    }

    private static TagBuilder Version(NavNotice notice)
    {
        var link = new TagBuilder("a");
        link.AddCssClass("nav__version");
        link.Attributes["href"] = notice.Href;
        link.Attributes["aria-label"] = $"Tokama {notice.Version}, about";
        link.InnerHtml.Append(notice.Version);
        return link;
    }

    private static TagBuilder Button(NavNotice notice)
    {
        var button = new TagBuilder("a");
        button.AddCssClass("chip chip--ok nav__update");
        button.Attributes["href"] = notice.Href;
        button.InnerHtml.AppendHtml(Icons.Svg("arrow-up", "icon--sm")).Append($"Update to {notice.Version}");
        return button;
    }
}
