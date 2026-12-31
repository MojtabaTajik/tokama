using Microsoft.AspNetCore.Mvc;

namespace Tokama.Features.Tags.Components;

/// <summary>Whether this is the first run, all starter tags and the chosen ones.</summary>
/// <param name="Unseen">By tag key: the new feeds its page has not shown yet.</param>
public sealed record TagsTopModel(
    bool FirstRun, IReadOnlyList<CatalogTag> Tags, IReadOnlyList<CatalogTag> Chosen,
    IReadOnlyDictionary<string, int> Unseen, bool SuggestTopics);

/// <summary>Tags on <c>/feeds</c>: the picker on the first run, a small card after that.</summary>
public sealed class TagsTopViewComponent(TagCatalog catalog, TagStore store) : ViewComponent
{
    /// <summary>The TempData flag a save that added a tag leaves, for one look at the card.</summary>
    public const string AddedFlag = "Tags.Added";

    public async Task<IViewComponentResult> InvokeAsync()
    {
        var ct = HttpContext.RequestAborted;
        if (catalog.Tags.Count == 0)
        {
            return Content(string.Empty);
        }

        // With a chosen tag the picker would show it unticked, and ticking it again would add nothing: show the card.
        var chosen = await store.ChosenTagsAsync(ct);
        var hasFeeds = await store.HasFeedsAsync(ct);
        return View(
            "/Features/Tags/Components/TagsTop.cshtml",
            new TagsTopModel(
                chosen.Count == 0 && !hasFeeds, catalog.Tags, chosen,
                await store.UnseenAsync(chosen, ct), ViewContext.TempData[AddedFlag] is true));
    }
}
