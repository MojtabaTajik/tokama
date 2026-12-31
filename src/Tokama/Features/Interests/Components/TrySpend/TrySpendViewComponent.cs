using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Tokama.Shared.Data;
using Tokama.Shared.Text;

namespace Tokama.Features.Interests.Components.TrySpend;

/// <summary>What the tries of changed interests cost this month and last, on <c>/settings/api-key</c>.</summary>
public sealed class TrySpendViewComponent(TokamaDbContext db, TimeProvider time) : ViewComponent
{
    public async Task<IViewComponentResult> InvokeAsync()
    {
        var now = time.GetUtcNow();
        var monthStart = new DateTimeOffset(now.UtcDateTime.Year, now.UtcDateTime.Month, 1, 0, 0, 0, TimeSpan.Zero);
        var before = monthStart.AddMonths(-1);
        var spent = await (
            from t in db.InterestTries
            where t.CalledAt >= before
            group t.CostUsd by t.CalledAt >= monthStart into month
            select new { Current = month.Key, Sum = month.Sum() }).ToListAsync(HttpContext.RequestAborted);

        var line = MonthSpend.Line(
            "Trying changed interests cost", spent.Where(m => m.Current == true).Sum(m => m.Sum),
            spent.Where(m => m.Current != true).Sum(m => m.Sum), now);
        return line is null ? Content(string.Empty) : View("/Features/Interests/Components/TrySpend/Default.cshtml", line);
    }
}
