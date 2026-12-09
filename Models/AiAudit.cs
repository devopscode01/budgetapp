namespace BudgetApp.Models;

/// <summary>Audit log of every create/update/delete performed by the AI Budget Assistant, supporting 1-click Undo.</summary>
public sealed class AiActionLog
{
    public int Id { get; set; }

    public string UserId { get; set; } = string.Empty;

    public string ActionType { get; set; } = string.Empty;

    public string EntityType { get; set; } = string.Empty;

    public int EntityId { get; set; }

    public string Summary { get; set; } = string.Empty;

    public string? BeforeJson { get; set; }

    public string? AfterJson { get; set; }

    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;

    public bool IsUndone { get; set; }

    public DateTime? UndoneUtc { get; set; }
}

/// <summary>User-verified correction or preference saved into the AI assistant's persistent household context.</summary>
public sealed class AiMemory
{
    public int Id { get; set; }

    public string UserId { get; set; } = string.Empty;

    public string HouseholdId { get; set; } = string.Empty;

    public string Note { get; set; } = string.Empty;

    public string? SourceQuestion { get; set; }

    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
}
