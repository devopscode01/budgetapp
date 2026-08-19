namespace BudgetApp.ViewModels;

public sealed record PlanCategoryOption(int Id, string Name, string Color);

public sealed class PlanCategoryRow
{
    public int Category { get; init; }
    public string Name { get; init; } = "";
    public string Color { get; init; } = "";
    public decimal Planned { get; init; }
    public decimal Actual { get; init; }
}

public sealed class PlanBillRow
{
    public int Id { get; init; }
    public string Name { get; init; } = "";
    public decimal? Amount { get; init; }
    public int DayOfMonth { get; init; }
    public bool IsEndOfMonth { get; init; }
    public bool IsPaid { get; init; }
    public decimal? PaidAmount { get; init; }
}

public sealed class PlanVm
{
    public string MonthYm { get; init; } = "";
    public string MonthLabel { get; init; } = "";
    public decimal PlannedIncome { get; init; }
    public decimal ActualIncome { get; init; }
    public IReadOnlyList<PlanCategoryRow> CategoryPlans { get; init; } = [];
    public IReadOnlyList<PlanBillRow> Bills { get; init; } = [];
    public bool HasPreviousMonthPlan { get; init; }
    public bool HasAnyPlan { get; init; }
    public IReadOnlyList<PlanCategoryOption> AvailableCategories { get; init; } = [];

    public decimal TotalPlannedExpenses => CategoryPlans.Sum(c => c.Planned);
    public decimal TotalActualExpenses => CategoryPlans.Sum(c => c.Actual);
    public decimal TotalBillsForecast => Bills.Sum(b => b.Amount ?? 0);
    public decimal PlannedLeftover => PlannedIncome - TotalPlannedExpenses;
}
