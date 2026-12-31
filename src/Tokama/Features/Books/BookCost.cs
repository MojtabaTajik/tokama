using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Tokama.Shared.Ai;
using Tokama.Shared.Data;
using Tokama.Shared.Data.Entities;
using Tokama.Shared.Interests;
using Tokama.Shared.Text;

namespace Tokama.Features.Books;

/// <summary>The sentences about what a book costs on the reader's own key and model.</summary>
public sealed class BookCost(TokamaDbContext db, AiRegistry ai)
{
    private const int _books = 3;

    /// <summary>Null without a key, or with a model that no enabled provider has: then no figure is shown.</summary>
    public async Task<string?> SentenceAsync(IReadOnlyCollection<BookPiece> pieces, int minimum, CancellationToken ct)
    {
        var key = await db.ApiKeys.Select(k => new { k.Provider, k.Model }).SingleOrDefaultAsync(ct);
        var model = key is null ? null : ai.Find(key.Provider)?.Models.FirstOrDefault(m => m.Enabled && m.Id == key.Model);
        if (model is null)
        {
            return null;
        }

        var interests = await db.CurrentInterestsAsync(ct);
        var (low, high) = BookEstimate.Of(pieces, minimum, interests?.Length ?? 0, model);
        return $"A book costs an estimated {Dollars.Cents(low)} to {Dollars.Cents(high)} on your API key.";
    }

    /// <summary>What the reader's newest ready books cost, and what that comes to a month. Null before the first one.</summary>
    public async Task<string?> SpentAsync(CancellationToken ct)
    {
        var costs = await db.Books.Where(b => b.Status == BookStatus.Ready)
            .OrderByDescending(b => b.Id)
            .Take(_books)
            .Select(b => b.CostUsd)
            .ToListAsync(ct);
        if (costs.Count == 0)
        {
            return null;
        }

        var each = costs.Average();
        var text = costs.Count == 1
            ? $"Your first book cost {Dollars.AboutCents(each)} on your API key."
            : $"Your last {costs.Count} books cost {Dollars.AboutCents(each)} each on your API key.";

        // One book a week is 30/7 books in 30 days.
        var month = each * 30 / 7;
        var whole = month < 1
            ? "less than $1"
            : "about $" + Math.Round(month, MidpointRounding.AwayFromZero).ToString("0", CultureInfo.InvariantCulture);
        return $"{text} That is {whole} a month.";
    }
}
