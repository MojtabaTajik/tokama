using Tokama.Features.Books;
using Tokama.Features.Books.Writing;
using Tokama.Shared.Data.Entities;

namespace Tokama.Tests.Features.Books;

/// <summary>What stands above the list. Now is Monday 2026-12-21 12:00 UTC; the book day is Sunday 07:00 in Amsterdam.</summary>
public sealed class BookNoticeTests
{
    private const string _zone = "Europe/Amsterdam";

    private static DateTimeOffset Now => BooksSeed.Now;

    private static BookSettings On(DateTimeOffset? nextAt = null) => new()
    {
        Enabled = true,
        DayOfWeek = 7,
        LocalTime = new TimeOnly(7, 0),
        Minimum = 5,
        NextAt = nextAt ?? new DateTimeOffset(2026, 12, 27, 6, 0, 0, TimeSpan.Zero),
    };

    private static IReadOnlyList<BookPiece> Pieces(int count, int daysAgo = 1) =>
        [.. Enumerable.Range(1, count).Select(i => new BookPiece(BookPieceKind.Save, i, "p", null, "", SaveKind.Page, 1, 700, Now.AddDays(-daysAgo)))];

    private static BookNotice? For(
        Book? newest, bool hasReady, BookSettings settings, DateTimeOffset? skippedAt, IReadOnlyList<BookPiece> pieces, DateTimeOffset now, string zone,
        bool emails = true, int picks = 0, BookSkipReason why = BookSkipReason.Picks, IReadOnlyList<BookPiece>? tried = null)
    {
        settings.LastSkippedAt = skippedAt;
        settings.LastSkippedReason = why;
        settings.LastBookDay ??= newest?.BookDate;
        settings.Retrying = newest is { Status: BookStatus.Failed, Attempts: < 3 } && settings.NextAt < new DateTimeOffset(2026, 12, 27, 6, 0, 0, TimeSpan.Zero);
        var next = BookDay.Next(settings, zone, now);
        return BookNotice.For(
            newest, hasReady, settings, new(pieces, [.. pieces.Where(p => p.LeavesAt >= next)], picks), tried ?? BookDay.Choose(pieces, now),
            emails, now, zone);
    }

    private static Book Made(BookStatus status, string? problem = null, short attempts = 1, string? content = null) => new()
    {
        Status = status,
        Problem = problem,
        Attempts = attempts,
        Content = content,
        BookDate = new DateOnly(2026, 12, 20),
        CreatedAt = Now.AddDays(-1),
    };

    [Fact]
    public void A_book_being_written_names_its_chapters_once_they_are_known_and_at_most_thirty_pieces()
    {
        const string tail = "This takes a few minutes. The page checks again by itself, and Tokama emails you when the book is ready.";

        var first = For(Made(BookStatus.Writing), false, On(), null, Pieces(9), Now, _zone)!;
        var later = For(
            Made(BookStatus.Writing, content: new BookContent([new("a", 0, [], []), new("b", 0, [], [])]).ToJson()), true, On(), null,
            Pieces(31), Now, _zone)!;

        Assert.Equal((BookNoticeKind.FirstWriting, "Writing your first book", tail), (first.Kind, first.Title, first.Text));
        Assert.Equal(
            (BookNoticeKind.Writing, "Writing this Sunday’s book", "2 chapters from 30 pieces. " + tail), (later.Kind, later.Title, later.Text));
        Assert.Equal(
            "This takes a few minutes. The page checks again by itself.",
            For(Made(BookStatus.Writing), false, On(), null, Pieces(9), Now, _zone, emails: false)!.Text);
    }

    [Theory]
    [InlineData(3, 1, 1.0, BookNoticeKind.Skipped)]
    [InlineData(5, 1, 1.0, BookNoticeKind.Skipped)] // the minimum is reached since: the notice stays
    [InlineData(3, 1, 7.0, null)] // a week old
    [InlineData(3, 1, 6.9, BookNoticeKind.Skipped)]
    [InlineData(3, 1, 2.0, null)] // older than the newest book, which was made a day ago
    [InlineData(5, 23, 1.0, BookNoticeKind.Skipped)] // they leave before the book day, so they are not in that book
    public void A_thin_week_shows_for_a_week_while_it_is_the_latest(int pieces, int chosenDaysAgo, double skippedDaysAgo, BookNoticeKind? expected)
    {
        var newest = skippedDaysAgo is 2.0 ? Made(BookStatus.Ready) : null;

        var notice = For(newest, true, On(), Now.AddDays(-skippedDaysAgo), Pieces(pieces, chosenDaysAgo), Now, _zone);

        Assert.Equal(expected, notice?.Kind);
    }

    private const string _nothing = " Nothing was written and nothing was charged.";
    private const string _own = "A book needs 2 pieces of your own, saves or picks you marked Worth it, and there were fewer.";
    private const string _text = "None of your pieces had enough text to write a book from.";
    private const string _picks = "You had fewer pieces than your book needs, and your digests had too few picks to fill it up.";

