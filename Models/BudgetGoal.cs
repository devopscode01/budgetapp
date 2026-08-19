namespace BudgetApp.Models;

/// <summary>Monthly spending limit for a category, scoped to a specific month. Drives dashboard progress bars,
/// over-budget alerts, and the monthly Plan view. Category == Income doubles as "planned income" for that month.</summary>
public sealed class BudgetGoal
{
    public int Id { get; set; }
    public string UserId { get; set; } = "";
    /// <summary>ExpenseCategory enum value (int), including user categories ≥ 100.</summary>
    public int Category { get; set; }
    public decimal MonthlyLimit { get; set; }
    /// <summary>First-of-month this target applies to.</summary>
    public DateOnly Month { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
}
