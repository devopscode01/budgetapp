using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using BudgetApp.Data;
using BudgetApp.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace BudgetApp.Services;

public sealed class ChatOptions
{
    public const string SectionName = "Chat";
    /// <summary>Ollama base URL, e.g. http://ollama:11434. Empty turns the chat off.</summary>
    public string OllamaUrl { get; set; } = "";
    public string Model { get; set; } = "qwen2.5:7b";
    /// <summary>How long one question may take in total (the server is CPU-only, so answers are slow).</summary>
    public int TimeoutSeconds { get; set; } = 300;
}

public sealed record ChatTurn(string Role, string Content);
public sealed record ChatAnswer(string Answer, IReadOnlyList<string> Lookups);

/// <summary>
/// "Ask about your money" chat. The model never does the math: it calls tools that run the real queries and
/// return totals, averages and lists computed here, then words the answer.
/// </summary>
public sealed class ChatService(
    BudgetDbContext db,
    IHttpClientFactory httpFactory,
    IOptions<ChatOptions> options,
    ILogger<ChatService> logger)
{
    private const int MaxToolRounds = 5;
    private static readonly SemaphoreSlim OneAtATime = new(1, 1);   // a CPU-only Ollama can only do one well
    private readonly ChatOptions _opt = options.Value;

    public bool IsConfigured => !string.IsNullOrWhiteSpace(_opt.OllamaUrl);

    public async Task<ChatAnswer> AskAsync(
        string userId, IReadOnlyList<string> householdIds, IReadOnlyList<ChatTurn> history, string question, CancellationToken ct)
    {
        if (!IsConfigured) return new ChatAnswer("The chat isn't set up on this server yet (no Ollama address configured).", []);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(_opt.TimeoutSeconds));
        var token = timeout.Token;

        if (!await OneAtATime.WaitAsync(TimeSpan.FromSeconds(_opt.TimeoutSeconds / 2), token).ConfigureAwait(false))
            return new ChatAnswer("The assistant is busy with another question. Try again in a minute.", []);
        try
        {
            var tools = new ChatTools(db, householdIds);
            var messages = new JsonArray { Msg("system", await SystemPromptAsync(tools, token).ConfigureAwait(false)) };
            foreach (var turn in history.TakeLast(8))
                if (turn.Role is "user" or "assistant" && !string.IsNullOrWhiteSpace(turn.Content))
                    messages.Add(Msg(turn.Role, Clip(turn.Content, 2000)));
            messages.Add(Msg("user", Clip(question, 1000)));

            var lookups = new List<string>();
            for (var round = 0; round <= MaxToolRounds; round++)
            {
                var reply = await CallOllamaAsync(messages, withTools: round < MaxToolRounds, token).ConfigureAwait(false);
                var message = reply["message"]!.AsObject();
                var calls = message["tool_calls"] as JsonArray;
                if (calls is null || calls.Count == 0)
                    return new ChatAnswer((message["content"]?.GetValue<string>() ?? "").Trim(), lookups);

                messages.Add(message.DeepClone());
                foreach (var call in calls)
                {
                    var fn = call!["function"]!;
                    var name = fn["name"]!.GetValue<string>();
                    var args = fn["arguments"] switch
                    {
                        JsonObject o => o,
                        JsonValue v when v.TryGetValue<string>(out var s) => JsonNode.Parse(s) as JsonObject ?? [],
                        _ => []
                    };
                    var result = await tools.RunAsync(name, args, token).ConfigureAwait(false);
                    lookups.Add(tools.Describe(name, args));
                    messages.Add(new JsonObject { ["role"] = "tool", ["tool_name"] = name, ["content"] = result });
                }
            }
            return new ChatAnswer("I couldn't finish working that out. Try asking a narrower question.", lookups);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new ChatAnswer("That took too long for the server's model. Try a shorter or narrower question.", []);
        }
        catch (HttpRequestException ex)
        {
            logger.LogWarning(ex, "Chat: Ollama call failed");
            return new ChatAnswer("I couldn't reach the AI model on the server. Check that Ollama is running.", []);
        }
        finally
        {
            OneAtATime.Release();
        }
    }

    private async Task<string> SystemPromptAsync(ChatTools tools, CancellationToken ct)
    {
        var (first, last) = await tools.DataRangeAsync(ct).ConfigureAwait(false);
        var today = DateOnly.FromDateTime(DateTime.Today);
        return $"""
            You are the assistant inside a personal budget app. Today is {today:yyyy-MM-dd}.
            The household has imported transactions from {first ?? "(none yet)"} to {last ?? "(none yet)"}.

            Rules:
            - Get every number from the tools. Never estimate, add up, average or compare numbers yourself:
              the tools return totals, averages, differences and counts already computed. Quote them exactly, in dollars.
            - If the tools return no data for what was asked, say so plainly. Don't guess.
            - "Spending" excludes income and transfers between the household's own accounts (card payments,
              moves to savings). Refunds are already netted out.
            - For overviews, "biggest" or "where does the money go" questions, call spending_summary first: it lists
              every category's total. Only use category names that spending_summary or list_categories returned.
            - Month arguments use YYYY-MM. "Last month" means the calendar month before today's.
            - Answer in a few short sentences or a short list. No advice unless asked.
            """;
    }

    private async Task<JsonObject> CallOllamaAsync(JsonArray messages, bool withTools, CancellationToken ct)
    {
        var body = new JsonObject
        {
            ["model"] = _opt.Model,
            ["stream"] = false,
            ["messages"] = messages.DeepClone(),
            ["options"] = new JsonObject { ["temperature"] = 0.1, ["num_ctx"] = 8192 },
        };
        if (withTools) body["tools"] = ChatTools.Definitions();

        using var http = httpFactory.CreateClient();
        http.Timeout = TimeSpan.FromSeconds(_opt.TimeoutSeconds);
        using var resp = await http.PostAsync($"{_opt.OllamaUrl.TrimEnd('/')}/api/chat",
            new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"), ct).ConfigureAwait(false);
        var text = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            throw new HttpRequestException($"Ollama returned {(int)resp.StatusCode}: {Clip(text, 300)}");
        return JsonNode.Parse(text)!.AsObject();
    }

    private static JsonObject Msg(string role, string content) => new() { ["role"] = role, ["content"] = content };
    private static string Clip(string s, int max) => s.Length > max ? s[..max] : s;
}