    [Theory]
    [InlineData(BookSkipReason.Own, 0, 0, _own, false)]
    [InlineData(BookSkipReason.Own, 1, 9, _own + " Your 1 piece waits for next Sunday.", false)]
    [InlineData(BookSkipReason.Own, 3, 2, _own + " Your 3 pieces are in next Sunday’s book.", false)]
    [InlineData(BookSkipReason.Text, 3, 0, _text + " Your 3 pieces wait for next Sunday.", false)]
    [InlineData(BookSkipReason.Picks, 3, 1, _picks + " Your 3 pieces wait for next Sunday.", true)]
    [InlineData(BookSkipReason.Picks, 3, 2, _picks + " Your 3 pieces are in next Sunday’s book.", true)]
    [InlineData(BookSkipReason.Picks, 5, 0, _picks + " Your 5 pieces are in next Sunday’s book.", true)]
    public void A_thin_week_keeps_the_reason_of_its_day_and_says_what_the_pieces_do_now(
        BookSkipReason why, int pieces, int picks, string text, bool canLower)
    {
        var notice = For(null, true, On(), Now.AddDays(-1), Pieces(pieces), Now, _zone, picks: picks, why: why)!;

        Assert.Equal(("No book this Sunday", text + _nothing, pieces, canLower), (notice.Title, notice.Text, notice.Pieces, notice.CanLower));
    }

    private const string _comes = "Your first book comes on Sunday 27 December, about 07:00. It will be here to download.";
    private const string _can = "Your first book can come on Sunday 27 December, about 07:00.";
    private const string _needs = " It needs 2 pieces of your own by then.";
    private const string _see = " See “Next book” for what is missing.";

    [Theory]
    [InlineData(9, 0, _comes)]
    [InlineData(3, 2, _comes)]
    [InlineData(3, 1, _can + _see)]
    [InlineData(1, 9, _can + _needs)]
    [InlineData(0, 9, _can + _needs)]
    public void Before_the_first_book_the_page_promises_it_only_when_one_is_expected(int pieces, int picks, string text)
    {
        var notice = For(null, false, On(), null, Pieces(pieces), Now, _zone, picks: picks)!;

        Assert.Equal((BookNoticeKind.NoBook, text), (notice.Kind, notice.Text));
    }

