using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.AspNetCore.Razor.TagHelpers;
using Microsoft.Extensions.DependencyInjection;
using Tokama.Shared.Web.Components.Icon;

namespace Tokama.Shared.Web.Components.Nav;

/// <summary>
/// <c>&lt;tk-nav area="Main" /&gt;</c>: the links features registered for that area.
/// <list type="bullet">
/// <item><c>Main</c>: <c>&lt;nav class="nav"&gt;</c> with the Main links, then the Settings link (the first link of
/// the Settings area; current when any Settings link is). The nav also renders when this is its only link.</item>
/// <item><c>Settings</c>: <c>&lt;nav class="subnav"&gt;</c>, the settings menu. A link with an <see cref="INavFlag"/> shows
/// the amber dot (<c>subnav__flag</c>) when the flag is raised; only a signed-in request asks. With an
/// <see cref="INavNotice"/> for the signed-in user it also shows a newer version beside the link to the notice's page.</item>
/// </list>
/// Renders nothing when there is nothing to show.
/// </summary>
[HtmlTargetElement("tk-nav", Attributes = "area", TagStructure = TagStructure.WithoutEndTag)]
public sealed class NavTagHelper(NavLinks links, IEnumerable<INavNotice> notices) : TagHelper
{
    public NavArea Area { get; set; }

    [ViewContext]
    [HtmlAttributeNotBound]
    public ViewContext ViewContext { get; set; } = null!;

    public override async Task ProcessAsync(TagHelperContext context, TagHelperOutput output)
    {
        ArgumentNullException.ThrowIfNull(output);

        var path = ViewContext.HttpContext.Request.Path.Value ?? "/";
        var shown = links.For(Area);
        var settings = Area == NavArea.Main ? links.For(NavArea.Settings) : [];
        if (shown.Count + settings.Count == 0)
        {
            output.SuppressOutput();
            return;
        }

        var (block, label) = Area == NavArea.Main ? ("nav", "Main") : ("subnav", "Settings");
        output.TagName = "nav";
        output.TagMode = TagMode.StartTagAndEndTag;
        output.Attributes.SetAttribute("class", block);
        output.Attributes.SetAttribute("aria-label", label);

        var services = ViewContext.HttpContext.RequestServices;
        var ct = ViewContext.HttpContext.RequestAborted;
        var signedIn = ViewContext.HttpContext.User.Identity?.IsAuthenticated == true;
        var notice = signedIn && Area == NavArea.Settings ? await NavNoticeTagHelper.FirstAsync(notices, ct) : null;
        if (Area == NavArea.Settings)
        {
            // The label of the nav already says it to a screen reader.
            var title = new TagBuilder("p");
            title.AddCssClass("subnav__label");
            title.Attributes["aria-hidden"] = "true";
            title.InnerHtml.Append(label);
            output.Content.AppendHtml(title);
        }

        foreach (var link in shown)
        {
            var raised = false;
            if (link.Flag is not null && signedIn)
            {
                var flag = (INavFlag)services.GetRequiredService(link.Flag);
                raised = await flag.IsRaisedAsync(ct);
            }

            var anchor = Anchor(link, path, block, raised: raised);
            if (notice is { IsNewer: true } && link.Href == notice.Href)
            {
                anchor.InnerHtml.AppendHtml(Span("chip chip--ok subnav__count", notice.Version));
            }

            output.Content.AppendHtml(anchor);
        }

        if (settings.Count > 0)
        {
            var current = settings.Any(l => NavLinks.IsCurrent(path, l.Href));
            var entry = new NavLink("Settings", settings[0].Href, 0, NavArea.Main, "settings");
            output.Content.AppendHtml(Anchor(entry, path, block, current: current));
        }
    }

    private static TagBuilder Span(string cssClass, string text)
    {
        var span = new TagBuilder("span");
        span.AddCssClass(cssClass);
        span.InnerHtml.Append(text);
        return span;
    }

    private static TagBuilder Anchor(NavLink link, string path, string block, bool? current = null, bool raised = false)
    {
        var anchor = new TagBuilder("a");
        anchor.AddCssClass($"{block}__link");
        anchor.Attributes["href"] = link.Href;
        if (current ?? NavLinks.IsCurrent(path, link.Href))
        {
            anchor.Attributes["aria-current"] = "page";
        }

        anchor.InnerHtml.AppendHtml(Icons.Svg(link.Icon!, $"{block}__icon"));
        var span = new TagBuilder("span");
        span.InnerHtml.Append(link.Label);
        anchor.InnerHtml.AppendHtml(span);
        if (raised)
        {
            var hidden = new TagBuilder("span");
            hidden.AddCssClass("u-visually-hidden");
            hidden.InnerHtml.Append("needs attention");
            var dot = new TagBuilder("span");
            dot.AddCssClass($"{block}__flag");
            dot.InnerHtml.AppendHtml(hidden);
            anchor.InnerHtml.AppendHtml(dot);
        }

        return anchor;
    }
}
