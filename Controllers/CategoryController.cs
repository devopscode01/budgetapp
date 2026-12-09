using BudgetApp.Data;
using BudgetApp.Models;
using BudgetApp.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace BudgetApp.Controllers;

[Authorize]
public sealed class CategoryController(
    BudgetDbContext db,
    CurrentUserService currentUser,
    AiClassificationService aiClassify) : Controller
{
    private static readonly IReadOnlyList<(int Id, string Name, string Color)> BuiltIns =
    [
        (0,  "Uncategorized",          "#94A3B8"),
        (1,  "Utilities",              "#14B8A6"),
        (2,  "Insurance",              "#F59E0B"),
        (3,  "Water",                  "#06B6D4"),
        (4,  "Subscriptions",          "#6366F1"),
        (5,  "Mortgage",               "#5B6EF7"),
        (6,  "Groceries",              "#10B981"),
        (7,  "Dining",                 "#F97316"),
        (8,  "Transport",              "#8B5CF6"),
        (9,  "Healthcare",             "#EF4444"),
        (10, "Other",                  "#64748B"),
        (11, "Income",                 "#22C55E"),
        (12, "Savings",                "#059669"),
        (13, "Chase Credit",           "#1A56DB"),
        (14, "Texans Credit Union",    "#0E9F6E"),
        (15, "Nebraska Furniture Mart","#B45309"),
        (16, "Transfer",               "#64748B"),
        (17, "Investments",            "#0EA5E9"),
    ];

    [HttpGet]
    public async Task<IActionResult> Index(CancellationToken ct)
    {
        var householdIds = await currentUser.GetHouseholdUserIdsAsync(db, ct).ConfigureAwait(false);
        var userCats = await db.UserCategories
            .Where(c => c.UserId == currentUser.UserId)
            .OrderBy(c => c.SortOrder).ThenBy(c => c.Name)
            .AsNoTracking()
            .ToListAsync(ct).ConfigureAwait(false);

        var rules = await db.MerchantRules
            .Where(r => householdIds.Contains(r.UserId))
            .OrderBy(r => r.Keyword)
            .AsNoTracking()
            .ToListAsync(ct).ConfigureAwait(false);

        var uncategorizedCount = await db.ParsedTransactions
            .CountAsync(t => householdIds.Contains(t.UserId) && !t.IsSplit && !t.CategoryOverridden &&
                             (t.Category == ExpenseCategory.Uncategorized || t.Category == ExpenseCategory.Other), ct)
            .ConfigureAwait(false);

        ViewBag.BuiltIns = BuiltIns;
        ViewBag.MerchantRules = rules;
        ViewBag.UncategorizedCount = uncategorizedCount;
        return View(userCats);
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Create(
        [FromForm] string name,
        [FromForm] string? color,
        [FromForm] string? keywords,
        [FromForm] int sortOrder,
        CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(name))
        {
            db.UserCategories.Add(new UserCategory
            {
                UserId    = currentUser.UserId,
                Name      = name.Trim(),
                Color     = string.IsNullOrWhiteSpace(color) ? "#6366F1" : color.Trim(),
                Keywords  = keywords?.Trim() ?? "",
                SortOrder = sortOrder
            });
            await db.SaveChangesAsync(ct).ConfigureAwait(false);

            var householdIds = await currentUser.GetHouseholdUserIdsAsync(db, ct).ConfigureAwait(false);
            var applied = await aiClassify.ApplyRulesToExistingAsync(currentUser.UserId, householdIds, ct).ConfigureAwait(false);
            TempData["CatMsg"] = applied.TransactionsUpdated > 0
                ? $"Created \"{name.Trim()}\" and updated {applied.TransactionsUpdated} existing transaction(s)."
                : $"Created \"{name.Trim()}\".";
            TempData["CatOk"] = true;
        }
        return RedirectToAction(nameof(Index));
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Edit(
        int id,
        [FromForm] string? name,
        [FromForm] string? color,
        [FromForm] string? keywords,
        [FromForm] int sortOrder,
        CancellationToken ct)
    {
        if (id < 100) return BadRequest();
        var cat = await db.UserCategories
            .FirstOrDefaultAsync(c => c.Id == id && c.UserId == currentUser.UserId, ct).ConfigureAwait(false);
        if (cat is null) return NotFound();

        if (!string.IsNullOrWhiteSpace(name)) cat.Name = name.Trim();
        if (!string.IsNullOrWhiteSpace(color)) cat.Color = color.Trim();
        cat.Keywords  = keywords?.Trim() ?? "";
        cat.SortOrder = sortOrder;

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return RedirectToAction(nameof(Index));
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Delete(int id, CancellationToken ct)
    {
        if (id < 100) return BadRequest();
        var cat = await db.UserCategories
            .FirstOrDefaultAsync(c => c.Id == id && c.UserId == currentUser.UserId, ct).ConfigureAwait(false);
        if (cat is not null)
        {
            db.UserCategories.Remove(cat);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }
        return RedirectToAction(nameof(Index));
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> AddRule(
        [FromForm] string keyword,
        [FromForm] string? alias,
        [FromForm] int category,
        CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(keyword))
        {
            db.MerchantRules.Add(new MerchantRule
            {
                UserId   = currentUser.UserId,
                Keyword  = keyword.Trim(),
                Alias    = string.IsNullOrWhiteSpace(alias) ? null : alias.Trim(),
                Category = category
            });
            await db.SaveChangesAsync(ct).ConfigureAwait(false);

            var householdIds = await currentUser.GetHouseholdUserIdsAsync(db, ct).ConfigureAwait(false);
            var res = await aiClassify.ApplyRulesToExistingAsync(currentUser.UserId, householdIds, ct).ConfigureAwait(false);
            TempData["CatMsg"] = res.TransactionsUpdated > 0
                ? $"Saved rule for \"{keyword.Trim()}\" and updated {res.TransactionsUpdated} existing transaction(s)."
                : $"Saved rule for \"{keyword.Trim()}\". It will apply to future syncs too.";
            TempData["CatOk"] = true;
        }
        return RedirectToAction(nameof(Index));
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> DeleteRule(int id, CancellationToken ct)
    {
        var householdIds = await currentUser.GetHouseholdUserIdsAsync(db, ct).ConfigureAwait(false);
        var rule = await db.MerchantRules
            .FirstOrDefaultAsync(r => r.Id == id && householdIds.Contains(r.UserId), ct).ConfigureAwait(false);
        if (rule is not null)
        {
            db.MerchantRules.Remove(rule);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            TempData["CatMsg"] = $"Deleted rule for \"{rule.Keyword}\".";
            TempData["CatOk"] = true;
        }
        return RedirectToAction(nameof(Index));
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> ApplyRules(CancellationToken ct)
    {
        var householdIds = await currentUser.GetHouseholdUserIdsAsync(db, ct).ConfigureAwait(false);
        var res = await aiClassify.ApplyRulesToExistingAsync(currentUser.UserId, householdIds, ct).ConfigureAwait(false);
        TempData["CatMsg"] = res.TransactionsUpdated > 0
            ? $"Applied rules: updated {res.TransactionsUpdated} transaction(s) ({res.AliasesApplied} renamed)."
            : "All existing transactions already match your current rules.";
        TempData["CatOk"] = true;
        return RedirectToAction(nameof(Index));
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> AiClassify(CancellationToken ct)
    {
        var householdIds = await currentUser.GetHouseholdUserIdsAsync(db, ct).ConfigureAwait(false);
        var res = await aiClassify.AutoClassifyWithAiAsync(currentUser.UserId, householdIds, null, ct).ConfigureAwait(false);
        TempData["CatMsg"] = res.Message;
        TempData["CatOk"] = res.Success;
        return RedirectToAction(nameof(Index));
    }
}
