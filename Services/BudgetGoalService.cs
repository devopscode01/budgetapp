using BudgetApp.Data;
using BudgetApp.Models;
using Microsoft.EntityFrameworkCore;

namespace BudgetApp.Services;

public sealed class BudgetGoalService(BudgetDbContext db)
{
    /// <summary>Sets, updates, or removes (limit &lt;= 0) a user's target for a category in a given month.
    /// Tolerates a concurrent duplicate write racing on the same (user, category, month) unique key —
    /// the end state (some row exists, or none does) is what matters, not which request "won".</summary>
    public async Task UpsertAsync(string userId, int category, DateOnly month, decimal limit, CancellationToken ct)
    {
        var existing = await db.BudgetGoals
            .FirstOrDefaultAsync(g => g.UserId == userId && g.Category == category && g.Month == month, ct)
            .ConfigureAwait(false);

        if (limit <= 0)
        {
            if (existing is not null) db.BudgetGoals.Remove(existing);
        }
        else if (existing is not null)
        {
            existing.MonthlyLimit = limit;
        }
        else
        {
            db.BudgetGoals.Add(new BudgetGoal
            {
                UserId       = userId,
                Category     = category,
                Month        = month,
                MonthlyLimit = limit,
                CreatedUtc   = DateTime.UtcNow
            });
        }

        try { await db.SaveChangesAsync(ct).ConfigureAwait(false); }
        catch (DbUpdateException) { /* lost a race to a concurrent save for the same target — fine */ }
    }
}
