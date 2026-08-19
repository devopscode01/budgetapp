using BudgetApp.Services;
using BudgetApp.ViewModels;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace BudgetApp.Controllers;

[Authorize]
public sealed class BudgetGoalController(CurrentUserService currentUser, BudgetGoalService goals) : Controller
{
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Upsert(int category, decimal limit, string? ym, CancellationToken ct)
    {
        var month = MonthHelper.ParseMonth(ym);
        await goals.UpsertAsync(currentUser.UserId, category, month, limit, ct).ConfigureAwait(false);
        return RedirectToAction("Index", "Dashboard", new { ym });
    }
}
