namespace BudgetApp.Options;

public sealed class PlaidOptions
{
    public const string SectionName = "Plaid";

    public string ClientId { get; set; } = string.Empty;
    public string Secret { get; set; } = string.Empty;
    /// <summary>Optional path to a Docker secret file containing the Plaid secret (e.g. /run/secrets/plaid_secret).</summary>
    public string SecretFile { get; set; } = string.Empty;
    /// <summary>Plaid API environment: "production" or "sandbox".</summary>
    public string Environment { get; set; } = "production";
    /// <summary>HTTPS OAuth redirect URI registered in Plaid Dashboard (e.g. https://budget.homeland-one.org/Plaid/OAuthCallback).</summary>
    public string RedirectUri { get; set; } = string.Empty;
    /// <summary>How often the background worker syncs each connected bank item (hours).</summary>
    public int SyncIntervalHours { get; set; } = 24;
    public bool EnableBackgroundSync { get; set; } = true;

    public string ResolveSecret()
    {
        if (!string.IsNullOrWhiteSpace(SecretFile) && File.Exists(SecretFile))
            return File.ReadAllText(SecretFile).Trim();
        return Secret.Trim();
    }

    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(ClientId) && !string.IsNullOrWhiteSpace(ResolveSecret());

    public string BaseUrl => Environment.Trim().ToLowerInvariant() switch
    {
        "sandbox" => "https://sandbox.plaid.com",
        _ => "https://production.plaid.com"
    };
}
