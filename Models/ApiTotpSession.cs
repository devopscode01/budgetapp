namespace BudgetApp.Models;

/// <summary>
/// A Keycloak login session (the token's <c>sid</c>) that passed this app's two-factor check through
/// <c>/api/auth/token</c>. For users with 2FA on, the API only accepts tokens from a session listed here,
/// so a token fetched straight from Keycloak with just the password is refused.
/// </summary>
public sealed class ApiTotpSession
{
    public string Sid { get; set; } = string.Empty;
    public string UserId { get; set; } = string.Empty;
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
}