/// <summary>The lookups the chat model may run. All arithmetic happens here.</summary>
internal sealed class ChatTools(BudgetDbContext db, IReadOnlyList<string> householdIds)
{
    private static readonly CultureInfo Usd = CultureInfo.GetCultureInfo("en-US");
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = false };
    private Dictionary<int, string>? _names;

    public static JsonArray Definitions() =>
    [
        Tool("spending_summary",
            "Spending, income and net per month for a range of months, with totals, monthly averages and each category's total and monthly average. Use for overviews, comparisons between months, and 'how much did we spend'.",
            Props(("start_month", "string", "First month, YYYY-MM"), ("end_month", "string", "Last month, YYYY-MM (same as start for one month)")),
            "start_month", "end_month"),
        Tool("category_spending",
            "One category's spending per month in a range, with total, monthly average, change between the first and last month, and its top merchants.",
            Props(("category", "string", "Category name, e.g. Groceries, Dining, Utilities"),
                  ("start_month", "string", "YYYY-MM"), ("end_month", "string", "YYYY-MM")),
            "category", "start_month", "end_month"),
        Tool("find_transactions",
            "Search transactions by words (matched against the description and the category name) and/or a category and/or dates. Returns the count and total of all matches plus up to 25 of them, largest first. Bank descriptions are terse (e.g. 'CHASE CREDIT CRD EPAY'), so prefer one or two key words like 'chase' or 'amazon'.",
            Props(("text", "string", "Words in the description, e.g. 'amazon' (optional)"),
                  ("category", "string", "Category name (optional)"),
                  ("start_date", "string", "YYYY-MM-DD (optional)"), ("end_date", "string", "YYYY-MM-DD (optional)"),
                  ("min_amount", "number", "Only amounts at least this big (optional)"))),
        Tool("list_categories", "The category names this household uses.", Props()),
        Tool("debts_and_assets", "Current debts (balances, minimum payments, interest) and assets, with totals and net worth.", Props()),
    ];

    public string Describe(string name, JsonObject a) => name switch
    {
        "spending_summary"  => $"Spending summary {Str(a, "start_month")} to {Str(a, "end_month")}",
        "category_spending" => $"{Str(a, "category")} spending {Str(a, "start_month")} to {Str(a, "end_month")}",
        "find_transactions" => "Transaction search" + (Str(a, "text") is { Length: > 0 } t ? $" \"{t}\"" : "") +
                               (Str(a, "category") is { Length: > 0 } c ? $" in {c}" : ""),
        "list_categories"   => "Category list",
        "debts_and_assets"  => "Debts and assets",
        _ => name
    };

    public async Task<string> RunAsync(string name, JsonObject a, CancellationToken ct)
    {
        try
        {
            object result = name switch
            {
                "spending_summary"  => await SpendingSummaryAsync(Month(a, "start_month"), Month(a, "end_month"), ct),
                "category_spending" => await CategorySpendingAsync(Str(a, "category"), Month(a, "start_month"), Month(a, "end_month"), ct),
                "find_transactions" => await FindAsync(a, ct),
                "list_categories"   => (await NamesAsync(ct)).Values.Order().ToList(),
                "debts_and_assets"  => await DebtsAndAssetsAsync(ct),
                _ => new { error = $"Unknown tool {name}" }
            };
            return JsonSerializer.Serialize(result, Json);
        }
        catch (ArgumentException ex)
        {
            return JsonSerializer.Serialize(new { error = ex.Message }, Json);
        }
    }

    public async Task<(string? First, string? Last)> DataRangeAsync(CancellationToken ct)
    {
        var q = db.ParsedTransactions.Where(t => householdIds.Contains(t.UserId) && !t.IsSplit);
        if (!await q.AnyAsync(ct).ConfigureAwait(false)) return (null, null);
        var first = await q.MinAsync(t => t.PostedDate, ct).ConfigureAwait(false);
        var last = await q.MaxAsync(t => t.PostedDate, ct).ConfigureAwait(false);
        return (first.ToString("yyyy-MM-dd"), last.ToString("yyyy-MM-dd"));
    }

    // ── tools ────────────────────────────────────────────────────────────────

    private async Task<object> SpendingSummaryAsync(DateOnly start, DateOnly end, CancellationToken ct)
    {
        (start, end) = Order(start, end);
        var rows = await RowsAsync(start, end.AddMonths(1), ct).ConfigureAwait(false);
        var names = await NamesAsync(ct).ConfigureAwait(false);
        var months = MonthsBetween(start, end);

        var perMonth = months.Select(m =>
        {
            var inMonth = rows.Where(r => InMonth(r.Date, m)).ToList();
            var spend = inMonth.Where(r => r.Category.IsSpending()).Sum(r => r.Amount);
            var income = inMonth.Where(r => r.Category == ExpenseCategory.Income).Sum(r => r.Amount);
            return new { month = m.ToString("yyyy-MM"), spending = Money(spend), income = Money(income), net = Money(income - spend),
                         has_data = inMonth.Count > 0 };
        }).ToList();

        var spendRows = rows.Where(r => r.Category.IsSpending()).ToList();
        var totalSpend = spendRows.Sum(r => r.Amount);
        var totalIncome = rows.Where(r => r.Category == ExpenseCategory.Income).Sum(r => r.Amount);
        var monthsWithData = Math.Max(1, perMonth.Count(p => p.has_data));
        return new
        {
            months = perMonth,
            total_spending = Money(totalSpend),
            total_income = Money(totalIncome),
            total_net = Money(totalIncome - totalSpend),
            average_monthly_spending = Money(totalSpend / monthsWithData),
            average_monthly_income = Money(totalIncome / monthsWithData),
            months_with_data = perMonth.Count(p => p.has_data),
            categories = spendRows.GroupBy(r => r.Category)
                .Select(g => (Category: g.Key, Total: g.Sum(r => r.Amount)))
                .OrderByDescending(c => c.Total)
                .Select(c => new { category = Name(names, c.Category), total = Money(c.Total),
                                   monthly_average = Money(c.Total / monthsWithData),
                                   share_of_spending = totalSpend == 0 ? "0%" : (c.Total / totalSpend).ToString("P0", Usd) })
                .ToList(),
            transfers_not_counted = Money(rows.Where(r => r.Category.IsTransfer()).Sum(r => r.Amount)),
        };
    }

    private async Task<object> CategorySpendingAsync(string category, DateOnly start, DateOnly end, CancellationToken ct)
    {
        (start, end) = Order(start, end);
        var cat = await ResolveCategoryAsync(category, ct).ConfigureAwait(false);
        var names = await NamesAsync(ct).ConfigureAwait(false);
        var rows = (await RowsAsync(start, end.AddMonths(1), ct).ConfigureAwait(false)).Where(r => r.Category == cat).ToList();
        var months = MonthsBetween(start, end);
        var perMonth = months.Select(m => (Month: m, Amount: rows.Where(r => InMonth(r.Date, m)).Sum(r => r.Amount))).ToList();
        var total = rows.Sum(r => r.Amount);
        var firstAmt = perMonth.First().Amount;
        var lastAmt = perMonth.Last().Amount;
        return new
        {
            category = Name(names, cat),
            months = perMonth.Select(p => new { month = p.Month.ToString("yyyy-MM"), amount = Money(p.Amount) }),
            total = Money(total),
            monthly_average = Money(total / Math.Max(1, months.Count)),
            change_first_to_last_month = Money(lastAmt - firstAmt),
            change_percent = firstAmt == 0 ? "n/a" : ((lastAmt - firstAmt) / firstAmt).ToString("P0", Usd),
            transaction_count = rows.Count,
            top_merchants = rows.GroupBy(r => r.Merchant)
                .Select(g => new { merchant = g.Key, total = g.Sum(r => r.Amount), count = g.Count() })
                .OrderByDescending(m => m.total).Take(5)
                .Select(m => new { m.merchant, total = Money(m.total), m.count }),
        };
    }

    private async Task<object> FindAsync(JsonObject a, CancellationToken ct)
    {
        var text = Str(a, "text").Trim();
        var catName = Str(a, "category").Trim();
        var start = Date(a, "start_date") ?? DateOnly.MinValue;
        var end = Date(a, "end_date") ?? DateOnly.MaxValue;
        var min = a["min_amount"] is JsonValue v && v.TryGetValue<decimal>(out var d) ? d : (decimal?)null;
        ExpenseCategory? cat = catName.Length > 0 ? await ResolveCategoryAsync(catName, ct).ConfigureAwait(false) : null;

        var q = db.ParsedTransactions.AsNoTracking()
            .Where(t => householdIds.Contains(t.UserId) && !t.IsSplit && t.PostedDate >= start && t.PostedDate <= end);
        if (cat is not null) q = q.Where(t => t.Category == cat);
        var all = await q.Select(t => new { t.PostedDate, t.Description, t.Alias, t.Amount, t.Category }).ToListAsync(ct).ConfigureAwait(false);
        if (min is not null) all = all.Where(t => Math.Abs(t.Amount) >= min).ToList();

        var names = await NamesAsync(ct).ConfigureAwait(false);
        if (text.Length > 0)
        {
            // Every word must appear somewhere in the description, the alias or the category name, so
            // "chase payment" finds "CHASE CREDIT CRD DES:EPAY" (category "Chase Credit (card payment)").
            var words = text.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            all = all.Where(t =>
            {
                var hay = $"{t.Description} {t.Alias} {Name(names, t.Category)}";
                return words.All(w => System.Text.RegularExpressions.Regex.IsMatch(
                    hay, $@"\b{System.Text.RegularExpressions.Regex.Escape(w)}",
                    System.Text.RegularExpressions.RegexOptions.IgnoreCase));
            }).ToList();
        }
        return new
        {
            match_count = all.Count,
            total_of_matches = Money(all.Sum(t => t.Amount)),
            spending_in_matches = Money(all.Where(t => t.Category.IsSpending()).Sum(t => t.Amount)),
            first_date = all.Count == 0 ? null : all.Min(t => t.PostedDate).ToString("yyyy-MM-dd"),
            last_date = all.Count == 0 ? null : all.Max(t => t.PostedDate).ToString("yyyy-MM-dd"),
            shown = Math.Min(25, all.Count),
            transactions = all.OrderByDescending(t => Math.Abs(t.Amount)).Take(25).Select(t => new
            {
                date = t.PostedDate.ToString("yyyy-MM-dd"),
                description = t.Alias ?? t.Description,
                amount = Money(t.Amount),
                category = Name(names, t.Category),
            }),
        };
    }

    private async Task<object> DebtsAndAssetsAsync(CancellationToken ct)
    {
        var debts = await db.Debts.AsNoTracking().Where(x => householdIds.Contains(x.UserId) && x.IsActive).ToListAsync(ct).ConfigureAwait(false);
        var assets = await db.Assets.AsNoTracking().Where(x => householdIds.Contains(x.UserId)).ToListAsync(ct).ConfigureAwait(false);
        return new
        {
            debts = debts.Select(x => new { name = x.CreditorName, type = x.Type.ToString(), balance = Money(x.Balance),
                                            minimum_payment = Money(x.MinimumPayment), interest_rate_percent = x.InterestRate }),
            total_debt = Money(debts.Sum(x => x.Balance)),
            total_minimum_payments = Money(debts.Sum(x => x.MinimumPayment)),
            assets = assets.Select(x => new { name = x.Name, type = x.Type.ToString(), value = Money(x.Value) }),
            total_assets = Money(assets.Sum(x => x.Value)),
            net_worth = Money(assets.Sum(x => x.Value) - debts.Sum(x => x.Balance)),
        };
    }

    // ── helpers ──────────────────────────────────────────────────────────────

    private sealed record Row(DateOnly Date, decimal Amount, ExpenseCategory Category, string Merchant);

    private async Task<List<Row>> RowsAsync(DateOnly start, DateOnly endExclusive, CancellationToken ct)
    {
        var tx = await db.ParsedTransactions.AsNoTracking()
            .Where(t => householdIds.Contains(t.UserId) && !t.IsSplit && t.PostedDate >= start && t.PostedDate < endExclusive)
            .Select(t => new Row(t.PostedDate, t.Amount, t.Category, t.Alias ?? t.Description))
            .ToListAsync(ct).ConfigureAwait(false);
        var manual = await db.ManualExpenses.AsNoTracking()
            .Where(m => householdIds.Contains(m.UserId) && m.Month >= start && m.Month < endExclusive)
            .Select(m => new Row(m.Month, m.Amount, m.Category, m.Description))
            .ToListAsync(ct).ConfigureAwait(false);
        return [.. tx, .. manual];
    }

    private async Task<Dictionary<int, string>> NamesAsync(CancellationToken ct)
    {
        if (_names is not null) return _names;
        _names = Enum.GetValues<ExpenseCategory>().ToDictionary(c => (int)c, c => c switch
        {
            ExpenseCategory.ChaseCredit => "Chase Credit (card payment)",
            ExpenseCategory.TexansCreditUnion => "Texans Credit Union",
            ExpenseCategory.NebraskaFurnitureMart => "Nebraska Furniture Mart",
            _ => c.ToString()
        });
        var custom = await db.UserCategories.AsNoTracking()
            .Where(c => householdIds.Contains(c.UserId)).Select(c => new { c.Id, c.Name }).ToListAsync(ct).ConfigureAwait(false);
        foreach (var c in custom) _names[c.Id] = c.Name;
        return _names;
    }

    private async Task<ExpenseCategory> ResolveCategoryAsync(string name, CancellationToken ct)
    {
        var names = await NamesAsync(ct).ConfigureAwait(false);
        var wanted = name.Trim();
        var hit = names.FirstOrDefault(n => n.Value.Equals(wanted, StringComparison.OrdinalIgnoreCase));
        if (hit.Value is null)
            hit = names.FirstOrDefault(n => n.Value.Contains(wanted, StringComparison.OrdinalIgnoreCase)
                                         || wanted.Contains(n.Value, StringComparison.OrdinalIgnoreCase));
        if (hit.Value is null)
            throw new ArgumentException($"No category called '{name}'. Categories: {string.Join(", ", names.Values.Order())}");
        return (ExpenseCategory)hit.Key;
    }

    private static string Name(Dictionary<int, string> names, ExpenseCategory c) => names.GetValueOrDefault((int)c, c.ToString());
    private static string Money(decimal d) => d.ToString("C2", Usd);
    private static bool InMonth(DateOnly d, DateOnly m) => d.Year == m.Year && d.Month == m.Month;
    private static (DateOnly, DateOnly) Order(DateOnly a, DateOnly b) => a <= b ? (a, b) : (b, a);

    private static List<DateOnly> MonthsBetween(DateOnly start, DateOnly end)
    {
        var list = new List<DateOnly>();
        for (var m = start; m <= end && list.Count < 60; m = m.AddMonths(1)) list.Add(m);
        return list;
    }

    private static string Str(JsonObject a, string key) =>
        a[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : a[key]?.ToString() ?? "";

    private static DateOnly Month(JsonObject a, string key)
    {
        var s = Str(a, key).Trim();
        if (DateOnly.TryParseExact(s, "yyyy-MM", CultureInfo.InvariantCulture, DateTimeStyles.None, out var m)) return m;
        if (DateOnly.TryParse(s, CultureInfo.InvariantCulture, out var d)) return new DateOnly(d.Year, d.Month, 1);
        throw new ArgumentException($"'{key}' must be a month like 2026-11 (got '{s}').");
    }

    private static DateOnly? Date(JsonObject a, string key)
    {
        var s = Str(a, key).Trim();
        if (s.Length == 0) return null;
        if (DateOnly.TryParse(s, CultureInfo.InvariantCulture, out var d)) return d;
        throw new ArgumentException($"'{key}' must be a date like 2026-11-30 (got '{s}').");
    }

    private static JsonObject Tool(string name, string description, JsonObject properties, params string[] required) => new()
    {
        ["type"] = "function",
        ["function"] = new JsonObject
        {
            ["name"] = name,
            ["description"] = description,
            ["parameters"] = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = properties,
                ["required"] = new JsonArray(required.Select(r => (JsonNode)JsonValue.Create(r)!).ToArray()),
            },
        },
    };

    private static JsonObject Props(params (string Name, string Type, string Description)[] props)
    {
        var o = new JsonObject();
        foreach (var (n, t, d) in props) o[n] = new JsonObject { ["type"] = t, ["description"] = d };
        return o;
    }
}

