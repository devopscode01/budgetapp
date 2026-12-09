namespace BudgetApp.Models;

/// <summary>
/// User-defined rule that matches a bank transaction description by keyword,
/// assigns a category (built-in or custom UserCategory >= 100), and optionally renames it with a clean Alias.
/// </summary>
public sealed class MerchantRule
{
    public int Id { get; set; }

    public string UserId { get; set; } = string.Empty;

    /// <summary>Case-insensitive substring matched against ParsedTransaction.Description (e.g. "metro", "mustang").</summary>
    public string Keyword { get; set; } = string.Empty;

    /// <summary>Optional clean display name (e.g. "Phone Bill (MetroPCS)", "Water (Mustang)").</summary>
    public string? Alias { get; set; }

    /// <summary>Target ExpenseCategory int (0–16 built-in, or >= 100 custom UserCategory.Id).</summary>
    public int Category { get; set; }
}
