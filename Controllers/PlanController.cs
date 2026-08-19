using BudgetApp.Data;
using BudgetApp.Models;
using BudgetApp.Services;
using BudgetApp.ViewModels;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace BudgetApp.Controllers;

[Authorize]
public sealed class PlanController(BudgetDbContext db, SpendingService spending, CurrentUserService currentUser) : Controller
{
    // Built-in categories available to plan against (Uncategorized and Income are handled separately —
    // Uncategorized isn't something you plan for, Income has its own "Planned Income" field above).
    private static readonly IReadOnlyList<(ExpenseCategory Cat, string Name, string Color)> BuiltIns =
    [
        (ExpenseCategory.Uncategorized, "Uncategorized", "#94A3B8"),
        (ExpenseCategory.Mortgage,      "Mortgage",      "#5B6EF7"),
        (ExpenseCategory.Utilities,     "Utilities",     "#14B8A6"),
        (ExpenseCategory.Water,         "Water",         "#06B6D4"),
        (ExpenseCategory.Insurance,     "Insurance",     "#F59E0B"),
        (ExpenseCategory.Groceries,     "Groceries",     "#10B981"),
        (ExpenseCategory.Dining,        "Dining",        "#F97316"),
        (ExpenseCategory.Transport,     "Transport",     "#8B5CF6"),
        (ExpenseCategory.Healthcare,    "Healthcare",    "#EF4444"),
        (ExpenseCategory.Subscriptions, "Subscriptions", "#6366F1"),
        (ExpenseCategory.Savings,       "Savings",       "#059669"),
        (ExpenseCategory.ChaseCredit,       "Chase Credit",           "#1A56DB"),
        (ExpenseCategory.TexansCreditUnion, "Texans Credit Union",    "#0E9F6E"),
        (ExpenseCategory.NebraskaFurnitureMart, "Nebraska Furniture Mart", "#B45309"),
        (ExpenseCategory.Other,         "Other",         "#64748B"),
    ];