/// <summary>
/// Runs chat questions in the background so a slow answer never hits the Cloudflare tunnel's ~100 s response
/// limit: the page starts a job and polls for the result.
/// </summary>
public sealed class ChatJobs(IServiceScopeFactory scopes, ILogger<ChatJobs> logger)
{
    private sealed record Job(string UserId, DateTime StartedUtc, Task<ChatAnswer> Task);
    private readonly ConcurrentDictionary<string, Job> _jobs = new();

    public string Start(string userId, IReadOnlyList<string> householdIds, IReadOnlyList<ChatTurn> history, string question)
    {
        foreach (var old in _jobs.Where(j => j.Value.StartedUtc < DateTime.UtcNow.AddMinutes(-30)).Select(j => j.Key).ToList())
            _jobs.TryRemove(old, out _);

        var id = Guid.NewGuid().ToString("N");
        var task = Task.Run(async () =>
        {
            try
            {
                using var scope = scopes.CreateScope();
                var chat = scope.ServiceProvider.GetRequiredService<ChatService>();
                return await chat.AskAsync(userId, householdIds, history, question, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Chat job failed");
                return new ChatAnswer("Something went wrong answering that.", []);
            }
        });
        _jobs[id] = new Job(userId, DateTime.UtcNow, task);
        return id;
    }

    /// <summary>Null while still working; the answer once done. Only the user who asked can read it.</summary>
    public (bool Found, ChatAnswer? Answer) Poll(string id, string userId)
    {
        if (!_jobs.TryGetValue(id, out var job) || job.UserId != userId) return (false, null);
        if (!job.Task.IsCompleted) return (true, null);
        _jobs.TryRemove(id, out _);
        return (true, job.Task.Result);
    }
}
