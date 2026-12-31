using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Tokama.Shared.Data;
using Tokama.Shared.Text;

namespace Tokama.Features.Interests.Components.TrySpend;

/// <summary>What the tries of changed interests and the suggested changes cost this month and last, on <c>/settings/api-key</c>.</summary>
public sealed class TrySpendViewComponent(TokamaDbContext db, TimeProvider time) : ViewComponent
{
    public async Task<IViewComponentResult> InvokeAsync()
    {
        var now = time.GetUtcNow();
        var monthStart = new DateTimeOffset(now.UtcDateTime.Year, now.UtcDateTime.Month, 1, 0, 0, 0, TimeSpan.Zero);
        var before = monthStart.AddMonths(-1);
        var tried = await db.InterestTries
            .Where(t => t.CalledAt >= before)
            .Select(t => new { t.CalledAt, t.CostUsd })
            .ToListAsync(HttpContext.RequestAborted);
        var asked = await db.InterestSuggestions
            .Where(s => s.CalledAt >= before)
            .Select(s => new { s.CalledAt, s.CostUsd })
            .ToListAsync(HttpContext.RequestAborted);

        var spent = tried.Concat(asked).ToList();
        var line = MonthSpend.Line(
            asked.Exists(a => a.CostUsd > 0)
                ? "Trying and suggesting changes to your interests cost"
                : "Trying changed interests cost",
            spent.Where(c => c.CalledAt >= monthStart).Sum(c => c.CostUsd),
            spent.Where(c => c.CalledAt < monthStart).Sum(c => c.CostUsd), now);
        return line is null ? Content(string.Empty) : View("/Features/Interests/Components/TrySpend/Default.cshtml", line);
    }
}
