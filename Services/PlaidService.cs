using System.Collections.Concurrent;
using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using BudgetApp.Data;
using BudgetApp.Models;
using BudgetApp.Options;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace BudgetApp.Services;

public sealed record PlaidSyncResult(
    bool Success,
    string InstitutionName,
    int Added,
    int Updated,
    int Removed,
    int Skipped,
    bool NeedsReauth,
    string? Error);

public sealed class PlaidService(
    IHttpClientFactory httpClientFactory,
    IOptions<PlaidOptions> options,
    IDataProtectionProvider dataProtection,
    BudgetDbContext db,
    BudgetEtlService etl,
    ILogger<PlaidService> logger)
{
    private const string ProtectorPurpose = "BudgetApp.PlaidAccessToken.v1";
    private static readonly ConcurrentDictionary<int, SemaphoreSlim> ItemLocks = new();
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly PlaidOptions _opt = options.Value;
    private readonly IDataProtector _protector = dataProtection.CreateProtector(ProtectorPurpose);

    public bool IsConfigured => _opt.IsConfigured;
    public string Environment => _opt.Environment;
    public int SyncIntervalHours => Math.Max(1, _opt.SyncIntervalHours);

    public async Task<(string? LinkToken, string? Error)> CreateLinkTokenAsync(
        string userId, int? updatePlaidItemId, CancellationToken ct)
    {
        if (!_opt.IsConfigured)
            return (null, "Plaid is not configured on the server (set Plaid:ClientId and Plaid:Secret).");

        string? updateAccessToken = null;
        if (updatePlaidItemId.HasValue)
        {
            var existing = await db.PlaidItems
                .FirstOrDefaultAsync(x => x.Id == updatePlaidItemId.Value && x.UserId == userId, ct)
                .ConfigureAwait(false);
            if (existing is null)
                return (null, "Connected bank not found.");

            try
            {
                updateAccessToken = _protector.Unprotect(existing.ProtectedAccessToken);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed to unprotect Plaid access token for item {Id}", existing.Id);
                return (null, "Stored bank token could not be decrypted. Disconnect and connect the bank again.");
            }
        }

        var payload = new Dictionary<string, object?>
        {
            ["client_id"] = _opt.ClientId.Trim(),
            ["secret"] = _opt.ResolveSecret(),
            ["user"] = new { client_user_id = userId },
            ["client_name"] = "Budget",
            ["country_codes"] = new[] { "US" },
            ["language"] = "en"
        };

        if (!string.IsNullOrWhiteSpace(_opt.RedirectUri))
            payload["redirect_uri"] = _opt.RedirectUri.Trim();

        if (updateAccessToken is not null)
        {
            payload["access_token"] = updateAccessToken;
        }
        else
        {
            payload["products"] = new[] { "transactions" };
            payload["transactions"] = new { days_requested = 90 };
        }

        var (doc, errCode, errMsg) = await PostPlaidAsync("/link/token/create", payload, ct).ConfigureAwait(false);
        if (doc is null)
            return (null, FormatPlaidError(errCode, errMsg));

        var linkToken = doc.RootElement.TryGetProperty("link_token", out var lt) ? lt.GetString() : null;
        if (string.IsNullOrWhiteSpace(linkToken))
            return (null, "Plaid did not return a link token.");

        return (linkToken, null);
    }

    public async Task<(PlaidItem? Item, PlaidSyncResult? Sync, string? Error)> CompleteLinkAsync(
        string userId,
        string? publicToken,
        string? institutionId,
        string? institutionName,
        int? updatePlaidItemId,
        CancellationToken ct)
    {
        if (!_opt.IsConfigured)
            return (null, null, "Plaid is not configured on the server.");

        // Update mode: existing access_token remains valid after the user completes re-auth.
        if (updatePlaidItemId.HasValue)
        {
            var existing = await db.PlaidItems
                .FirstOrDefaultAsync(x => x.Id == updatePlaidItemId.Value && x.UserId == userId, ct)
                .ConfigureAwait(false);
            if (existing is null)
                return (null, null, "Connected bank not found.");

            existing.NeedsReauth = false;
            existing.LastError = null;
            await db.SaveChangesAsync(ct).ConfigureAwait(false);

            var resync = await SyncItemAsync(existing.Id, userId, ct).ConfigureAwait(false);
            return (existing, resync, null);
        }

        if (string.IsNullOrWhiteSpace(publicToken))
            return (null, null, "Missing public token from Plaid Link.");

        var payload = new Dictionary<string, object?>
        {
            ["client_id"] = _opt.ClientId.Trim(),
            ["secret"] = _opt.ResolveSecret(),
            ["public_token"] = publicToken.Trim()
        };

        var (doc, errCode, errMsg) = await PostPlaidAsync("/item/public_token/exchange", payload, ct).ConfigureAwait(false);
        if (doc is null)
            return (null, null, FormatPlaidError(errCode, errMsg));

        var accessToken = doc.RootElement.TryGetProperty("access_token", out var at) ? at.GetString() : null;
        var itemId = doc.RootElement.TryGetProperty("item_id", out var idEl) ? idEl.GetString() : null;
        if (string.IsNullOrWhiteSpace(accessToken) || string.IsNullOrWhiteSpace(itemId))
            return (null, null, "Plaid token exchange returned an incomplete response.");

        var protectedToken = _protector.Protect(accessToken);
        var instName = string.IsNullOrWhiteSpace(institutionName) ? "Connected Bank" : institutionName.Trim();
        var instId = (institutionId ?? "").Trim();

        var item = await db.PlaidItems
            .FirstOrDefaultAsync(x => x.ItemId == itemId, ct)
            .ConfigureAwait(false);

        if (item is null)
        {
            item = new PlaidItem
            {
                UserId = userId,
                ItemId = itemId,
                InstitutionId = instId,
                InstitutionName = instName,
                ProtectedAccessToken = protectedToken,
                ConnectedUtc = DateTime.UtcNow
            };
            db.PlaidItems.Add(item);
        }
        else
        {
            if (!string.Equals(item.UserId, userId, StringComparison.Ordinal))
                return (null, null, "This bank connection belongs to another user.");

            item.InstitutionId = instId;
            item.InstitutionName = instName;
            item.ProtectedAccessToken = protectedToken;
            item.NeedsReauth = false;
            item.LastError = null;
        }

        await db.SaveChangesAsync(ct).ConfigureAwait(false);

        var sync = await SyncItemAsync(item.Id, userId, ct).ConfigureAwait(false);
        return (item, sync, null);
    }

    public async Task<PlaidSyncResult> SyncItemAsync(int plaidItemId, string? requiredUserId, CancellationToken ct)
    {
        if (!_opt.IsConfigured)
            return new PlaidSyncResult(false, "", 0, 0, 0, 0, false, "Plaid is not configured.");

        var gate = ItemLocks.GetOrAdd(plaidItemId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var item = await db.PlaidItems
                .FirstOrDefaultAsync(x => x.Id == plaidItemId, ct)
                .ConfigureAwait(false);
            if (item is null)
                return new PlaidSyncResult(false, "", 0, 0, 0, 0, false, "Connected bank not found.");

            if (requiredUserId is not null && !string.Equals(item.UserId, requiredUserId, StringComparison.Ordinal))
                return new PlaidSyncResult(false, item.InstitutionName, 0, 0, 0, 0, false, "Not authorized.");

            string accessToken;
            try
            {
                accessToken = _protector.Unprotect(item.ProtectedAccessToken);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Could not decrypt Plaid access token for item {Id}", item.Id);
                item.LastError = "Stored token could not be decrypted. Disconnect and reconnect this bank.";
                item.NeedsReauth = true;
                await db.SaveChangesAsync(ct).ConfigureAwait(false);
                return new PlaidSyncResult(false, item.InstitutionName, 0, 0, 0, 0, true, item.LastError);
            }

            // Pull all pages from /transactions/sync; restart once if Plaid mutates mid-pagination.
            var originalCursor = item.Cursor;
            List<PlaidTxDto> added = [];
            List<PlaidTxDto> modified = [];
            List<string> removedIds = [];
            Dictionary<string, PlaidAccountDto> accountsById = new(StringComparer.Ordinal);
            string? nextCursor = originalCursor;

            for (var attempt = 0; attempt < 2; attempt++)
            {
                added.Clear();
                modified.Clear();
                removedIds.Clear();
                accountsById.Clear();
                nextCursor = originalCursor;

                var restarted = false;
                var hasMore = true;
                var pages = 0;

                while (hasMore && pages < 50)
                {
                    ct.ThrowIfCancellationRequested();
                    pages++;

                    var payload = new Dictionary<string, object?>
                    {
                        ["client_id"] = _opt.ClientId.Trim(),
                        ["secret"] = _opt.ResolveSecret(),
                        ["access_token"] = accessToken,
                        ["count"] = 500
                    };
                    if (!string.IsNullOrEmpty(nextCursor))
                        payload["cursor"] = nextCursor;

                    var (doc, errCode, errMsg) = await PostPlaidAsync("/transactions/sync", payload, ct).ConfigureAwait(false);
                    if (doc is null)
                    {
                        if (string.Equals(errCode, "TRANSACTIONS_SYNC_MUTATION_DURING_PAGINATION", StringComparison.OrdinalIgnoreCase) && attempt == 0)
                        {
                            logger.LogInformation("Plaid pagination mutated for item {Id}; restarting from previous cursor.", item.Id);
                            restarted = true;
                            break;
                        }

                        var needsReauth = errCode is "ITEM_LOGIN_REQUIRED" or "ITEM_LOCKED" or "INVALID_ACCESS_TOKEN";
                        item.NeedsReauth = needsReauth;
                        item.LastError = needsReauth
                            ? "Bank login expired — click Reconnect to re-authenticate."
                            : FormatPlaidError(errCode, errMsg);
                        await db.SaveChangesAsync(ct).ConfigureAwait(false);
                        return new PlaidSyncResult(false, item.InstitutionName, 0, 0, 0, 0, needsReauth, item.LastError);
                    }

                    var page = doc.RootElement.Deserialize<PlaidSyncResponseDto>(JsonOpts);
                    if (page is null)
                    {
                        item.LastError = "Unexpected empty response from Plaid.";
                        await db.SaveChangesAsync(ct).ConfigureAwait(false);
                        return new PlaidSyncResult(false, item.InstitutionName, 0, 0, 0, 0, false, item.LastError);
                    }

                    if (page.Accounts is not null)
                    {
                        foreach (var acc in page.Accounts)
                        {
                            if (!string.IsNullOrWhiteSpace(acc.AccountId))
                                accountsById[acc.AccountId] = acc;
                        }
                    }

                    if (page.Added is not null) added.AddRange(page.Added);
                    if (page.Modified is not null) modified.AddRange(page.Modified);
                    if (page.Removed is not null)
                    {
                        foreach (var rem in page.Removed)
                        {
                            if (!string.IsNullOrWhiteSpace(rem.TransactionId))
                                removedIds.Add(rem.TransactionId);
                        }
                    }

                    nextCursor = page.NextCursor;
                    hasMore = page.HasMore;
                }

                if (!restarted)
                    break;
            }

            if (accountsById.Count > 0)
            {
                var summary = string.Join(", ", accountsById.Values
                    .OrderBy(a => a.Name, StringComparer.OrdinalIgnoreCase)
                    .Select(FormatAccountLabel));
                item.AccountsSummary = summary.Length <= 500 ? summary : summary[..500];
            }

            var records = new List<BudgetEtlService.PlaidSyncRecord>(added.Count + modified.Count);
            foreach (var tx in added.Concat(modified))
            {
                // Skip pending authorizations; Plaid delivers them again once posted.
                if (tx.Pending) continue;
                if (string.IsNullOrWhiteSpace(tx.TransactionId)) continue;
                if (!DateOnly.TryParseExact(tx.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var postedDate))
                    continue;

                accountsById.TryGetValue(tx.AccountId ?? "", out var account);
                var isCard = string.Equals(account?.Type, "credit", StringComparison.OrdinalIgnoreCase);
                var accLabel = account is not null ? FormatAccountLabel(account) : "";
                var desc = !string.IsNullOrWhiteSpace(tx.Name) ? tx.Name.Trim() : (tx.MerchantName ?? "Bank transaction").Trim();

                records.Add(new BudgetEtlService.PlaidSyncRecord(
                    TransactionId: tx.TransactionId,
                    Date: postedDate,
                    Description: desc,
                    MerchantName: tx.MerchantName,
                    PlaidAmount: tx.Amount,
                    IsCard: isCard,
                    AccountLabel: accLabel,
                    PersonalFinancePrimary: tx.PersonalFinanceCategory?.Primary,
                    PersonalFinanceDetailed: tx.PersonalFinanceCategory?.Detailed));
            }

            var batch = await etl.ApplyPlaidSyncBatchAsync(
                records, removedIds, item.InstitutionName, item.UserId, ct).ConfigureAwait(false);

            item.Cursor = nextCursor;
            item.LastSyncedUtc = DateTime.UtcNow;
            item.LastSyncAdded = batch.Inserted;
            item.LastSyncSkipped = batch.Skipped;
            item.LastError = null;
            item.NeedsReauth = false;
            await db.SaveChangesAsync(ct).ConfigureAwait(false);

            logger.LogInformation(
                "Plaid sync OK for {Institution} (item {Id}): +{Inserted} new, {Updated} updated, {Removed} removed, {Skipped} skipped.",
                item.InstitutionName, item.Id, batch.Inserted, batch.Updated, batch.Removed, batch.Skipped);

            return new PlaidSyncResult(
                true, item.InstitutionName, batch.Inserted, batch.Updated, batch.Removed, batch.Skipped, false, null);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<IReadOnlyList<PlaidSyncResult>> SyncUserItemsAsync(string userId, CancellationToken ct)
    {
        var ids = await db.PlaidItems
            .Where(x => x.UserId == userId && !x.NeedsReauth)
            .Select(x => x.Id)
            .ToListAsync(ct).ConfigureAwait(false);

        var results = new List<PlaidSyncResult>(ids.Count);
        foreach (var id in ids)
        {
            results.Add(await SyncItemAsync(id, userId, ct).ConfigureAwait(false));
        }
        return results;
    }

    public async Task<int> SyncDueItemsAsync(CancellationToken ct)
    {
        if (!_opt.IsConfigured) return 0;

        var cutoff = DateTime.UtcNow.AddHours(-SyncIntervalHours);
        var dueIds = await db.PlaidItems
            .Where(x => !x.NeedsReauth && (x.LastSyncedUtc == null || x.LastSyncedUtc <= cutoff))
            .Select(x => x.Id)
            .ToListAsync(ct).ConfigureAwait(false);

        var synced = 0;
        foreach (var id in dueIds)
        {
            if (ct.IsCancellationRequested) break;
            var res = await SyncItemAsync(id, null, ct).ConfigureAwait(false);
            if (res.Success) synced++;
        }
        return synced;
    }

    public async Task<(bool Ok, string Message)> DisconnectItemAsync(int plaidItemId, string userId, CancellationToken ct)
    {
        var item = await db.PlaidItems
            .FirstOrDefaultAsync(x => x.Id == plaidItemId && x.UserId == userId, ct)
            .ConfigureAwait(false);
        if (item is null)
            return (false, "Connected bank not found.");

        if (_opt.IsConfigured)
        {
            try
            {
                var accessToken = _protector.Unprotect(item.ProtectedAccessToken);
                await PostPlaidAsync("/item/remove", new Dictionary<string, object?>
                {
                    ["client_id"] = _opt.ClientId.Trim(),
                    ["secret"] = _opt.ResolveSecret(),
                    ["access_token"] = accessToken
                }, ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Best-effort /item/remove failed for item {Id}; removing locally anyway.", item.Id);
            }
        }

        var name = item.InstitutionName;
        db.PlaidItems.Remove(item);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return (true, $"Disconnected {name}. Existing imported transactions were kept.");
    }

    private async Task<(JsonDocument? Doc, string? ErrorCode, string? ErrorMessage)> PostPlaidAsync(
        string path, object payload, CancellationToken ct)
    {
        var client = httpClientFactory.CreateClient("Plaid");
        var url = $"{_opt.BaseUrl}{path}";

        using var response = await client.PostAsJsonAsync(url, payload, JsonOpts, ct).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

        if (response.IsSuccessStatusCode)
        {
            try
            {
                return (JsonDocument.Parse(body), null, null);
            }
            catch (JsonException ex)
            {
                logger.LogError(ex, "Invalid JSON from Plaid {Path}", path);
                return (null, "INVALID_JSON", "Plaid returned unreadable JSON.");
            }
        }

        string? code = null;
        string? message = null;
        try
        {
            using var errDoc = JsonDocument.Parse(body);
            if (errDoc.RootElement.TryGetProperty("error_code", out var c)) code = c.GetString();
            if (errDoc.RootElement.TryGetProperty("display_message", out var dm) && !string.IsNullOrWhiteSpace(dm.GetString()))
                message = dm.GetString();
            else if (errDoc.RootElement.TryGetProperty("error_message", out var em))
                message = em.GetString();
        }
        catch { /* non-JSON error body */ }

        logger.LogWarning("Plaid {Path} failed ({Status}): {Code} — {Message}", path, (int)response.StatusCode, code, message);
        return (null, code ?? $"HTTP_{(int)response.StatusCode}", message ?? $"Plaid request failed ({(int)response.StatusCode}).");
    }

    private static string FormatPlaidError(string? code, string? message)
    {
        if (string.IsNullOrWhiteSpace(code)) return message ?? "Plaid request failed.";
        if (string.IsNullOrWhiteSpace(message)) return code;
        return $"{message} ({code})";
    }

    private static string FormatAccountLabel(PlaidAccountDto acc)
    {
        var name = string.IsNullOrWhiteSpace(acc.Name) ? (acc.OfficialName ?? "Account") : acc.Name.Trim();
        return string.IsNullOrWhiteSpace(acc.Mask) ? name : $"{name} (••{acc.Mask})";
    }

    private sealed class PlaidSyncResponseDto
    {
        [JsonPropertyName("accounts")] public List<PlaidAccountDto>? Accounts { get; set; }
        [JsonPropertyName("added")] public List<PlaidTxDto>? Added { get; set; }
        [JsonPropertyName("modified")] public List<PlaidTxDto>? Modified { get; set; }
        [JsonPropertyName("removed")] public List<PlaidRemovedDto>? Removed { get; set; }
        [JsonPropertyName("next_cursor")] public string? NextCursor { get; set; }
        [JsonPropertyName("has_more")] public bool HasMore { get; set; }
    }

    private sealed class PlaidAccountDto
    {
        [JsonPropertyName("account_id")] public string? AccountId { get; set; }
        [JsonPropertyName("name")] public string? Name { get; set; }
        [JsonPropertyName("official_name")] public string? OfficialName { get; set; }
        [JsonPropertyName("mask")] public string? Mask { get; set; }
        [JsonPropertyName("type")] public string? Type { get; set; }
        [JsonPropertyName("subtype")] public string? Subtype { get; set; }
    }

    private sealed class PlaidTxDto
    {
        [JsonPropertyName("transaction_id")] public string? TransactionId { get; set; }
        [JsonPropertyName("account_id")] public string? AccountId { get; set; }
        [JsonPropertyName("amount")] public decimal Amount { get; set; }
        [JsonPropertyName("date")] public string? Date { get; set; }
        [JsonPropertyName("name")] public string? Name { get; set; }
        [JsonPropertyName("merchant_name")] public string? MerchantName { get; set; }
        [JsonPropertyName("pending")] public bool Pending { get; set; }
        [JsonPropertyName("personal_finance_category")] public PlaidPfcDto? PersonalFinanceCategory { get; set; }
    }

    private sealed class PlaidPfcDto
    {
        [JsonPropertyName("primary")] public string? Primary { get; set; }
        [JsonPropertyName("detailed")] public string? Detailed { get; set; }
    }

    private sealed class PlaidRemovedDto
    {
        [JsonPropertyName("transaction_id")] public string? TransactionId { get; set; }
    }
}
