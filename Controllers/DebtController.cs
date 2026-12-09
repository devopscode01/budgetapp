using BudgetApp.Data;
using BudgetApp.Models;
using BudgetApp.Services;
using BudgetApp.ViewModels;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace BudgetApp.Controllers;

[Authorize]
public sealed class DebtController(BudgetDbContext db, CurrentUserService currentUser) : Controller
{
    [HttpGet]
    public async Task<IActionResult> Index(CancellationToken ct)
    {
        var householdIds = await currentUser.GetHouseholdUserIdsAsync(db, ct).ConfigureAwait(false);
        var debts = await db.Debts
            .Where(d => householdIds.Contains(d.UserId))
            .OrderBy(d => d.IsActive ? 0 : 1)
            .ThenBy(d => d.Type)
            .ThenBy(d => d.CreditorName)
            .AsNoTracking()
            .ToListAsync(ct).ConfigureAwait(false);

        var active = debts.Where(d => d.IsActive).ToList();
        var vm = new DebtVm
        {
            ActiveDebts = active,
            PaidOffDebts = debts.Where(d => !d.IsActive).ToList(),
            TotalBalance = active.Sum(d => d.Balance),
            TotalMinPayment = active.Sum(d => d.MinimumPayment)
        };
        return View(vm);
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Add(
        [FromForm] string creditorName,
        [FromForm] DebtType type,
        [FromForm] decimal balance,
        [FromForm] decimal minimumPayment,
        [FromForm] decimal interestRate,
        [FromForm] string? dueDate,
        [FromForm] string? notes,
        CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(creditorName))
        {
            DateOnly? due = DateOnly.TryParse(dueDate, out var d) ? d : null;
            var cleanBalance = Math.Max(0m, balance);
            db.Debts.Add(new Debt
            {
                UserId = currentUser.UserId,
                CreditorName = creditorName.Trim(),
                Type = type,
                Balance = cleanBalance,
                MinimumPayment = Math.Max(0m, minimumPayment),
                InterestRate = Math.Max(0m, interestRate),
                DueDate = due,
                Notes = notes?.Trim() ?? "",
                IsActive = cleanBalance > 0m,
                UpdatedUtc = DateTime.UtcNow,
                AddedByName = currentUser.DisplayName
            });
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            TempData["DebtMsg"] = $"Added {creditorName.Trim()}.";
        }
        return RedirectToAction(nameof(Index));
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Update(
        int id,
        [FromForm] string? creditorName,
        [FromForm] DebtType? type,
        [FromForm] decimal balance,
        [FromForm] decimal minimumPayment,
        [FromForm] decimal interestRate,
        [FromForm] string? dueDate,
        [FromForm] string? notes,
        CancellationToken ct)
    {
        var householdIds = await currentUser.GetHouseholdUserIdsAsync(db, ct).ConfigureAwait(false);
        var debt = await db.Debts
            .FirstOrDefaultAsync(d => d.Id == id && householdIds.Contains(d.UserId), ct)
            .ConfigureAwait(false);
        if (debt is not null)
        {
            if (!string.IsNullOrWhiteSpace(creditorName))
                debt.CreditorName = creditorName.Trim();
            if (type.HasValue)
                debt.Type = type.Value;
            debt.Balance = Math.Max(0m, balance);
            debt.MinimumPayment = Math.Max(0m, minimumPayment);
            debt.InterestRate = Math.Max(0m, interestRate);
            debt.DueDate = DateOnly.TryParse(dueDate, out var d) ? d : null;
            debt.Notes = notes?.Trim() ?? "";
            debt.IsActive = debt.Balance > 0m;
            debt.UpdatedUtc = DateTime.UtcNow;
            await db.SaveChangesAsync(ct).ConfigureAwait(false);

            TempData["DebtMsg"] = debt.IsActive
                ? $"Updated {debt.CreditorName} (balance: {debt.Balance:C2})."
                : $"Updated {debt.CreditorName} — balance is $0, marked as paid off.";
        }
        return RedirectToAction(nameof(Index));
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> LogPayment(
        int id,
        [FromForm] decimal paymentAmount,
        CancellationToken ct)
    {
        if (paymentAmount <= 0m)
            return RedirectToAction(nameof(Index));

        var householdIds = await currentUser.GetHouseholdUserIdsAsync(db, ct).ConfigureAwait(false);
        var debt = await db.Debts
            .FirstOrDefaultAsync(d => d.Id == id && householdIds.Contains(d.UserId), ct)
            .ConfigureAwait(false);
        if (debt is not null)
        {
            debt.Balance = Math.Max(0m, debt.Balance - paymentAmount);
            if (debt.Balance == 0m)
                debt.IsActive = false;
            debt.UpdatedUtc = DateTime.UtcNow;
            await db.SaveChangesAsync(ct).ConfigureAwait(false);

            TempData["DebtMsg"] = debt.Balance == 0m
                ? $"Logged {paymentAmount:C2} payment — {debt.CreditorName} is now paid off!"
                : $"Logged {paymentAmount:C2} payment on {debt.CreditorName} ({debt.Balance:C2} remaining).";
        }
        return RedirectToAction(nameof(Index));
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> MarkPaid(int id, CancellationToken ct)
    {
        var householdIds = await currentUser.GetHouseholdUserIdsAsync(db, ct).ConfigureAwait(false);
        var debt = await db.Debts
            .FirstOrDefaultAsync(d => d.Id == id && householdIds.Contains(d.UserId), ct)
            .ConfigureAwait(false);
        if (debt is not null)
        {
            debt.IsActive = false;
            debt.Balance = 0;
            debt.UpdatedUtc = DateTime.UtcNow;
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            TempData["DebtMsg"] = $"Marked {debt.CreditorName} as paid off!";
        }
        return RedirectToAction(nameof(Index));
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Reopen(int id, [FromForm] decimal? newBalance, CancellationToken ct)
    {
        var householdIds = await currentUser.GetHouseholdUserIdsAsync(db, ct).ConfigureAwait(false);
        var debt = await db.Debts
            .FirstOrDefaultAsync(d => d.Id == id && householdIds.Contains(d.UserId), ct)
            .ConfigureAwait(false);
        if (debt is not null)
        {
            debt.IsActive = true;
            if (newBalance.HasValue && newBalance.Value > 0m)
                debt.Balance = newBalance.Value;
            debt.UpdatedUtc = DateTime.UtcNow;
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            TempData["DebtMsg"] = $"Reopened {debt.CreditorName} as an active debt.";
        }
        return RedirectToAction(nameof(Index));
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Delete(int id, CancellationToken ct)
    {
        var householdIds = await currentUser.GetHouseholdUserIdsAsync(db, ct).ConfigureAwait(false);
        var debt = await db.Debts
            .FirstOrDefaultAsync(d => d.Id == id && householdIds.Contains(d.UserId), ct)
            .ConfigureAwait(false);
        if (debt is not null)
        {
            var name = debt.CreditorName;
            db.Debts.Remove(debt);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            TempData["DebtMsg"] = $"Deleted {name}.";
        }
        return RedirectToAction(nameof(Index));
    }
}
