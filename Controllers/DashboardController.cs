using BudgetApp.Data;
using BudgetApp.Models;
using BudgetApp.Services;
using BudgetApp.ViewModels;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace BudgetApp.Controllers;

[Authorize]
public sealed class DashboardController(SpendingService spending, CurrentUserService currentUser, BudgetDbContext db) : Controller
{
    [HttpGet]
    public async Task<IActionResult> Index(string? ym, CancellationToken ct)
    {
        var householdIds = await currentUser.GetHouseholdUserIdsAsync(db, ct).ConfigureAwait(false);
        var userId       = currentUser.UserId;
        var month        = MonthHelper.ParseMonth(ym);
        var available    = await spending.GetAvailableMonthsAsync(householdIds, ct).ConfigureAwait(false);
        var current      = await spending.GetMonthAsync(month, householdIds, ct).ConfigureAwait(false);

        // Previous month for deltas
        var prevMonth = month.AddMonths(-1);
        var prev      = await spending.GetMonthAsync(prevMonth, householdIds, ct).ConfigureAwait(false);

        // 6-month trend
        var trend = await spending.GetMonthlyTrendAsync(month, 6, householdIds, ct).ConfigureAwait(false);

        // Budget goals for this month
        var goals = await db.BudgetGoals
            .Where(g => g.UserId == userId && g.Month == month)
            .AsNoTracking()
            .ToListAsync(ct).ConfigureAwait(false);

        // Cash flow forecast: project full-month spend from daily rate
        var today       = DateOnly.FromDateTime(DateTime.Today);
        var daysInMonth = DateTime.DaysInMonth(month.Year, month.Month);
        var isCurrentMonth = month.Month == today.Month && month.Year == today.Year;
        var daysPassed  = isCurrentMonth ? today.Day : daysInMonth;

        decimal? forecast = null;
        if ((current.TotalIncome > 0 || current.TotalSpend > 0) && daysPassed > 0)
        {
            var dailyRate      = current.TotalSpend / daysPassed;
            var projectedSpend = dailyRate * daysInMonth;
            forecast = current.TotalIncome - projectedSpend;
        }

        // Daily cumulative spending pace vs monthly target (planned expense goals if set, else income)
        var expenseGoalsTotal = goals
            .Where(g => ((Models.ExpenseCategory)g.Category).IsSpending())
            .Sum(g => g.MonthlyLimit);
        var paceTarget = expenseGoalsTotal > 0 ? expenseGoalsTotal : current.TotalIncome;

        var dailySpendByDay = new decimal[daysInMonth + 1];
        foreach (var tx in current.Transactions.Where(t => t.Category.IsSpending()))
        {
            if (tx.PostedDate.Day >= 1 && tx.PostedDate.Day <= daysInMonth)
                dailySpendByDay[tx.PostedDate.Day] += tx.Amount;
        }
        // Manual expenses don't carry a day-of-month, so include them on day 1 of the month
        var manualSpendTotal = current.ManualExpenses
            .Where(m => m.Category.IsSpending())
            .Sum(m => m.Amount);
        dailySpendByDay[1] += manualSpendTotal;

        var dailyPace = new List<DailyPacePoint>(daysInMonth);
        decimal running = 0m;
        decimal? paceDelta = null;
        for (var day = 1; day <= daysInMonth; day++)
        {
            running += dailySpendByDay[day];
            var ideal = paceTarget > 0 ? Math.Round(paceTarget * day / daysInMonth, 2) : 0m;
            decimal? actual = day <= daysPassed ? running : null;
            dailyPace.Add(new DailyPacePoint(day, actual, ideal));
            if (day == daysPassed && paceTarget > 0)
                paceDelta = ideal - running;
        }

        // Recurring charges & subscriptions across recent months
        var recurring = await spending.GetRecurringChargesAsync(month, householdIds, ct).ConfigureAwait(false);

        // Recent months for "Recent Months" section (exclude current)
        var recentMonths = available
            .Select(MonthHelper.ParseMonth)
            .Where(m => m < month)
            .Take(2)
            .ToList();

        var recent = new List<MonthSpendingVm>();
        foreach (var m in recentMonths)
            recent.Add(await spending.GetMonthAsync(m, householdIds, ct).ConfigureAwait(false));

        var vm = new DashboardVm
        {
            MonthYm          = MonthHelper.FormatYm(month),
            MonthLabel       = month.ToString("MMMM yyyy"),
            Current          = current,
            PrevMonth        = prev,
            Recent           = recent,
            AvailableMonths  = available,
            BudgetGoals      = goals,
            MonthlyTrend     = trend,
            CashFlowForecast = forecast,
            IsFirstMonth     = !available.Any(a => MonthHelper.ParseMonth(a) < month),
            DailyPace        = dailyPace,
            PaceDelta        = paceDelta,
            PaceTarget       = paceTarget,
            RecurringCharges = recurring
        };
        ViewBag.UserCategories = await db.UserCategories
            .Where(c => householdIds.Contains(c.UserId))
            .OrderBy(c => c.SortOrder).ThenBy(c => c.Name)
            .AsNoTracking()
            .ToListAsync(ct).ConfigureAwait(false);
        return View(vm);
    }
}
