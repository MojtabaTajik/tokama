using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Tokama.Features.Interests.Components.TuneTopic;
using Tokama.Features.Interests.PickQuiz;
using Tokama.Features.Interests.Suggest;
using Tokama.Shared.Ai;
using Tokama.Shared.Data;
using Tokama.Shared.Data.Entities;
using Tokama.Shared.Interests;
using Tokama.Shared.Web;

namespace Tokama.Features.Interests;

/// <summary>A tab that was just taken out of the form, and how many topics it had.</summary>
public sealed record GoneTab(string Label, int Topics);

/// <summary>A followed tag whose starter topics the list does not have yet.</summary>
public sealed record OfferedTopics(string Key, string Label);

/// <summary>
/// The page shows a list as a form or as text, and stores only the text. The bound inputs are <see cref="InterestsPost"/>,
/// the <c>key</c> of a tag to add and the numbers of a tab and a topic, counted from 1. TempData holds one flag, never the
/// user's text.
/// </summary>
// The longest list a save takes is under 200 KB as a form post, also in a script that is three bytes per character.
[RequestSizeLimit(512 * 1024)]
public sealed class IndexModel(
    TokamaDbContext db, TimeProvider clock, IEnumerable<IStarterTopics> starters, TryStore tries,
    IEnumerable<ITrialRanking> rankings, SuggestStore suggestions) : PageModel
{
    private const string _savedFlag = "Interests.Saved";
    private const string _stillStarter =
        "This is still the starter list. Change at least one topic to what you care about, then save.";

    // A press that confirms a question and comes sooner than this is the second click of the double click that brought
    // the question: nobody reads it that fast.
    private static readonly TimeSpan _confirmAfter = TimeSpan.FromSeconds(1.5);

    private SavedList? _list;
    private TryStart? _refused;
    private TryStart? _notSuggested;

    /// <summary>The box above the form; null when the page is not drawn.</summary>
    internal TryBox? Box { get; private set; }

    /// <summary>The press was "Try it", so a refused list is not tried rather than not saved.</summary>
    public bool Tried { get; private set; }

    /// <summary>The press was "Suggest changes".</summary>
    public bool Suggesting { get; private set; }

    [BindProperty]
    public InterestsPost Post { get; set; } = new();

    /// <summary>The form, or null in the text view.</summary>
    public InterestsDocument? Document { get; private set; }

    /// <summary>The text view's text.</summary>
    public string Text { get; private set; } = "";

    /// <summary>The version the page was drawn from, for the next save.</summary>
    public long Base { get; private set; }

    /// <summary>The form's field errors, by element id.</summary>
    public IReadOnlyDictionary<string, string> Errors { get; private set; } = new Dictionary<string, string>();

    /// <summary>Problems that no field carries.</summary>
    public IReadOnlyList<string> Problems { get; private set; } = [];

    public string ProblemsTitle => InterestsInput.ProblemsTitle(Problems.Count);

    /// <summary>A save was refused, so the problem notice is the page's result.</summary>
    public bool Refused => Errors.Count > 0 || Problems.Count > 0;

    /// <summary>Reading back what the form wrote did not give the form again. Nothing was stored.</summary>
    public bool NotWritable { get; private set; }

    /// <summary>"Use the form" on a list the form has no place for.</summary>
    public bool CantShow { get; private set; }

    /// <summary>Another save came in between: nothing was stored.</summary>
    public bool Conflict { get; private set; }

    /// <summary>"Restore previous" would drop changes, so the page asks first.</summary>
    public bool AskRestore { get; private set; }

    /// <summary>The page holds the previous version, which is not saved yet.</summary>
    public bool Restored { get; private set; }

    public string? SavedMessage { get; private set; }

    /// <summary>The tag whose topics were just put into the list.</summary>
    public string? Added { get; private set; }

    /// <summary>The tab that "Remove tab" just took out.</summary>
    public GoneTab? Removed { get; private set; }

    /// <summary>The id of the new field that gets the focus.</summary>
    public string? Focus { get; private set; }

    /// <summary>No list is saved yet: the starter list is shown.</summary>
    public bool NeverSaved { get; private set; }

    /// <summary>The starter list shown was made from the followed tags.</summary>
    public bool FromTags { get; private set; }

    /// <summary>The text view's help card starts open while nothing was ever saved.</summary>
    public bool HelpOpen { get; private set; }

    public bool CanRestore { get; private set; }

    /// <summary>The page holds something else than a fresh visit would show.</summary>
    public bool Unsaved { get; private set; }

    public IReadOnlyList<OfferedTopics> Offered { get; private set; } = [];

    /// <summary>The time a page that asks was drawn, for its hidden field.</summary>
    public long? Asked => Conflict || AskRestore ? Drawn : null;

    /// <summary>The time this page is drawn, for the form's hidden field.</summary>
    public long Drawn => PageTime.Drawn(clock);

    private bool FromForm => Post.View == "form";

    /// <summary>Every handler that draws the page gets the same box, from what it drew.</summary>
    public override async Task OnPageHandlerExecutionAsync(
        PageHandlerExecutingContext context, PageHandlerExecutionDelegate next)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(next);

        var done = await next();
        if (done.Result is not PageResult || _list is not { } list)
        {
            return;
        }

        var form = Document is null ? InterestsInput.CheckStorable(Text).Text : list.TextOf(Document);
        var hasResult = Refused || NotWritable || Conflict || AskRestore || Restored || Added is not null
            || Removed is not null || SavedMessage is not null || Focus is not null;
        Box = await TryBox.LoadAsync(
            db, tries, suggestions, rankings.SingleOrDefault(), clock.GetUtcNow(),
            new TryPage(form, list.Versions.Count > 0 ? list.Versions[0].Text : null, _refused, hasResult)
            {
                SavedAt = list.Versions.Count > 0 ? list.Versions[0].SavedAt : default,
                Document = Document ?? (InterestsLayout.TryRead(Text, out var typed) ? typed : null),
                NotSuggested = _notSuggested,
            },
            context.HttpContext.RequestAborted) with
        { SaidSaved = SavedMessage is not null };
    }

    public async Task<IActionResult> OnGetAsync(CancellationToken ct)
    {
        if (await TryStore.UnderWayAsync(db, ct))
        {
            return LocalRedirect("/interests/try");
        }

        var list = await LoadAsync(ct);
        // Read before anything else is asked, so that the flag never waits for a later visit.
        var justSaved = TempData[_savedFlag] is true;
        var open = await OpenTryAsync(list, ct);
        // An open try brings its list back into the form, not saved.
        if (open is not null)
        {
            Draw(list, open.Text, open.BaseId);
        }
        else if (await AskedFromAsync(list, ct) is { } asked)
        {
            // So does a request for suggested changes: the form comes back as it was at the press.
            Draw(list, asked.FormText, asked.BaseId);
        }
        else
        {
            Draw(list, list.Stored, list.CurrentId);
        }

        // With another list in the form, "Saved" would be read as said of that one.
        if (justSaved && open is null && list.Versions.Count > 0)
        {
            SavedMessage = SavedSummary.Text(InterestsParser.Parse(list.Versions[0].Text), Document is not null);
        }

        return Page();
    }

    public async Task<IActionResult> OnPostAsync(CancellationToken ct)
    {
        var list = await LoadAsync(ct);
        if (Checked(list) is not { } text)
        {
            return Page();
        }

        // Save on the page that says the list changed: too soon, and the question is asked again. That page has no
        // "discard", which only the Restore question draws.
        long? current = !Post.Discard && PageTime.Waited(clock, Post.Asked, _confirmAfter) == false
            ? Post.Base
            : await InterestVersions.SaveAsync(db, Post.Base, text, clock.GetUtcNow(), ct);
        if (current is { } theirs)
        {
            // Saving once more replaces the other version on purpose, and it stays behind "Restore previous".
            var newer = await LoadAsync(ct);
            ShowPosted(newer, text, theirs);
            Conflict = true;
            CanRestore = false;
            return Page();
        }

        await tries.CloseAsync(long.MaxValue, ct);
        await suggestions.CloseAsync(ct);
        TempData[_savedFlag] = true;
        return LocalRedirect("/interests");
    }

    /// <summary>"Try it": what the form holds, checked as a save checks it, is run and not saved.</summary>
    public async Task<IActionResult> OnPostTryAsync(CancellationToken ct)
    {
        Tried = true;
        var list = await LoadAsync(ct);
        if (Checked(list) is not { } text)
        {
            return Page();
        }

        var start = rankings.Any()
            ? await tries.StartAsync(Post.Base, text, ct)
            : new TryStart(TryStartKind.Unavailable);
        if (start.Kind is TryStartKind.Started or TryStartKind.UnderWay)
        {
            return LocalRedirect("/interests/try");
        }

        if (start.Kind == TryStartKind.Shown)
        {
            return LocalRedirect("/interests");
        }

        ShowPosted(list, text, Post.Base);
        _refused = start;
        return Page();
    }

    /// <summary>
    /// "Suggest changes": what the form holds is checked and kept, and the model is asked about the saved list.
    /// </summary>
    public async Task<IActionResult> OnPostSuggestAsync(CancellationToken ct)
    {
        Suggesting = true;
        var list = await LoadAsync(ct);
        if (Checked(list) is not { } text)
        {
            return Page();
        }

        // Before the call: an answer to such a text could not be accepted.
        var start = !rankings.Any() ? new TryStart(TryStartKind.Unavailable)
            : !InterestsLayout.TryRead(text, out _) ? new TryStart(TryStartKind.NotInForm)
            : await suggestions.StartAsync(Post.Base, text, ct);
        if (start.Kind is TryStartKind.Started or TryStartKind.UnderWay)
        {
            return LocalRedirect("/interests/try");
        }

        // Also for a stored answer: the page stays as it was posted, and the box shows it.
        ShowPosted(list, text, Post.Base);
        _notSuggested = start;
        return Page();
    }

    /// <summary>
    /// "Accept": one stored change goes into the posted form. Nothing is saved, and only the run's id and the change's
    /// place are taken from the post, never words.
    /// </summary>
    public async Task<IActionResult> OnPostAcceptAsync(long run, int change, CancellationToken ct)
    {
        var list = await LoadAsync(ct);
        var posted = Posted(list);
        var document = FromForm ? Post.Document() : InterestsLayout.TryRead(posted, out var read) ? read : null;
        if (document is not null && await ShownAsync(list, run, ct) is { } shown
            && change >= 0 && change < shown.Changes.Count && !shown.Changes[change].Skipped
            && ListChange.Apply(document, shown.Changes[change]) is { } changed)
        {
            if (FromForm)
            {
                ShowForm(list, changed, Post.Base);
            }
            else
            {
                ShowText(list, InterestsLayout.Write(changed), Post.Base);
            }
        }
        else
        {
            ShowPosted(list, posted, Post.Base);
        }

        return Page();
    }

    /// <summary>"Skip": the change is not shown again.</summary>
    public async Task<IActionResult> OnPostSkipAsync(long run, int change, CancellationToken ct)
    {
        var list = await LoadAsync(ct);
        // The next change moves under the pointer, so the second click of a double click would skip it too.
        if (PageTime.Waited(clock, Post.Drawn, PageTime.DoubleTap) == true && await ShownAsync(list, run, ct) is not null)
        {
            await suggestions.SkipAsync(run, change, ct);
        }

        ShowPosted(list, Posted(list), Post.Base);
        return Page();
    }

    /// <summary>"Discard changes": the try is over and the form shows the saved list again.</summary>
    public async Task<IActionResult> OnPostDiscardAsync(long id, CancellationToken ct)
    {
        await tries.CloseAsync(id, ct);
        await suggestions.CloseAsync(ct);
        return LocalRedirect("/interests");
    }

    /// <summary>The finished request whose form the page still brings back; none once the quiz is too old.</summary>
    private async Task<InterestSuggestion?> AskedFromAsync(SavedList list, CancellationToken ct) =>
        await LatestAsync(list, ct) is var (_, latest) && latest is { ClosedAt: null, Status: not TryStatus.Queued }
            ? latest
            : null;

    /// <summary>The answer the card shows, when it is the one named; an old tab names another.</summary>
    private async Task<InterestSuggestion?> ShownAsync(SavedList list, long run, CancellationToken ct) =>
        await LatestAsync(list, ct) is var (articles, latest)
            && latest.Status == TryStatus.Ok && latest.Id == run && SuggestStore.SameAnswers(latest, articles)
                ? latest
                : null;

    private async Task<(IReadOnlyList<QuizArticle> Articles, InterestSuggestion Latest)?> LatestAsync(
        SavedList list, CancellationToken ct)
    {
        if (!rankings.Any() || list.Versions.Count == 0)
        {
            return null;
        }

        var (quiz, articles, stale) = await QuizStore.ReadAsync(db, clock.GetUtcNow(), ct);
        if (quiz is null || stale
            || await SuggestStore.LatestAsync(db, quiz.Id, list.Versions[0].Text, ct) is not { } latest)
        {
            return null;
        }

        return (articles, latest);
    }

    /// <summary>
    /// A button of the offer on <c>/today</c>. The rule runs again here, so a card that is out of date does nothing.
    /// <paramref name="topic"/> is only compared with the offers' names.
    /// </summary>
    public async Task<IActionResult> OnPostTuneAsync(string? topic, string? act, CancellationToken ct)
    {
        var offers = await TopicTuning.OffersAsync(db, clock.GetUtcNow(), ct);
        var offer = offers.FirstOrDefault(o => o.Topic == topic);
        if (act == "keep")
        {
            if (offer is not null)
            {
                await TopicTuning.AnswerAsync(db, offer.Topic, clock.GetUtcNow(), ct);
            }

            TempData[TuneTopicViewComponent.PressedFlag] = false;
            return LocalRedirect("/today");
        }

        var text = act == "remove" ? offer?.Removed : act == offer?.Next ? offer?.Lowered : null;
        if (offer is not null && text is not null)
        {
            // Another save in between: nothing is written, and /today shows the offer again.
            await InterestVersions.SaveAsync(db, offer.BaseId, text, clock.GetUtcNow(), ct, answered: offer.Topic);
        }

        // Also for the second press of a double click: the browser may have dropped the answer to the first.
        if ((await TopicTuning.LastAsync(db, ct))?.Topic == topic)
        {
            TempData[TuneTopicViewComponent.PressedFlag] = true;
        }

        return LocalRedirect("/today");
    }

    public async Task<IActionResult> OnPostRestoreAsync(CancellationToken ct)
    {
        var list = await LoadAsync(ct);
        var unsaved = Posted(list) != list.Stored;
        var canRestore = list.Versions.Count >= 2;

        // A confirming press without a readable time, or too soon, gets the question again.
        if (unsaved && !(canRestore && Post.Discard && PageTime.Waited(clock, Post.Asked, _confirmAfter) == true))
        {
            if (FromForm)
            {
                ShowForm(list, Post.Document(), Post.Base);
            }
            else
            {
                ShowText(list, Posted(list), Post.Base);
            }

            AskRestore = canRestore;
            return Page();
        }

        if (!canRestore)
        {
            return LocalRedirect("/interests");
        }

        Draw(list, list.Versions[1].Text, list.CurrentId);
        Restored = true;
        CanRestore = false;
        return Page();
    }

    /// <summary>"Edit as text": what the form holds, as text, and nothing saved.</summary>
    public async Task<IActionResult> OnPostAsTextAsync(CancellationToken ct)
    {
        var list = await LoadAsync(ct);
        var check = InterestsInput.CheckStorable(Posted(list));
        ShowText(list, check.Text, Post.Base);
        Problems = check.Problems;
        return Page();
    }

    /// <summary>"Use the form": only when the form can show every line of the text.</summary>
    public async Task<IActionResult> OnPostAsFormAsync(CancellationToken ct)
    {
        var list = await LoadAsync(ct);
        var check = InterestsInput.CheckStorable(Post.Text);
        if (check.Problems.Count == 0 && InterestsLayout.TryRead(check.Text, out var document))
        {
            ShowForm(list, document, Post.Base);
        }
        else
        {
            ShowText(list, check.Text, Post.Base);
            Problems = check.Problems;
            CantShow = check.Problems.Count == 0;
        }

        return Page();
    }

    /// <summary>Puts a followed tag's topics into the posted list and saves nothing.</summary>
    public async Task<IActionResult> OnPostAddTopicsAsync(string? key, CancellationToken ct)
    {
        var list = await LoadAsync(ct);
        // A key the reader does not follow changes nothing, and neither does a tag that has no button.
        var tag = list.Tags.FirstOrDefault(t => t.Key == key);
        var tab = tag is null ? null : InterestsLayout.Tab(tag.Label, tag.Topics);

        if (FromForm)
        {
            var document = Post.Document();
            if (tab is not null && CanAdd(document, tab))
            {
                document = document with { Tabs = [.. document.Tabs, tab] };
                Added = tab.Label;
            }

            ShowForm(list, document, Post.Base);
            return Page();
        }

        var check = InterestsInput.CheckStorable(Post.Text);
        var text = check.Text;
        if (check.Problems.Count == 0 && tab is not null && CanAdd(InterestsParser.Parse(text), tab))
        {
            var longer = StarterTopics.Insert(text, StarterTopics.Block(tag!.Label, tag.Topics));
            check = InterestsInput.CheckStorable(longer);
            if (check.Problems.Count == 0)
            {
                text = longer;
                Added = tag.Label;
            }
        }

        ShowText(list, text, Post.Base);
        Problems = check.Problems;
        return Page();
    }

    public Task<IActionResult> OnPostAddTopicAsync(int tab, CancellationToken ct) => ChangeTabsAsync(tabs =>
    {
        if (tab >= 1 && tab <= tabs.Count && tabs.Sum(t => t.Topics.Count) < InterestsDocument.MaxTopics)
        {
            var changed = tabs[tab - 1];
            tabs[tab - 1] = changed with { Topics = [.. changed.Topics, NewRow()] };
            Focus = $"tab-{tab}-topic-{changed.Topics.Count + 1}";
        }
    }, ct);

    public Task<IActionResult> OnPostAddTabAsync(CancellationToken ct) => ChangeTabsAsync(tabs =>
    {
        if (tabs.Count < InterestsDocument.MaxTabs)
        {
            var room = tabs.Sum(t => t.Topics.Count) < InterestsDocument.MaxTopics;
            tabs.Add(new InterestsTab("", room ? [NewRow()] : []));
            Focus = $"tab-{tabs.Count}-label";
        }
    }, ct);

    public Task<IActionResult> OnPostRemoveTopicAsync(int tab, int topic, CancellationToken ct) => ChangeTabsAsync(tabs =>
    {
        if (PageTime.Waited(clock, Post.Drawn, PageTime.DoubleTap) == true && tab >= 1 && tab <= tabs.Count && topic >= 1 && topic <= tabs[tab - 1].Topics.Count)
        {
            var changed = tabs[tab - 1];
            tabs[tab - 1] = changed with { Topics = [.. changed.Topics.Where((_, i) => i != topic - 1)] };
        }
    }, ct);

    public Task<IActionResult> OnPostRemoveTabAsync(int tab, CancellationToken ct) => ChangeTabsAsync(tabs =>
    {
        if (PageTime.Waited(clock, Post.Drawn, PageTime.DoubleTap) == true && tab >= 1 && tab <= tabs.Count)
        {
            // An empty row, as a new tab has one, is no topic.
            Removed = new GoneTab(tabs[tab - 1].Label.Trim(), tabs[tab - 1].Topics.Count(r => !r.IsBlank));
            tabs.RemoveAt(tab - 1);
        }
    }, ct);

    public Task<IActionResult> OnPostMoveUpAsync(int tab, CancellationToken ct) => ChangeTabsAsync(tabs =>
    {
        if (tab >= 2 && tab <= tabs.Count)
        {
            (tabs[tab - 2], tabs[tab - 1]) = (tabs[tab - 1], tabs[tab - 2]);
        }
    }, ct);

    private static InterestsTopicRow NewRow() => new("", "med", "");

    /// <summary>A change of the form's tabs: nothing is saved, and the version the page started from stays.</summary>
    private async Task<IActionResult> ChangeTabsAsync(Action<List<InterestsTab>> change, CancellationToken ct)
    {
        var list = await LoadAsync(ct);
        var document = Post.Document();
        var tabs = document.Tabs.ToList();
        change(tabs);
        ShowForm(list, document with { Tabs = tabs }, Post.Base);
        return Page();
    }

    /// <summary>
    /// The posted list as a save stores it, checked. Null when it does not pass: the page then shows the list and why.
    /// </summary>
    private string? Checked(SavedList list)
    {
        string text;
        if (FromForm)
        {
            var document = Post.Document();
            var check = InterestsInput.CheckStorable(list.TextOf(document));
            text = check.Text;
            // The length comes first, so the parser never sees a text over the cap.
            var (errors, problems) = check.Problems.Count > 0
                ? ([], [.. check.Problems])
                : InterestsFields.Check(document, text);
            var written = errors.Count == 0 && problems.Count == 0 && ReadsBack(text, document);
            if (!written)
            {
                ShowForm(list, document, Post.Base);
                Errors = errors;
                Problems = problems;
                NotWritable = !Refused;
                return null;
            }
        }
        else
        {
            var check = InterestsInput.Check(Post.Text);
            text = check.Text;
            if (check.Problems.Count > 0)
            {
                ShowText(list, Post.Text ?? "", Post.Base);
                Problems = check.Problems;
                return null;
            }
        }

        // The starter list describes nobody. The one made from the reader's tags is theirs.
        if (list.Versions.Count == 0 && list.Tags.Count == 0 && InterestsLayout.Normalize(text) == InterestsTemplate.Text)
        {
            if (FromForm)
            {
                ShowForm(list, Post.Document(), Post.Base);
            }
            else
            {
                ShowText(list, text, Post.Base);
            }

            Problems = [_stillStarter];
            return null;
        }

        return text;
    }

    private static bool ReadsBack(string text, InterestsDocument document) =>
        InterestsLayout.TryRead(text, out var read)
        && InterestsLayout.Same(read, document with
        {
            Tabs = [.. document.Tabs.Select(t => t with { Topics = [.. t.Topics.Where(r => !r.IsBlank)] })],
        });

    private static bool CanAdd(InterestsDocument document, InterestsTab tag)
    {
        var text = InterestsLayout.Write(document);
        // Length first. Topic names are the parser's, as a save compares them; tab names are the form's, because
        // the parser drops a tab without a topic.
        return text.Length <= InterestsInput.MaxChars && StarterTopics.CanAdd(
            [.. document.Tabs.Select(t => t.Label)],
            [.. InterestsParser.Parse(text).Topics.Select(t => t.Name)],
            tag);
    }

    private static bool CanAdd(ParsedInterests parsed, InterestsTab tag) => StarterTopics.CanAdd(
        [.. parsed.Groups.Select(g => g.Label)], [.. parsed.Topics.Select(t => t.Name)], tag);

    /// <summary>The posted list as text, from either view.</summary>
    private string Posted(SavedList list) =>
        FromForm ? list.TextOf(Post.Document()) : InterestsInput.CheckStorable(Post.Text).Text;

    private async Task<SavedList> LoadAsync(CancellationToken ct)
    {
        // The chosen tags that have starter topics; none when the feature that offers them is off.
        IReadOnlyList<StarterTag> tags = starters.SingleOrDefault() is { } source ? await source.ChosenAsync(ct) : [];
        return new SavedList(await InterestVersions.LatestAsync(db, ct), tags);
    }

    /// <summary>The finished try that the page still shows; none once the quiz is too old.</summary>
    private async Task<InterestTry?> OpenTryAsync(SavedList list, CancellationToken ct)
    {
        if (!rankings.Any() || list.Versions.Count == 0)
        {
            return null;
        }

        var (quiz, _, stale) = await QuizStore.ReadAsync(db, clock.GetUtcNow(), ct);
        if (quiz is null || stale)
        {
            return null;
        }

        return (await tries.RunsAsync(quiz.Id, list.Versions[0].Text, null, null, ct)).Open;
    }

    /// <summary>The view that was posted, as it was.</summary>
    private void ShowPosted(SavedList list, string text, long baseId)
    {
        if (FromForm)
        {
            ShowForm(list, Post.Document(), baseId);
        }
        else
        {
            ShowText(list, text, baseId);
        }
    }

    /// <summary>The form when the text allows it, else the text.</summary>
    private void Draw(SavedList list, string text, long baseId)
    {
        if (InterestsLayout.TryRead(text, out var document))
        {
            ShowForm(list, document, baseId);
        }
        else
        {
            ShowText(list, text, baseId);
        }
    }

    private void ShowForm(SavedList list, InterestsDocument document, long baseId)
    {
        Show(list, baseId);
        Document = document;
        Unsaved = list.TextOf(document) != list.Stored;
        Offered = [.. list.Tags.Where(t => CanAdd(document, InterestsLayout.Tab(t.Label, t.Topics)))
            .Select(t => new OfferedTopics(t.Key, t.Label))];
    }

    private void ShowText(SavedList list, string text, long baseId)
    {
        Show(list, baseId);
        Text = text;
        // The browser posts CRLF; a stored list has LF.
        Unsaved = text.Replace("\r\n", "\n", StringComparison.Ordinal) != list.Stored;
        // Length first here too: the parser never sees text over the cap, and nothing can be added to such a list.
        if (text.Length <= InterestsInput.MaxChars)
        {
            var parsed = InterestsParser.Parse(text);
            Offered = [.. list.Tags.Where(t => CanAdd(parsed, InterestsLayout.Tab(t.Label, t.Topics)))
                .Select(t => new OfferedTopics(t.Key, t.Label))];
        }
    }

    private void Show(SavedList list, long baseId)
    {
        _list = list;
        Base = baseId;
        NeverSaved = list.Versions.Count == 0;
        FromTags = NeverSaved && list.Tags.Count > 0;
        HelpOpen = NeverSaved;
        CanRestore = list.Versions.Count >= 2;
    }

    /// <summary>What the database holds for this page: the reader's versions and chosen tags.</summary>
    private sealed record SavedList(IReadOnlyList<SavedVersion> Versions, IReadOnlyList<StarterTag> Tags)
    {
        public long CurrentId => Versions.Count > 0 ? Versions[0].Id : 0;

        /// <summary>What a fresh visit shows: the saved list, else the starter list.</summary>
        public string Stored =>
            Versions.Count > 0 ? Versions[0].Text
            : Tags.Count > 0 ? InterestsTemplate.For(Tags.Select(t => InterestsLayout.Tab(t.Label, t.Topics)))
            : InterestsTemplate.Text;

        /// <summary>
        /// The form as text. A list that only differs in its line ends is the stored one, so that an untouched form is
        /// not a change.
        /// </summary>
        public string TextOf(InterestsDocument document)
        {
            var written = InterestsLayout.Write(document);
            var stored = Stored;
            return InterestsLayout.Normalize(stored) == written ? stored : written;
        }
    }
}
