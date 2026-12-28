using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Tokama.Features.Books.Epub;
using Tokama.Features.Books.Kindle;
using Tokama.Shared.Ai;
using Tokama.Shared.Data;
using Tokama.Shared.Data.Entities;
using Tokama.Shared.Secrets;
using Tokama.Shared.Text;

namespace Tokama.Features.Books.Writing;

/// <summary>
/// One claimed <c>book_settings</c> row: decides whether a book is written and writes it. The lease is renewed before
/// every call, and every write but the cost carries it, so a run that lost its claim changes nothing.
/// </summary>
internal sealed class BookRun(
    TokamaDbContext db, BookPieces pieces, BookStore store, KindleStore kindle, IApiKeySource apiKeys, AiRegistry registry, TimeProvider time,
    ILogger<BookRun> logger)
{
    /// <summary>Longer than one call (the provider's timeout is 10 minutes). After a restart a book goes on this much later.</summary>
    public static readonly TimeSpan Lease = TimeSpan.FromMinutes(12);

    /// <summary>
    /// No call starts later than this, so a run ends within 40 minutes: <c>WorkerPulse</c> reports a worker as stuck after
    /// 45. Chapters that did not get their turn are left out, and their pieces wait for the next book.
    /// </summary>
    private static readonly TimeSpan _lastCall = TimeSpan.FromMinutes(30);

    private static readonly TimeSpan _wait = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan _maxWait = TimeSpan.FromSeconds(60);

    private long _userId;
    private DateTimeOffset _lease;
    private DateTimeOffset _started;

    private IQueryable<BookSettings> Mine => db.BookSettings.Where(s => s.UserId == _userId && s.LockedUntil == _lease);

    public async Task RunAsync(WorkClaim claim, CancellationToken stopping)
    {
        (_userId, _lease, _started) = (claim.Id, claim.LeaseUntil, time.GetUtcNow());
        var settings = await Mine.AsNoTracking().SingleOrDefaultAsync(stopping);
        if (settings?.NextAt is not { } due)
        {
            return;
        }

        var zone = await store.ZoneAsync(stopping);
        var newest = await db.Books.AsNoTracking().Where(b => b.UserId == _userId).OrderByDescending(b => b.Id).FirstOrDefaultAsync(stopping);

        // A book that is "writing" here was asked for by hand, or its run was cut off by a restart. It comes first.
        Book book;
        if (newest is { Status: BookStatus.Writing })
        {
            book = newest;
        }
        else if (BookDay.Slot(settings, zone, due, _started) is { } slot)
        {
            book = new Book { UserId = _userId, Status = BookStatus.Writing, DueAt = slot, BookDate = BookDay.Date(zone, slot), CreatedAt = _started };
        }
        else if (settings.Retrying && newest is { Status: BookStatus.Failed })
        {
            book = newest;
        }
        else
        {
            // Nothing is due: the reader moved to another zone or day after the time was stored.
            await EndAsync(_started, null, null, stopping);
            return;
        }

        var list = await pieces.OfBookAsync(book, settings.Minimum, stopping);
        if (book.Id == 0 && !BookDay.Writes(list, settings.Minimum, BookDay.Next(settings, zone, book.DueAt)))
        {
            DateTimeOffset? skipped = book.DueAt;
            var reason = BookDay.WhySkipped([.. list.Where(p => !p.Filled)]);
            await EndAsync(
                book.DueAt,
                null,
                () => db.BookSettings.Where(s => s.UserId == _userId).ExecuteUpdateAsync(
                    u => u.SetProperty(s => s.LastSkippedAt, skipped).SetProperty(s => s.LastSkippedReason, reason), stopping),
                stopping);
            return;
        }

        // Only a later try: no call, no start counted and no further try. What is left stays free for the next book.
        if (book.Id != 0 && !BookDay.Enough(list))
        {
            if (await EndAsync(book.DueAt, null, () => Row(book.Id).ExecuteUpdateAsync(
                u => u.SetProperty(b => b.Status, BookStatus.Failed).SetProperty(b => b.Problem, BookStore.TooFew)
                    .SetProperty(b => b.Content, (string?)null),
                stopping), stopping))
            {
                logger.BookFailed(_userId, book.Id, BookStore.TooFew);
            }

            return;
        }

        var attempts = book.Attempts + 1;
        if (await StartAsync(book, stopping) is not { } start)
        {
            return;
        }

        var (error, outline, chapters) = start.Allowed ? await WriteAsync(start.Id, list, stopping) : (AiErrorKinds.Abandoned, null, []);
        if (outline is null || chapters.Count == 0)
        {
            var problem = error ?? AiErrorKinds.BadModelAnswer;
            if (await EndAsync(book.DueAt, attempts < BookDay.MaxAttempts ? due : null, () => Row(start.Id).ExecuteUpdateAsync(
                u => u.SetProperty(b => b.Status, BookStatus.Failed).SetProperty(b => b.Problem, problem).SetProperty(b => b.Content, (string?)null),
                CancellationToken.None), CancellationToken.None))
            {
                logger.BookFailed(_userId, start.Id, problem);
            }

            return;
        }

        await EndAsync(book.DueAt, null, () => SaveAsync(start.Id, outline, chapters), CancellationToken.None);
    }

    /// <summary>
    /// Counts the try and the start before any call is paid. Not allowed after the book's last try, or at the day's limit of
    /// starts: then the try fails without a call. Null when the claim is lost.
    /// </summary>
    private async Task<(long Id, bool Allowed)?> StartAsync(Book book, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        if (await Mine.ExecuteUpdateAsync(u => u.SetProperty(s => s.LockedUntil, s => s.LockedUntil), ct) == 0)
        {
            return null;
        }

        var settings = await db.BookSettings.SingleAsync(s => s.UserId == _userId, ct);
        var starts = BookRetry.LastDay(settings.RunStarts, _started);
        var allowed = book.Attempts < BookDay.MaxAttempts && starts.Count < BookDay.MaxStarts;
        if (allowed)
        {
            settings.RunStarts = [.. starts, _started];
        }

        if (book.Id == 0)
        {
            settings.LastBookDay = book.BookDate;
            db.Books.Add(book);
        }
        else
        {
            db.Books.Attach(book);
        }

        book.Status = BookStatus.Writing;
        book.Problem = null;
        book.Attempts++;
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);

        // Every later write is a statement of its own under the lease, never a tracked row.
        db.ChangeTracker.Clear();
        return (book.Id, allowed);
    }

    private async Task<(string? Error, BookOutline? Outline, List<(OutlineChapter Plan, BookChapter Chapter)> Chapters)> WriteAsync(
        long id, List<BookPiece> list, CancellationToken stopping)
    {
        var done = new List<(OutlineChapter, BookChapter)>();
        var writer = await WriterAsync(id, stopping);
        if (writer.Error is not null)
        {
            return (writer.Error, null, done);
        }

        var texts = await TextsAsync(list, stopping);
        if (texts.All(p => p.Piece.IsPointer))
        {
            // A backstop: the list had a piece with a text, and it may have gone since.
            return (AiErrorKinds.Abandoned, null, done);
        }

        var plan = await AskAsync(writer, BookPrompt.OutlineSystem, BookPrompt.Outline(texts), BookPrompt.OutlineTokens, stopping);
        if (plan.Text is null || BookOutline.Read(plan.Text, texts) is not { } outline)
        {
            return (plan.Error, null, done);
        }

        // The page counts the chapters of a book that is being written.
        var titles = new BookContent([.. outline.Chapters.Select(c => new BookChapter(c.Title, 0, [], []))]).ToJson();
        var claim = Mine;
        await Row(id).Where(b => b.Status == BookStatus.Writing && claim.Any())
            .ExecuteUpdateAsync(u => u.SetProperty(b => b.Content, titles), stopping);

        string? error = null;
        foreach (var (index, chapter) in outline.Chapters.Index())
        {
            // Asked once more when the answer does not pass, but not when it was cut: it would be cut and billed again.
            BookDraft? draft = null;
            Reply reply = default;
            for (var turn = 0; turn < 2 && draft is null; turn++)
            {
                reply = await AskAsync(writer, BookPrompt.ChapterSystem, BookPrompt.Chapter(outline, chapter), BookPrompt.ChapterTokens, stopping);
                if (reply.Text is null)
                {
                    break;
                }

                draft = BookAnswer.ReadChapter(reply.Text, chapter);
            }

            var stop = reply.Stop;
            error ??= reply.Error;
            if (draft is not null)
            {
                var (read, problem) = await CheckAsync(writer, chapter, draft, stopping);
                if (problem is not null)
                {
                    logger.ChapterNotChecked(_userId, id, index + 1, problem);
                }

                if (read is not null)
                {
                    done.Add((chapter, read));
                }

                // After any other error of a check the run goes on: if the provider is still down, the next chapter stops it.
                stop = problem is AiErrorKinds.KeyInvalid or AiErrorKinds.AiQuotaExhausted or AiErrorKinds.AiPermissionDenied;
            }

            if (stop)
            {
                break;
            }
        }

        return (error, outline, done);
    }

    /// <summary>
    /// The fact check of one chapter. A check that gave no usable answer fails nothing: the chapter stays as
    /// written, marked so that the e-book says it, and the problem is logged.
    /// </summary>
    /// <returns>The chapter to keep, null when the check left it out, and why it was not checked.</returns>
    private async Task<(BookChapter? Chapter, string? Problem)> CheckAsync(
        Writer writer, OutlineChapter plan, BookDraft draft, CancellationToken stopping)
    {
        var reply = await AskAsync(writer, BookPrompt.CheckSystem, BookPrompt.Check(plan, draft.Chapter), BookPrompt.CheckTokens, stopping);
        if (reply.Text is not null && BookCheck.Apply(reply.Text, draft, plan) is (true, var checkedChapter))
        {
            return (checkedChapter is null ? null : checkedChapter with { Checked = true }, null);
        }

        return (draft.Chapter with { Checked = false }, reply.Error ?? AiErrorKinds.BadModelAnswer);
    }

    /// <summary>One request, sent once more after a short wait when the provider was busy.</summary>
    private async Task<Reply> AskAsync(Writer writer, string system, string user, int maxTokens, CancellationToken stopping)
    {
        var request = new AiRequest(writer.Model!.Id, system, user, maxTokens, new AiHints(CacheableSystemPrompt: true));
        for (var turn = 0; ; turn++)
        {
            if (time.GetUtcNow() - _started > _lastCall)
            {
                return new Reply(null, AiErrorKinds.Timeout, true);
            }

            if (!await RenewAsync(stopping))
            {
                throw new ClaimLostException();
            }

            try
            {
                var result = await writer.Provider!.CompleteAsync(request, writer.Key!.Key, stopping);
                await AddCostAsync(writer, result.Usage);
                return result.StopReason switch
                {
                    AiStopReasons.MaxTokens => new Reply(null, AiErrorKinds.AnswerTruncated, false),
                    AiStopReasons.Refusal => new Reply(null, AiErrorKinds.AiRefused, false),
                    _ => new Reply(result.Text, null, false),
                };
            }
            catch (AiException e)
            {
                if (turn == 0 && WaitFor(e) is { } wait)
                {
                    await Task.Delay(wait, time, stopping);
                    continue;
                }

                if (e is AiInvalidKeyException)
                {
                    await apiKeys.MarkRefusedAsync(writer.Key!, stopping);
                }

                // The next chapter would meet the same answer, except after a prompt that was too long.
                return new Reply(null, AiErrorKinds.From(e), e is not AiContextTooLongException);
            }
        }
    }

    // A timeout, or a failure without a response, is never sent again: it may have been billed.
    private static TimeSpan? WaitFor(AiException e)
    {
        TimeSpan? wait = e switch
        {
            AiRateLimitedException limited => limited.RetryAfter ?? _wait,
            AiOverloadedException or AiProviderErrorException { Status: >= 500 and <= 599 } => _wait,
            _ => null,
        };
        return wait > _maxWait ? null : wait;
    }

    private async Task<Writer> WriterAsync(long id, CancellationToken ct)
    {
        ResolvedApiKey? key;
        try
        {
            key = await apiKeys.GetAsync(ct);
        }
        catch (SecretUnreadableException)
        {
            // GetAsync has already marked the row where that is right.
            return new Writer(id, AiErrorKinds.KeyUnreadable);
        }

        if (key is null)
        {
            // A refused key is not handed out again, but it is there.
            return new Writer(id, await db.ApiKeys.AnyAsync(ct) ? AiErrorKinds.KeyInvalid : AiErrorKinds.NoKey);
        }

        var provider = registry.Find(key.Provider);
        var model = provider?.Models.FirstOrDefault(m => m.Enabled && m.Id == key.Model);
        return provider is null || model is null
            ? new Writer(id, AiErrorKinds.ModelUnavailable)
            : new Writer(id, null, provider, model, key);
    }

    /// <summary>The pieces that still have a text, numbered from 1.</summary>
    private async Task<List<WriterPiece>> TextsAsync(List<BookPiece> list, CancellationToken ct)
    {
        var saveIds = list.Where(p => p.Kind == BookPieceKind.Save).Select(p => p.SourceId).ToList();
        var pickIds = list.Where(p => p.Kind == BookPieceKind.Pick).Select(p => p.SourceId).ToList();
        var saves = await db.SaveTexts.Where(t => saveIds.Contains(t.SaveId))
            .Select(t => new
            {
                t.SaveId,
                t.Text,
                t.Segments,
                Summary = db.SaveDigestNotes.Where(n => n.SaveId == t.SaveId && n.Status == SaveNoteStatus.Ok).Select(n => n.Summary).FirstOrDefault(),
            }).ToDictionaryAsync(t => t.SaveId, ct);
        var picks = await (
            from p in db.Picks
            join i in db.Items on p.ItemId equals i.Id
            where pickIds.Contains(p.Id)
            select new { p.Id, i.Text }).ToDictionaryAsync(p => p.Id, p => p.Text, ct);

        var texts = new List<WriterPiece>();
        foreach (var piece in list)
        {
            if (piece.Kind == BookPieceKind.Save && saves.TryGetValue(piece.SourceId, out var save))
            {
                texts.Add(new WriterPiece(texts.Count + 1, piece, save.Text, save.Summary, Starts(save.Segments)));
            }
            else if (piece.Kind == BookPieceKind.Pick && picks.TryGetValue(piece.SourceId, out var text))
            {
                texts.Add(new WriterPiece(texts.Count + 1, piece, text, null, []));
            }
        }

        return texts;
    }

    private static List<(int Offset, int Seconds)> Starts(string? segments) =>
        segments is null ? [] : [.. JsonSerializer.Deserialize<int[][]>(segments)!.Select(s => (s[0], s[1]))];

    /// <summary>Renumbers the sources in the order of the chapters and stores the book. Pieces that no chapter uses stay free.</summary>
    private async Task SaveAsync(long id, BookOutline outline, List<(OutlineChapter Plan, BookChapter Chapter)> done)
    {
        var used = new Dictionary<int, BookSource>();
        int Renumber(OutlineChapter plan, int number)
        {
            if (!used.TryGetValue(number, out var source))
            {
                var piece = plan.Pieces.Single(p => p.Number == number).Piece;
                source = new BookSource
                {
                    BookId = id,
                    Number = (short)(used.Count + 1),
                    Kind = piece.Kind,
                    SourceId = piece.SourceId,
                    Title = piece.Title,
                    Site = piece.Site,
                    Filled = piece.Filled,

                    // It comes from a feed or a request, and later becomes a link.
                    Url = WebAddress.TryParse(piece.Url, out var url) ? url.AbsoluteUri : null,
                };
                used.Add(number, source);
            }

            return source.Number;
        }

        var chapters = done.Select(d => d.Chapter with
        {
            Blocks = [.. d.Chapter.Blocks.Select(b => b with
            {
                Sources = b.Sources?.Select(n => Renumber(d.Plan, n)).ToList(),
                Source = b.Source is { } n ? Renumber(d.Plan, n) : null,
            })],
            Full = [.. d.Chapter.Full.Select(f => f with { Source = Renumber(d.Plan, f.Source) })],
        }).ToList();

        // The title and the opening speak of every chapter of the outline, so they go when one of them is missing.
        var whole = done.Count == outline.Chapters.Count;
        var title = whole ? outline.Title : chapters[0].Title;
        var opening = whole ? outline.Opening : null;
        int? leftOut = whole ? null : outline.Chapters.Except(done.Select(d => d.Plan)).Sum(c => c.Pieces.Count);
        var content = new BookContent(chapters, leftOut).ToJson();
        var words = chapters.Sum(c => c.Words);
        var covers = await db.Books.Where(b => b.UserId == _userId && b.Cover != null)
            .OrderByDescending(b => b.Id).Select(b => b.Cover).ToListAsync(CancellationToken.None);
        var cover = CoverPick.Choose(
            [.. BookFiles.Covers.Where(c => c.Offered).Select(c => c.Name)], covers, covers.FirstOrDefault(), RandomNumberGenerator.GetInt32);
        DateTimeOffset? now = time.GetUtcNow();
        await Row(id).ExecuteUpdateAsync(
            u => u.SetProperty(b => b.Status, BookStatus.Ready)
                .SetProperty(b => b.Title, title)
                .SetProperty(b => b.Cover, cover)
                .SetProperty(b => b.Opening, opening)
                .SetProperty(b => b.Content, content)
                .SetProperty(b => b.Words, words)
                .SetProperty(b => b.ReadyAt, now),
            CancellationToken.None);
        db.BookSources.AddRange(used.Values);
        await db.SaveChangesAsync(CancellationToken.None);

        // The same page never comes back as another pick.
        await store.ExcludePicksOfSavesAsync(_userId, Ids(BookPieceKind.Save), CancellationToken.None);
        await store.ExcludePicksOfTheSameAddressAsync(_userId, Ids(BookPieceKind.Pick), CancellationToken.None);

        // In the transaction that makes the book ready, and after its lock on book_settings: one send, or none.
        await kindle.AddAutomaticAsync(_userId, id, CancellationToken.None);
        long[] Ids(BookPieceKind kind) => [.. used.Values.Where(s => s.Kind == kind).Select(s => s.SourceId)];
    }

    private IQueryable<Book> Row(long id) => db.Books.Where(b => b.Id == id);

    /// <summary>
    /// Ends the claim, stores its result and the next time, in one transaction. False, and nothing stored, when the claim is
    /// lost. The settings are read as they are now: the reader may have changed the day during the run.
    /// </summary>
    /// <param name="handled">The book time this run was for. The next one can have passed already, while this one was queued, written or tried again: then it is due at once.</param>
    /// <param name="tried">The book failed and has a try left: when this try was due. The next is on a later day, unless a book day comes first.</param>
    private async Task<bool> EndAsync(DateTimeOffset handled, DateTimeOffset? tried, Func<Task>? result, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        if (await Mine.ExecuteUpdateAsync(u => u.SetProperty(s => s.LockedUntil, (DateTimeOffset?)null), ct) == 0)
        {
            return false;
        }

        var row = db.BookSettings.Where(s => s.UserId == _userId);
        var settings = await row.AsNoTracking().SingleAsync(ct);
        var zone = await store.ZoneAsync(ct);

        DateTimeOffset? next = BookDay.Next(settings, zone, handled);
        var retrying = false;
        if (tried is { } at && BookDay.NextTry(settings, zone, at, time.GetUtcNow()) is var retry && retry < next)
        {
            (next, retrying) = (retry, true);
        }

        await row.ExecuteUpdateAsync(u => u.SetProperty(s => s.NextAt, next).SetProperty(s => s.Retrying, retrying), ct);
        if (result is not null)
        {
            await result();
        }

        await transaction.CommitAsync(ct);
        return true;
    }

    /// <summary>False when the claim is lost: another run has it, the reader turned the book off, or the account is suspended.</summary>
    private async Task<bool> RenewAsync(CancellationToken ct)
    {
        DateTimeOffset? until = time.GetDbNow() + Lease;
        var renewed = await Mine
            .Where(s => s.Enabled && db.Users.Any(u => u.Id == s.UserId && u.Status == UserStatus.Active))
            .ExecuteUpdateAsync(u => u.SetProperty(s => s.LockedUntil, until), ct);
        if (renewed == 0)
        {
            return false;
        }

        _lease = until.Value;
        return true;
    }

    // Without the lease, and not cancelled: a call that was answered is billed, whatever happens to the book.
    private Task<int> AddCostAsync(Writer writer, AiUsage usage)
    {
        var cost = AiCost.Calculate(writer.Model!, usage);
        return Row(writer.BookId).ExecuteUpdateAsync(
            u => u.SetProperty(b => b.Provider, writer.Provider!.Id)
                .SetProperty(b => b.Model, writer.Model!.Id)
                .SetProperty(b => b.InputTokens, b => b.InputTokens + usage.InputTokens)
                .SetProperty(b => b.OutputTokens, b => b.OutputTokens + usage.OutputTokens)
                .SetProperty(b => b.CacheReadTokens, b => b.CacheReadTokens + usage.CacheReadTokens)
                .SetProperty(b => b.CacheWriteTokens, b => b.CacheWriteTokens + usage.CacheWriteTokens)
                .SetProperty(b => b.CostUsd, b => b.CostUsd + cost),
            CancellationToken.None);
    }

    /// <param name="Stop">No later call of this run would do better.</param>
    private readonly record struct Reply(string? Text, string? Error, bool Stop);

    private sealed record Writer(
        long BookId, string? Error, IAiProvider? Provider = null, AiModel? Model = null, ResolvedApiKey? Key = null);
}

/// <summary>The run no longer has its claim, so it ends without a result.</summary>
internal sealed class ClaimLostException : Exception;
