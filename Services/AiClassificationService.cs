using System.Text;
using System.Text.Json;
using BudgetApp.Data;
using BudgetApp.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace BudgetApp.Services;

public sealed record RuleApplyResult(int TransactionsUpdated, int AliasesApplied);
public sealed record AiClassifyResult(bool Success, int MerchantsClassified, int TransactionsUpdated, int RemainingUncategorized, string Message);

public sealed class AiClassificationService(
    BudgetDbContext db,
    ExpenseClassifier classifier,
    BudgetEtlService etl,
    LlmService llm,
    IHttpClientFactory httpFactory,
    IOptions<ChatOptions> chatOptions,
    ILogger<AiClassificationService> logger)
{
    private const int MaxMerchantsPerRun = 20;
    private readonly ChatOptions _chatOpt = chatOptions.Value;

    public bool IsAiAvailable(LlmConfig? userConfig) =>
        (userConfig is not null && userConfig.IsEnabled) || !string.IsNullOrWhiteSpace(_chatOpt.OllamaUrl);

    /// <summary>
    /// Applies user MerchantRules, UserCategory keywords, and built-in ExpenseClassifier rules retroactively
    /// across existing transactions for the household.
    /// </summary>
    public async Task<RuleApplyResult> ApplyRulesToExistingAsync(
        string userId, IReadOnlyList<string> householdIds, CancellationToken ct)
    {
        var rules = await db.MerchantRules
            .Where(r => householdIds.Contains(r.UserId))
            .OrderByDescending(r => r.Keyword.Length)
            .AsNoTracking()
            .ToListAsync(ct).ConfigureAwait(false);

        var userCats = await db.UserCategories
            .Where(c => householdIds.Contains(c.UserId) && c.Keywords != "")
            .OrderBy(c => c.SortOrder).ThenBy(c => c.Id)
            .AsNoTracking()
            .ToListAsync(ct).ConfigureAwait(false);

        var txns = await db.ParsedTransactions
            .Where(t => householdIds.Contains(t.UserId) && !t.IsSplit)
            .ToListAsync(ct).ConfigureAwait(false);

        var updated = 0;
        var aliased = 0;

        foreach (var tx in txns)
        {
            var descLower = tx.Description.ToLowerInvariant();
            var changed = false;

            // 1. Explicit MerchantRules (highest priority — apply even if previously auto-categorized,
            //    and always apply alias if the rule defines one).
            var matchedRule = rules.FirstOrDefault(r =>
                !string.IsNullOrWhiteSpace(r.Keyword) &&
                descLower.Contains(r.Keyword.Trim().ToLowerInvariant(), StringComparison.Ordinal));

            if (matchedRule is not null)
            {
                if (!tx.CategoryOverridden && (int)tx.Category != matchedRule.Category)
                {
                    tx.Category = (ExpenseCategory)matchedRule.Category;
                    changed = true;
                }
                if (!string.IsNullOrWhiteSpace(matchedRule.Alias) &&
                    !string.Equals(tx.Alias, matchedRule.Alias.Trim(), StringComparison.Ordinal))
                {
                    tx.Alias = matchedRule.Alias.Trim();
                    aliased++;
                    changed = true;
                }
            }
            else if (!tx.CategoryOverridden && tx.Category is ExpenseCategory.Uncategorized or ExpenseCategory.Other)
            {
                // 2. UserCategory keyword match
                ExpenseCategory? matchedCat = null;
                foreach (var uc in userCats)
                {
                    var kws = uc.Keywords.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                    if (kws.Any(kw => descLower.Contains(kw.ToLowerInvariant(), StringComparison.Ordinal)))
                    {
                        matchedCat = (ExpenseCategory)uc.Id;
                        break;
                    }
                }

                // 3. Built-in ExpenseClassifier rules (e.g. MetroPCS -> Utilities, Mustang -> Water)
                matchedCat ??= classifier.Classify(tx.Description, Math.Abs(tx.Amount), tx.Source);

                if (matchedCat != ExpenseCategory.Uncategorized && matchedCat != tx.Category)
                {
                    tx.Category = matchedCat.Value;
                    changed = true;
                }
            }

            if (changed) updated++;
        }

        if (updated > 0)
            await db.SaveChangesAsync(ct).ConfigureAwait(false);

        await etl.AutoMatchBillsAsync(userId, null, ct).ConfigureAwait(false);

        return new RuleApplyResult(updated, aliased);
    }

    /// <summary>
    /// Uses the user's configured AI Advisor or the server's local Ollama (qwen2.5:7b) to classify
    /// uncategorized transactions in batches by unique merchant description and suggest clean display aliases.
    /// </summary>
    public async Task<AiClassifyResult> AutoClassifyWithAiAsync(
        string userId, IReadOnlyList<string> householdIds, DateOnly? monthFilter, CancellationToken ct)
    {
        var userConfig = await db.LlmConfigs
            .Where(c => c.UserId == userId && c.IsEnabled)
            .AsNoTracking()
            .FirstOrDefaultAsync(ct).ConfigureAwait(false);

        if (!IsAiAvailable(userConfig))
        {
            return new AiClassifyResult(false, 0, 0, 0,
                "No AI provider configured. Enable AI Advisor in Account settings or configure Ollama on the server.");
        }

        // First run deterministic rules so we don't waste LLM time on obvious keyword matches.
        var ruleResult = await ApplyRulesToExistingAsync(userId, householdIds, ct).ConfigureAwait(false);

        var query = db.ParsedTransactions
            .Where(t => householdIds.Contains(t.UserId) && !t.IsSplit && !t.CategoryOverridden &&
                        (t.Category == ExpenseCategory.Uncategorized || t.Category == ExpenseCategory.Other));

        if (monthFilter.HasValue)
        {
            var start = new DateOnly(monthFilter.Value.Year, monthFilter.Value.Month, 1);
            var end = start.AddMonths(1);
            query = query.Where(t => t.PostedDate >= start && t.PostedDate < end);
        }

        var uncategorized = await query.ToListAsync(ct).ConfigureAwait(false);
        if (uncategorized.Count == 0)
        {
            var extra = ruleResult.TransactionsUpdated > 0
                ? $"Rules already updated {ruleResult.TransactionsUpdated} transaction(s). "
                : "";
            return new AiClassifyResult(true, 0, ruleResult.TransactionsUpdated, 0,
                $"{extra}No uncategorized transactions left to classify!");
        }

        var userCats = await db.UserCategories
            .Where(c => householdIds.Contains(c.UserId))
            .OrderBy(c => c.SortOrder).ThenBy(c => c.Name)
            .AsNoTracking()
            .ToListAsync(ct).ConfigureAwait(false);

        // Group by unique merchant description so repeat transactions only get classified once
        var groups = uncategorized
            .GroupBy(t => t.Description.Trim(), StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(g => g.Count())
            .ThenByDescending(g => g.Sum(x => Math.Abs(x.Amount)))
            .ToList();

        var batch = groups.Take(MaxMerchantsPerRun).ToList();
        var remaining = Math.Max(0, groups.Count - batch.Count);

        var validCategories = BuildCategoryLookup(userCats);
        var categoryListText = string.Join(", ", validCategories.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase));

        var itemsText = new StringBuilder();
        for (var i = 0; i < batch.Count; i++)
        {
            var g = batch[i];
            var sample = g.First();
            itemsText.AppendLine($"{i + 1}. \"{sample.Description}\" (${Math.Abs(sample.Amount):F2}, {g.Count()}x)");
        }

        var prompt =
            "Classify each bank transaction below into ONE exact category from this allowed list:\n" +
            categoryListText + "\n\n" +
            "Also provide a short, clean human-readable alias for each merchant (e.g. \"MetroPCS Phone\", \"Mustang Water\", \"Target\", \"Netflix\").\n" +
            "Return ONLY a valid JSON array with no markdown or explanation. Each object must have:\n" +
            "{\"id\": number, \"category\": \"exact name from allowed list\", \"alias\": \"short clean name\"}\n\n" +
            "Transactions:\n" + itemsText;

        string? raw;
        string? err;
        if (userConfig is not null && userConfig.IsEnabled)
        {
            (raw, err) = await llm.AnalyzeAsync(userConfig, prompt, ct).ConfigureAwait(false);
        }
        else
        {
            (raw, err) = await CallServerOllamaAsync(prompt, ct).ConfigureAwait(false);
        }

        if (err is not null || string.IsNullOrWhiteSpace(raw))
        {
            return new AiClassifyResult(false, 0, ruleResult.TransactionsUpdated, groups.Count,
                $"AI classification failed: {err ?? "empty response"}");
        }

        var parsed = ParseAiResponse(raw);
        if (parsed.Count == 0)
        {
            logger.LogWarning("AI returned unparseable classification response: {Raw}", raw.Length > 400 ? raw[..400] : raw);
            return new AiClassifyResult(false, 0, ruleResult.TransactionsUpdated, groups.Count,
                "AI response could not be parsed as JSON. Try again.");
        }

        var merchantsClassified = 0;
        var txUpdated = ruleResult.TransactionsUpdated;

        foreach (var item in parsed)
        {
            if (item.Id < 1 || item.Id > batch.Count) continue;
            if (!TryMatchCategory(item.Category, validCategories, out var targetCat)) continue;

            var group = batch[item.Id - 1];
            var cleanAlias = !string.IsNullOrWhiteSpace(item.Alias) ? item.Alias.Trim() : null;
            if (cleanAlias is not null && cleanAlias.Length > 80) cleanAlias = cleanAlias[..80];

            var anyChanged = false;
            foreach (var tx in group)
            {
                if (targetCat != ExpenseCategory.Uncategorized)
                {
                    tx.Category = targetCat;
                    anyChanged = true;
                }
                if (string.IsNullOrWhiteSpace(tx.Alias) && cleanAlias is not null &&
                    !string.Equals(cleanAlias, tx.Description.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    tx.Alias = cleanAlias;
                    anyChanged = true;
                }
                if (anyChanged) txUpdated++;
            }
            if (anyChanged) merchantsClassified++;
        }

        await db.SaveChangesAsync(ct).ConfigureAwait(false);

        var msg = $"AI classified {merchantsClassified} merchant(s) ({txUpdated} transaction(s) updated)." +
                  (remaining > 0 ? $" {remaining} unique merchant(s) remaining — click AI Auto-Classify again to continue." : "");
        return new AiClassifyResult(true, merchantsClassified, txUpdated, remaining, msg);
    }

    private async Task<(string? Content, string? Error)> CallServerOllamaAsync(string prompt, CancellationToken ct)
    {
        try
        {
            var url = _chatOpt.OllamaUrl.TrimEnd('/') + "/api/chat";
            var payload = new
            {
                model = _chatOpt.Model,
                stream = false,
                format = "json",
                options = new { temperature = 0.1 },
                messages = new[]
                {
                    new { role = "system", content = "You are a precise US personal finance transaction classifier. Always respond with valid JSON." },
                    new { role = "user", content = prompt }
                }
            };

            using var http = httpFactory.CreateClient();
            http.Timeout = TimeSpan.FromSeconds(Math.Max(120, _chatOpt.TimeoutSeconds));
            using var content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
            using var resp = await http.PostAsync(url, content, ct).ConfigureAwait(false);
            var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                return (null, $"Ollama returned {(int)resp.StatusCode}");

            using var doc = JsonDocument.Parse(json);
            var text = doc.RootElement.GetProperty("message").GetProperty("content").GetString();
            return (text, null);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Server Ollama classification call failed");
            return (null, ex.Message);
        }
    }

    private static Dictionary<string, ExpenseCategory> BuildCategoryLookup(IReadOnlyList<UserCategory> userCats)
    {
        var map = new Dictionary<string, ExpenseCategory>(StringComparer.OrdinalIgnoreCase)
        {
            ["Utilities"] = ExpenseCategory.Utilities,
            ["Insurance"] = ExpenseCategory.Insurance,
            ["Water"] = ExpenseCategory.Water,
            ["Subscriptions"] = ExpenseCategory.Subscriptions,
            ["Mortgage"] = ExpenseCategory.Mortgage,
            ["Groceries"] = ExpenseCategory.Groceries,
            ["Dining"] = ExpenseCategory.Dining,
            ["Transport"] = ExpenseCategory.Transport,
            ["Healthcare"] = ExpenseCategory.Healthcare,
            ["Savings"] = ExpenseCategory.Savings,
            ["Investments"] = ExpenseCategory.Investments,
            ["Transfer"] = ExpenseCategory.Transfer,
            ["Income"] = ExpenseCategory.Income,
            ["Other"] = ExpenseCategory.Other
        };
        foreach (var uc in userCats)
        {
            if (!string.IsNullOrWhiteSpace(uc.Name))
                map[uc.Name.Trim()] = (ExpenseCategory)uc.Id;
        }
        return map;
    }

    private static bool TryMatchCategory(string? raw, Dictionary<string, ExpenseCategory> map, out ExpenseCategory cat)
    {
        cat = ExpenseCategory.Uncategorized;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        var clean = raw.Trim();
        if (map.TryGetValue(clean, out cat)) return true;

        // Fuzzy match (e.g. "Food & Dining" -> Dining, "Phone" -> Utilities if no Phone custom category)
        foreach (var kv in map)
        {
            if (clean.Contains(kv.Key, StringComparison.OrdinalIgnoreCase) ||
                kv.Key.Contains(clean, StringComparison.OrdinalIgnoreCase))
            {
                cat = kv.Value;
                return true;
            }
        }
        return false;
    }

    private sealed record ParsedAiItem(int Id, string Category, string? Alias);

    private static List<ParsedAiItem> ParseAiResponse(string raw)
    {
        var text = raw.Trim();
        if (text.StartsWith("```", StringComparison.Ordinal))
        {
            var start = text.IndexOf('\n') + 1;
            var end = text.LastIndexOf("```", StringComparison.Ordinal);
            if (end > start) text = text[start..end].Trim();
        }

        // Extract JSON array or object containing an array
        var list = new List<ParsedAiItem>();
        try
        {
            using var doc = JsonDocument.Parse(text);
            JsonElement arr = doc.RootElement;
            if (arr.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in arr.EnumerateObject())
                {
                    if (prop.Value.ValueKind == JsonValueKind.Array)
                    {
                        arr = prop.Value;
                        break;
                    }
                }
            }
            if (arr.ValueKind != JsonValueKind.Array) return list;

            foreach (var el in arr.EnumerateArray())
            {
                if (!el.TryGetProperty("id", out var idEl) || !idEl.TryGetInt32(out var id)) continue;
                var cat = el.TryGetProperty("category", out var cEl) ? cEl.GetString() ?? "" : "";
                var alias = el.TryGetProperty("alias", out var aEl) ? aEl.GetString() : null;
                list.Add(new ParsedAiItem(id, cat, alias));
            }
        }
        catch
        {
            // Fallback: find first '[' .. last ']'
            var s = text.IndexOf('[');
            var e = text.LastIndexOf(']');
            if (s >= 0 && e > s)
                return ParseAiResponse(text[s..(e + 1)]);
        }
        return list;
    }
}