    [HttpGet]
    public async Task<IActionResult> Index(string? ym, CancellationToken ct)
    {
        var userId = currentUser.UserId;
        var month  = MonthHelper.ParseMonth(ym);
        var hids   = await currentUser.GetHouseholdUserIdsAsync(db, ct).ConfigureAwait(false);

        var userCats = await db.UserCategories
            .Where(c => c.UserId == userId)
            .OrderBy(c => c.SortOrder).ThenBy(c => c.Name)
            .AsNoTracking().ToListAsync(ct).ConfigureAwait(false);
        var userCatMap = userCats.ToDictionary(c => c.Id);

        string ResolveName(int catId) =>
            catId >= 100 && userCatMap.TryGetValue(catId, out var uc) ? uc.Name
                : BuiltIns.FirstOrDefault(b => (int)b.Cat == catId).Name ?? catId.ToString();
        string ResolveColor(int catId) =>
            catId >= 100 && userCatMap.TryGetValue(catId, out var uc) ? uc.Color
                : BuiltIns.FirstOrDefault(b => (int)b.Cat == catId).Color ?? "#94A3B8";

        var goals = await db.BudgetGoals
            .Where(g => g.UserId == userId && g.Month == month)
            .AsNoTracking().ToListAsync(ct).ConfigureAwait(false);
        var plannedIncome = goals.FirstOrDefault(g => g.Category == (int)ExpenseCategory.Income)?.MonthlyLimit ?? 0m;
        var goalMap = goals.Where(g => g.Category != (int)ExpenseCategory.Income).ToDictionary(g => g.Category, g => g.MonthlyLimit);

        var actualVm = await spending.GetMonthAsync(month, hids, ct).ConfigureAwait(false);
        var actualIncome = actualVm.CategoryTotals.FirstOrDefault(c => c.Category == ExpenseCategory.Income)?.Amount ?? 0m;
        var actualMap = actualVm.CategoryTotals
            .Where(c => c.Category != ExpenseCategory.Income)
            .ToDictionary(c => (int)c.Category, c => c.Amount);

        var rowCategoryIds = goalMap.Keys.Concat(actualMap.Keys).Distinct().ToList();
        var categoryPlans = rowCategoryIds
            .Select(id => new PlanCategoryRow
            {
                Category = id,
                Name     = ResolveName(id),
                Color    = ResolveColor(id),
                Planned  = goalMap.GetValueOrDefault(id),
                Actual   = actualMap.GetValueOrDefault(id)
            })
            .OrderByDescending(r => r.Planned)
            .ThenByDescending(r => r.Actual)
            .ToList();

        var availableCategories = BuiltIns.Select(b => new PlanCategoryOption((int)b.Cat, b.Name, b.Color))
            .Concat(userCats.Select(c => new PlanCategoryOption(c.Id, c.Name, c.Color)))
            .ToList();

        var daysInMonth = DateTime.DaysInMonth(month.Year, month.Month);
        var bills = await db.BillAlerts
            .Where(b => hids.Contains(b.UserId) && b.IsActive)
            .Include(b => b.Payments.Where(p => p.Month == month))
            .OrderBy(b => b.DayOfMonth == 31 ? 32 : b.DayOfMonth)
            .AsNoTracking().ToListAsync(ct).ConfigureAwait(false);

        var billRows = bills.Select(b =>
        {
            var payment = b.Payments.FirstOrDefault(p => p.Month == month);
            return new PlanBillRow
            {
                Id           = b.Id,
                Name         = b.Name,
                Amount       = b.Amount,
                DayOfMonth   = Math.Min(b.DayOfMonth, daysInMonth),
                IsEndOfMonth = b.DayOfMonth >= 31,
                IsPaid       = payment is not null,
                PaidAmount   = payment?.Amount
            };
        }).ToList();

        var hasPrevPlan = await db.BudgetGoals
            .AnyAsync(g => g.UserId == userId && g.Month == month.AddMonths(-1), ct).ConfigureAwait(false);

        var vm = new PlanVm
        {
            MonthYm              = MonthHelper.FormatYm(month),
            MonthLabel           = month.ToString("MMMM yyyy"),
            PlannedIncome        = plannedIncome,
            ActualIncome         = actualIncome,
            CategoryPlans        = categoryPlans,
            Bills                = billRows,
            HasPreviousMonthPlan = hasPrevPlan,
            HasAnyPlan           = plannedIncome > 0 || goalMap.Count > 0,
            AvailableCategories  = availableCategories
        };
        return View(vm);
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Upsert(int category, decimal limit, string? ym, CancellationToken ct)
    {
        var userId = currentUser.UserId;
        var month  = MonthHelper.ParseMonth(ym);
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

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return RedirectToAction(nameof(Index), new { ym });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> CopyPrevious(string? ym, CancellationToken ct)
    {
        var userId    = currentUser.UserId;
        var month     = MonthHelper.ParseMonth(ym);
        var prevMonth = month.AddMonths(-1);

        var existingCats = await db.BudgetGoals
            .Where(g => g.UserId == userId && g.Month == month)
            .Select(g => g.Category)
            .ToListAsync(ct).ConfigureAwait(false);

        var prevGoals = await db.BudgetGoals
            .Where(g => g.UserId == userId && g.Month == prevMonth && !existingCats.Contains(g.Category))
            .AsNoTracking().ToListAsync(ct).ConfigureAwait(false);

        foreach (var g in prevGoals)
        {
            db.BudgetGoals.Add(new BudgetGoal
            {
                UserId       = userId,
                Category     = g.Category,
                Month        = month,
                MonthlyLimit = g.MonthlyLimit,
                CreatedUtc   = DateTime.UtcNow
            });
        }

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return RedirectToAction(nameof(Index), new { ym });
    }
}