    [Fact]
    public void A_piece_is_the_readers_own_also_in_a_filled_book()
    {
        IReadOnlyList<BookPiece> tried = [.. Pieces(2), .. Pieces(3).Select(p => p with { Kind = BookPieceKind.Pick, Filled = true })];
        var content = new BookContent([new("a", 0, [], [])]).ToJson();
        var tomorrow = new DateTimeOffset(2026, 12, 22, 6, 0, 0, TimeSpan.Zero);

        var writing = For(Made(BookStatus.Writing, content: content), true, On(), null, Pieces(2), Now, _zone, tried: tried)!;
        var failed = For(Made(BookStatus.Failed, "timeout"), true, On(nextAt: tomorrow), null, Pieces(2), Now, _zone, tried: tried)!;

        Assert.StartsWith("1 chapter from 2 pieces. ", writing.Text, StringComparison.Ordinal);
        Assert.Contains("Your 2 pieces are still in your next book", failed.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void A_thin_week_waits_for_the_book_day_the_reader_has_now()
    {
        var wednesday = On();
        wednesday.DayOfWeek = 3;

        var notice = For(null, true, wednesday, Now.AddDays(-1), Pieces(3), Now, _zone)!;

        Assert.Equal("No book this Sunday", notice.Title); // the day that passed
        Assert.Contains("Your 3 pieces wait for next Wednesday.", notice.Text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("no_key", "Tokama writes the book with your own API key, and none is saved.", "Add your API key")]
    [InlineData("key_invalid", "The AI provider refused your API key.", "Replace your API key")]
    [InlineData("key_unreadable", "Tokama couldn’t read your saved API key. Save it again and you’re back.", "Replace your API key")]
    [InlineData("model_unavailable", "Tokama no longer uses the model your API key was saved with. Save your key again and it gets the current one.", "Replace your API key")]
    [InlineData("ai_permission_denied", "Your API key works, but the AI provider doesn’t let it use the model Tokama writes with.", null)]
    [InlineData("ai_quota_exhausted", "Your account at the AI provider is out of credit or has reached its spending limit.", null)]
    [InlineData("ai_refused", "The AI declined to write from these pieces.", null)]
    [InlineData("ai_rate_limited", "The AI provider is limiting requests on your API key right now.", null)]
    [InlineData("ai_overloaded", "The AI provider was too busy to answer.", null)]
    [InlineData("ai_error", "The AI provider was too busy to answer.", null)]
    [InlineData("timeout", "The AI provider was too busy to answer.", null)]
    [InlineData("bad_model_answer", "The answer didn’t pass Tokama’s checks, so it was thrown away.", null)]
    [InlineData("answer_truncated", "The answer didn’t pass Tokama’s checks, so it was thrown away.", null)]
    [InlineData("something_new", "Something went wrong on Tokama’s side.", null)]
    [InlineData(null, "Something went wrong on Tokama’s side.", null)]
    public void Each_problem_has_its_sentence_and_the_code_is_never_shown(string? problem, string sentence, string? button)
    {
        var notice = For(Made(BookStatus.Failed, problem), false, On(), null, Pieces(9), Now, _zone)!;

        Assert.Equal("This Sunday’s book didn’t work", notice.Title);
        Assert.Equal(sentence + " Your 9 pieces are still in your next book.", notice.Text);
        Assert.Equal(button, notice.KeyButton);
    }

    [Theory]
    [InlineData(0, "")]
    [InlineData(1, " Your 1 piece waits for next Sunday.")]
    [InlineData(2, " Your 2 pieces wait for next Sunday.")]
    [InlineData(5, " Your 5 pieces are still in your next book.")]
    public void A_book_with_too_few_pieces_left_says_so_and_offers_no_try(int pieces, string rest)
    {
        var notice = For(Made(BookStatus.Failed, "too_few"), true, On(), null, Pieces(pieces), Now, _zone)!;

        Assert.Equal(
            (BookNoticeKind.Failed, "This book no longer has enough pieces to write it." + rest, false, (string?)null),
            (notice.Kind, notice.Text, notice.CanAsk, notice.KeyButton));
    }

    [Theory]
    [InlineData("timeout", 0, "")]
    [InlineData("timeout", 2, " Your 2 pieces wait for next Sunday.")]
    [InlineData("no_key", 2, " Your 2 pieces wait for next Sunday.")] // a key would not bring this book either
    public void A_failed_book_without_enough_pieces_left_promises_no_try(string problem, int pieces, string rest)
    {
        var tomorrow = new DateTimeOffset(2026, 12, 22, 6, 0, 0, TimeSpan.Zero);

        var notice = For(Made(BookStatus.Failed, problem), false, On(nextAt: tomorrow), null, Pieces(pieces), Now, _zone)!;

        Assert.Equal(
            (BookNoticeKind.Failed, "This book no longer has enough pieces to write it." + rest, false, (string?)null),
            (notice.Kind, notice.Text, notice.CanAsk, notice.KeyButton));
    }

    [Theory]
    [InlineData("2026-12-21T06:00:00Z", 1, ", and Tokama tries again today.")]
    [InlineData("2026-12-22T06:00:00Z", 2, ", and Tokama tries again tomorrow.")]
    [InlineData("2026-12-23T06:00:00Z", 1, ".")]
    [InlineData("2026-12-22T06:00:00Z", 3, ".")]
    public void A_failed_book_says_when_Tokama_tries_again(string nextAt, short attempts, string ending)
    {
        var notice = For(
            Made(BookStatus.Failed, "timeout", attempts), false, On(nextAt: DateTimeOffset.Parse(nextAt, System.Globalization.CultureInfo.InvariantCulture)),
            null, Pieces(3), Now, _zone)!;

        Assert.EndsWith("Your 3 pieces are still in your next book" + ending, notice.Text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(1, "The AI provider was too busy to answer. Your 3 pieces are still in your next book, and Tokama tries again tomorrow.")]
    [InlineData(3, "The AI provider was too busy to answer.")] // no run before Sunday, and both have left by then
    public void A_failed_book_shows_also_when_its_pieces_leave_before_the_book_day(short attempts, string text)
    {
        var tomorrow = new DateTimeOffset(2026, 12, 22, 6, 0, 0, TimeSpan.Zero);

        var notice = For(
            Made(BookStatus.Failed, "timeout", attempts), false, On(nextAt: tomorrow), null, Pieces(3, daysAgo: 25), Now, _zone)!;

        Assert.Equal((BookNoticeKind.Failed, text), (notice.Kind, notice.Text));
    }

    [Fact]
    public void A_stopped_book_and_a_book_that_is_off_give_no_failure()
    {
        Assert.Equal(BookNoticeKind.NoBook, For(Made(BookStatus.Failed, "stopped"), false, On(), null, Pieces(9), Now, _zone)!.Kind);
        Assert.Null(For(Made(BookStatus.Failed, "stopped"), true, On(), null, Pieces(9), Now, _zone));

        var off = On();
        off.Enabled = false;
        Assert.Null(For(Made(BookStatus.Writing), true, off, Now, Pieces(3), Now, _zone));
    }

    [Fact]
    public void A_later_day_without_a_book_ends_the_notice_of_a_failure()
    {
        Assert.Equal(BookNoticeKind.Skipped, For(Made(BookStatus.Failed, "timeout"), true, On(), Now, Pieces(3), Now, _zone)!.Kind);
        Assert.Equal(BookNoticeKind.Skipped, For(Made(BookStatus.Failed, "timeout"), true, On(), Now, Pieces(5), Now, _zone)!.Kind);
    }

    [Fact]
    public void After_this_weeks_book_the_page_names_a_day_a_week_later()
    {
        var settings = On();
        settings.LastBookDay = new DateOnly(2026, 12, 21);

        Assert.Contains("Sunday 3 January", For(null, false, settings, null, Pieces(3), Now, _zone)!.Text, StringComparison.Ordinal);
    }
}
