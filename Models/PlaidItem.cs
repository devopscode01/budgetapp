namespace BudgetApp.Models;

/// <summary>A user's connected bank institution in Plaid (e.g. Chase or Bank of America).</summary>
public sealed class PlaidItem
{
    public int Id { get; set; }

    public string UserId { get; set; } = string.Empty;

    public string ItemId { get; set; } = string.Empty;

    public string InstitutionId { get; set; } = string.Empty;

    public string InstitutionName { get; set; } = string.Empty;

    /// <summary>Human-readable summary of linked accounts (e.g. "Sapphire (••4690), Checking (••1234)").</summary>
    public string AccountsSummary { get; set; } = string.Empty;

    /// <summary>Plaid access_token encrypted at rest with ASP.NET Core IDataProtector.</summary>
    public string ProtectedAccessToken { get; set; } = string.Empty;

    /// <summary>Cursor returned by /transactions/sync for incremental daily updates.</summary>
    public string? Cursor { get; set; }

    public DateTime ConnectedUtc { get; set; } = DateTime.UtcNow;

    public DateTime? LastSyncedUtc { get; set; }

    public int LastSyncAdded { get; set; }

    public int LastSyncSkipped { get; set; }

    public string? LastError { get; set; }

    /// <summary>True when Plaid reports ITEM_LOGIN_REQUIRED and the user must re-authenticate via Plaid Link update mode.</summary>
    public bool NeedsReauth { get; set; }
}
