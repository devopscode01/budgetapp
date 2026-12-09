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
public sealed record ChatActionSummary(int LogId, string Summary, bool IsUndone);
public sealed record ChatAnswer(string Answer, IReadOnlyList<string> Lookups, IReadOnlyList<ChatActionSummary> Actions);
public sealed record UndoActionResult(bool Ok, string Message);

/// <summary>
/// Full budget assistant chat with AI attribution, SQLite audit log + 1-click Undo,
/// delete confirmation cross-checks, answer revision, and persistent household memory.
/// </summary>
public sealed class ChatService(
    BudgetDbContext db,
    AiClassificationService aiClassify,
    BudgetEtlService etl,
    IHttpClientFactory httpFactory,
    IOptions<ChatOptions> options,
    ILogger<ChatService> logger)
{
    private const int MaxToolRounds = 8;
    private static readonly SemaphoreSlim OneAtATime = new(1, 1);   // a CPU-only Ollama can only do one well
    private static readonly JsonSerializerOptions SnapJson = new(JsonSerializerDefaults.Web);
    private readonly ChatOptions _opt = options.Value;

    public bool IsConfigured => !string.IsNullOrWhiteSpace(_opt.OllamaUrl);

    public async Task<ChatAnswer> AskAsync(
        string userId,
        string displayName,
        string householdId,
        IReadOnlyList<string> householdIds,
        IReadOnlyList<ChatTurn> history,
        string question,
        string? correction,
        IReadOnlyList<int>? undoActionIds,
        CancellationToken ct)
    {
        if (!IsConfigured)
            return new ChatAnswer("The chat isn't set up on this server yet (no Ollama address configured).", [], []);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(_opt.TimeoutSeconds));
        var token = timeout.Token;

        if (!await OneAtATime.WaitAsync(TimeSpan.FromSeconds(_opt.TimeoutSeconds / 2), token).ConfigureAwait(false))
            return new ChatAnswer("The assistant is busy with another request. Try again in a minute.", [], []);
        try
        {
            var lookups = new List<string>();
            if (undoActionIds is { Count: > 0 })
            {
                foreach (var logId in undoActionIds.Distinct())
                {
                    var u = await UndoActionAsync(logId, householdIds, token).ConfigureAwait(false);
                    if (u.Ok) lookups.Add($"Undid action #{logId}");
                }
            }

            var tools = new ChatTools(db, aiClassify, etl, userId, displayName, householdIds);
            var messages = new JsonArray
            {
                Msg("system", await SystemPromptAsync(tools, householdId, token).ConfigureAwait(false))
            };
            foreach (var turn in history.TakeLast(10))
                if (turn.Role is "user" or "assistant" && !string.IsNullOrWhiteSpace(turn.Content))
                    messages.Add(Msg(turn.Role, Clip(turn.Content, 2000)));

            var userPrompt = Clip(question, 1000);
            if (!string.IsNullOrWhiteSpace(correction))
            {
                userPrompt += $"\n\n[REVISION FEEDBACK FROM USER: Your previous reply was wrong. Correction: {Clip(correction.Trim(), 600)}. Re-check the tools and provide a corrected answer/action.]";
            }
            messages.Add(Msg("user", userPrompt));

            for (var round = 0; round <= MaxToolRounds; round++)
            {
                var reply = await CallOllamaAsync(messages, withTools: round < MaxToolRounds, token).ConfigureAwait(false);
                var message = reply["message"]!.AsObject();
                var calls = message["tool_calls"] as JsonArray;
                if (calls is null || calls.Count == 0)
                {
                    return new ChatAnswer(
                        (message["content"]?.GetValue<string>() ?? "").Trim(),
                        lookups,
                        tools.RecordedActions);
                }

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
            return new ChatAnswer("I couldn't finish working that out. Try a narrower request.", lookups, tools.RecordedActions);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new ChatAnswer("That took too long for the server's model. Try a shorter request.", [], []);
        }
        catch (HttpRequestException ex)
        {
            logger.LogWarning(ex, "Chat: Ollama call failed");
            return new ChatAnswer("I couldn't reach the AI model on the server. Check that Ollama is running.", [], []);
        }
        finally
        {
            OneAtATime.Release();
        }
    }

    public async Task<UndoActionResult> UndoActionAsync(int logId, IReadOnlyList<string> householdIds, CancellationToken ct)
    {
        var log = await db.AiActionLogs
            .FirstOrDefaultAsync(l => l.Id == logId && householdIds.Contains(l.UserId), ct)
            .ConfigureAwait(false);
        if (log is null) return new UndoActionResult(false, "Action log not found.");
        if (log.IsUndone) return new UndoActionResult(true, "Already undone.");

        try
        {
            switch (log.ActionType)
            {
                case "AddBill":
                {
                    var bill = await db.BillAlerts.FirstOrDefaultAsync(b => b.Id == log.EntityId && householdIds.Contains(b.UserId), ct).ConfigureAwait(false);
                    if (bill is not null) bill.IsActive = false;
                    break;
                }
                case "UpdateBill":
                case "DeleteBill":
                {
                    var snap = Deserialize<BillSnapshot>(log.BeforeJson);
                    var bill = await db.BillAlerts.FirstOrDefaultAsync(b => b.Id == log.EntityId && householdIds.Contains(b.UserId), ct).ConfigureAwait(false);
                    if (bill is not null && snap is not null)
                    {
                        bill.Name = snap.Name;
                        bill.Amount = snap.Amount;
                        bill.DayOfMonth = snap.DayOfMonth;
                        bill.LinkedDebtId = snap.LinkedDebtId;
                        bill.Notes = snap.Notes;
                        bill.IsActive = snap.IsActive;
                    }
                    break;
                }
                case "MarkBillPaid":
                {
                    var snap = Deserialize<BillPaymentUndoSnapshot>(log.BeforeJson);
                    var pmt = await db.BillPayments.FirstOrDefaultAsync(p => p.Id == log.EntityId, ct).ConfigureAwait(false);
                    if (pmt is not null)
                    {
                        if (snap is not null && snap.ExistedBefore)
                        {
                            pmt.Amount = snap.PrevPaymentAmount;
                            pmt.LinkedTransactionId = snap.PrevLinkedTransactionId;
                        }
                        else
                        {
                            db.BillPayments.Remove(pmt);
                        }
                    }
                    if (snap?.DebtId is int debtId && snap.PrevDebtBalance.HasValue)
                    {
                        var debt = await db.Debts.FirstOrDefaultAsync(d => d.Id == debtId && householdIds.Contains(d.UserId), ct).ConfigureAwait(false);
                        if (debt is not null)
                        {
                            debt.Balance = snap.PrevDebtBalance.Value;
                            debt.IsActive = snap.PrevDebtIsActive ?? (debt.Balance > 0m);
                            debt.UpdatedUtc = DateTime.UtcNow;
                        }
                    }
                    break;
                }
                case "AddTransaction":
                {
                    var tx = await db.ParsedTransactions.FirstOrDefaultAsync(t => t.Id == log.EntityId && householdIds.Contains(t.UserId), ct).ConfigureAwait(false);
                    if (tx is not null) db.ParsedTransactions.Remove(tx);
                    break;
                }
                case "UpdateTransaction":
                {
                    var snap = Deserialize<TxSnapshot>(log.BeforeJson);
                    var tx = await db.ParsedTransactions.FirstOrDefaultAsync(t => t.Id == log.EntityId && householdIds.Contains(t.UserId), ct).ConfigureAwait(false);
                    if (tx is not null && snap is not null)
                    {
                        tx.Description = snap.Description;
                        tx.Alias = snap.Alias;
                        tx.Amount = snap.Amount;
                        tx.Category = (ExpenseCategory)snap.Category;
                        tx.CategoryOverridden = snap.CategoryOverridden;
                        tx.Notes = snap.Notes;
                    }
                    break;
                }
                case "DeleteTransaction":
                {
                    var snap = Deserialize<TxSnapshot>(log.BeforeJson);
                    if (snap is not null)
                    {
                        db.ParsedTransactions.Add(new ParsedTransaction
                        {
                            UserId = snap.UserId,
                            PostedDate = DateOnly.ParseExact(snap.PostedDate, "yyyy-MM-dd", CultureInfo.InvariantCulture),
                            Description = snap.Description,
                            Alias = snap.Alias,
                            Amount = snap.Amount,
                            Category = (ExpenseCategory)snap.Category,
                            Source = (StatementSource)snap.Source,
                            SourceFileName = snap.SourceFileName,
                            DedupeHash = snap.DedupeHash,
                            CategoryOverridden = snap.CategoryOverridden,
                            Notes = snap.Notes,
                            PlaidTransactionId = snap.PlaidTransactionId
                        });
                    }
                    break;
                }
                case "AddDebt":
                {
                    var debt = await db.Debts.FirstOrDefaultAsync(d => d.Id == log.EntityId && householdIds.Contains(d.UserId), ct).ConfigureAwait(false);
                    if (debt is not null) db.Debts.Remove(debt);
                    break;
                }
                case "UpdateDebt":
                case "LogDebtPayment":
                case "MarkDebtPaid":
                case "ReopenDebt":
                {
                    var snap = Deserialize<DebtSnapshot>(log.BeforeJson);
                    var debt = await db.Debts.FirstOrDefaultAsync(d => d.Id == log.EntityId && householdIds.Contains(d.UserId), ct).ConfigureAwait(false);
                    if (debt is not null && snap is not null)
                    {
                        debt.CreditorName = snap.CreditorName;
                        debt.Type = (DebtType)snap.Type;
                        debt.Balance = snap.Balance;
                        debt.MinimumPayment = snap.MinimumPayment;
                        debt.InterestRate = snap.InterestRate;
                        debt.Notes = snap.Notes;
                        debt.IsActive = snap.IsActive;
                        debt.UpdatedUtc = DateTime.UtcNow;
                    }
                    break;
                }
                case "DeleteDebt":
                {
                    var snap = Deserialize<DebtSnapshot>(log.BeforeJson);
                    if (snap is not null)
                    {
                        db.Debts.Add(new Debt
                        {
                            UserId = snap.UserId,
                            CreditorName = snap.CreditorName,
                            Type = (DebtType)snap.Type,
                            Balance = snap.Balance,
                            MinimumPayment = snap.MinimumPayment,
                            InterestRate = snap.InterestRate,
                            Notes = snap.Notes,
                            IsActive = snap.IsActive,
                            AddedByName = snap.AddedByName,
                            UpdatedUtc = DateTime.UtcNow
                        });
                    }
                    break;
                }
                case "SetBudgetGoal":
                {
                    var snap = Deserialize<GoalSnapshot>(log.BeforeJson);
                    var goal = await db.BudgetGoals.FirstOrDefaultAsync(g => g.Id == log.EntityId && householdIds.Contains(g.UserId), ct).ConfigureAwait(false);
                    if (snap is null || !snap.ExistedBefore)
                    {
                        if (goal is not null) db.BudgetGoals.Remove(goal);
                    }
                    else if (goal is not null)
                    {
                        goal.MonthlyLimit = snap.MonthlyLimit;
                    }
                    else
                    {
                        db.BudgetGoals.Add(new BudgetGoal
                        {
                            UserId = snap.UserId,
                            Category = snap.Category,
                            Month = DateOnly.ParseExact(snap.Month, "yyyy-MM-dd", CultureInfo.InvariantCulture),
                            MonthlyLimit = snap.MonthlyLimit,
                            CreatedUtc = DateTime.UtcNow
                        });
                    }
                    break;
                }
                case "AddMerchantRule":
                {
                    var rule = await db.MerchantRules.FirstOrDefaultAsync(r => r.Id == log.EntityId && householdIds.Contains(r.UserId), ct).ConfigureAwait(false);
                    if (rule is not null) db.MerchantRules.Remove(rule);
                    break;
                }
                case "UnpayBill":
                {
                    var snap = Deserialize<UnpayBillUndoSnapshot>(log.BeforeJson);
                    if (snap is not null)
                    {
                        var monthKey = DateOnly.ParseExact(snap.Month, "yyyy-MM-dd", CultureInfo.InvariantCulture);
                        var exists = await db.BillPayments.AnyAsync(p => p.BillAlertId == snap.BillAlertId && p.Month == monthKey, ct).ConfigureAwait(false);
                        if (!exists)
                        {
                            db.BillPayments.Add(new BillPayment
                            {
                                BillAlertId = snap.BillAlertId,
                                Month = monthKey,
                                Amount = snap.Amount,
                                AcknowledgedByName = snap.AcknowledgedByName,
                                DebtDeducted = snap.DebtDeducted,
                                LinkedTransactionId = snap.LinkedTransactionId,
                                AcknowledgedUtc = DateTime.UtcNow
                            });
                        }
                        if (snap.DebtId.HasValue && snap.PrevDebtBalance.HasValue)
                        {
                            var debt = await db.Debts.FirstOrDefaultAsync(d => d.Id == snap.DebtId.Value && householdIds.Contains(d.UserId), ct).ConfigureAwait(false);
                            if (debt is not null)
                            {
                                debt.Balance = snap.PrevDebtBalance.Value;
                                if (snap.PrevDebtIsActive.HasValue) debt.IsActive = snap.PrevDebtIsActive.Value;
                                debt.UpdatedUtc = DateTime.UtcNow;
                            }
                        }
                    }
                    break;
                }
                default:
                    return new UndoActionResult(false, $"Cannot undo action type {log.ActionType}.");
            }

            log.IsUndone = true;
            log.UndoneUtc = DateTime.UtcNow;
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            return new UndoActionResult(true, $"Undone: {log.Summary}");
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to undo AI action {LogId}", logId);
            return new UndoActionResult(false, "Could not undo this action.");
        }
    }

    private async Task<string> SystemPromptAsync(ChatTools tools, string householdId, CancellationToken ct)
    {
        var (first, last) = await tools.DataRangeAsync(ct).ConfigureAwait(false);
        var today = DateOnly.FromDateTime(DateTime.Today);

        var memories = await db.AiMemories.AsNoTracking()
            .Where(m => m.HouseholdId == householdId)
            .OrderByDescending(m => m.CreatedUtc)
            .Take(25)
            .Select(m => m.Note)
            .ToListAsync(ct).ConfigureAwait(false);

        var memoryBlock = memories.Count == 0
            ? ""
            : "\n\nSaved household rules & verified corrections (ALWAYS follow these):\n" +
              string.Join("\n", memories.Select(m => $"- {m}"));

        return $"""
            You are the AI Budget Assistant inside a personal budget app. Today is {today:yyyy-MM-dd}.
            The household has transactions from {first ?? "(none yet)"} to {last ?? "(none yet)"}.

            You can BOTH answer questions AND take actions on bills, transactions, debts, budget goals, and merchant rules using your tools. Every write action is tagged as AI-generated and logged with 1-click Undo.

            Rules:
            - Always read real numbers and IDs from tools. Never guess balances, totals, or IDs. Quote tool amounts in dollars.
            - "Spending" excludes income and transfers between the household's own accounts (card payments, moves to savings). Refunds are already netted out.
            - Month arguments use YYYY-MM. Date arguments use YYYY-MM-DD (default to {today:yyyy-MM-dd} when the user says "today" or omits a date for a new transaction).
            - When adding a bill (e.g. "add Toyota bill"):
              1. ALWAYS call list_bills first to check if a matching bill already exists. Also call debts_and_assets if it might link to a debt.
              2. If it already exists, tell the user its current details and ask if they want to update it, mark it paid, or delete it.
              3. If it does NOT exist and required info is missing (especially due day of month 1-31, typical amount, or whether to link a debt), ask concise follow-up questions before calling add_bill.
            - When marking a bill paid or linking a transaction to a bill: call list_bills (and find_transactions if linking) first to get exact IDs, then call mark_bill_paid. To undo a mistaken bill payment or unlink a wrong transaction from a bill, call unpay_bill.
            - SAFETY CROSS-CHECK FOR DELETES: Never delete a bill, transaction, or debt on the first mention. First look up the exact item, state its name, amount, and date, and ask the user to confirm. Only pass confirm: true after the user explicitly confirms in a follow-up message.
            - After any write action, clearly confirm what was saved/updated/deleted in 1-3 short sentences.{memoryBlock}
            """;
    }

    private async Task<JsonObject> CallOllamaAsync(JsonArray messages, bool withTools, CancellationToken ct)
    {
        var body = new JsonObject
        {
            ["model"] = _opt.Model,
            ["stream"] = false,
            ["messages"] = messages.DeepClone(),
            ["options"] = new JsonObject { ["temperature"] = 0.1, ["num_ctx"] = 12288 },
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

    private static T? Deserialize<T>(string? json) =>
        string.IsNullOrWhiteSpace(json) ? default : JsonSerializer.Deserialize<T>(json, SnapJson);

    private static JsonObject Msg(string role, string content) => new() { ["role"] = role, ["content"] = content };
    private static string Clip(string s, int max) => s.Length > max ? s[..max] : s;

    internal sealed record BillSnapshot(string Name, decimal? Amount, int DayOfMonth, int? LinkedDebtId, string Notes, bool IsActive);
    internal sealed record BillPaymentUndoSnapshot(bool ExistedBefore, decimal PrevPaymentAmount, int? PrevLinkedTransactionId, int? DebtId, decimal? PrevDebtBalance, bool? PrevDebtIsActive);
    internal sealed record UnpayBillUndoSnapshot(int BillAlertId, string Month, decimal Amount, string AcknowledgedByName, bool DebtDeducted, int? LinkedTransactionId, int? DebtId, decimal? PrevDebtBalance, bool? PrevDebtIsActive);
    internal sealed record TxSnapshot(string UserId, string PostedDate, string Description, string? Alias, decimal Amount, int Category, int Source, string SourceFileName, string DedupeHash, bool CategoryOverridden, string? Notes, string? PlaidTransactionId);
    internal sealed record DebtSnapshot(string UserId, string CreditorName, int Type, decimal Balance, decimal MinimumPayment, decimal InterestRate, string Notes, bool IsActive, string AddedByName);
    internal sealed record GoalSnapshot(bool ExistedBefore, string UserId, int Category, string Month, decimal MonthlyLimit);
}

/// <summary>Read and write tools the chat model may invoke. All arithmetic, AI attribution, and audit logs happen here.</summary>
internal sealed class ChatTools(
    BudgetDbContext db,
    AiClassificationService aiClassify,
    BudgetEtlService etl,
    string userId,
    string displayName,
    IReadOnlyList<string> householdIds)
{
    private static readonly CultureInfo Usd = CultureInfo.GetCultureInfo("en-US");
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = false };
    private Dictionary<int, string>? _names;
    private readonly List<ChatActionSummary> _actions = [];
    public IReadOnlyList<ChatActionSummary> RecordedActions => _actions;

    private string AiStamp => $"AI Assistant ({displayName})";

    public static JsonArray Definitions() =>
    [
        // ── Read tools ───────────────────────────────────────────────────────
        Tool("spending_summary",
            "Spending, income and net per month for a range of months, with totals, monthly averages and each category's total.",
            Props(("start_month", "string", "First month, YYYY-MM"), ("end_month", "string", "Last month, YYYY-MM")),
            "start_month", "end_month"),
        Tool("category_spending",
            "One category's spending per month in a range, with total, monthly average, change, and top merchants.",
            Props(("category", "string", "Category name, e.g. Groceries, Dining, Utilities, Investments"),
                  ("start_month", "string", "YYYY-MM"), ("end_month", "string", "YYYY-MM")),
            "category", "start_month", "end_month"),
        Tool("find_transactions",
            "Search transactions by words, category, dates, or min amount. Returns transaction_id, date, description, amount, and category for up to 25 matches.",
            Props(("text", "string", "Words in description or alias (optional)"),
                  ("category", "string", "Category name (optional)"),
                  ("start_date", "string", "YYYY-MM-DD (optional)"), ("end_date", "string", "YYYY-MM-DD (optional)"),
                  ("min_amount", "number", "Minimum dollar amount (optional)"))),
        Tool("list_categories", "All built-in and custom category names this household uses.", Props()),
        Tool("debts_and_assets", "Active and paid-off debts (with debt_id, balance, minimum payment, APR) and assets, with totals and net worth.", Props()),
        Tool("list_bills", "All active household bills with bill_id, name, amount, due day_of_month, linked_debt, whether paid this month, and linked transaction.", Props()),

        // ── Bill action tools ────────────────────────────────────────────────
        Tool("add_bill",
            "Create a new recurring monthly bill. Always call list_bills first to check if it already exists, and ask for missing details like day_of_month before calling.",
            Props(("name", "string", "Bill name, e.g. 'Toyota Financial', 'MetroPCS Phone'"),
                  ("day_of_month", "integer", "Due day of month (1-28, or 31 for end of month)"),
                  ("amount", "number", "Typical monthly dollar amount (optional, omit if variable)"),
                  ("linked_debt_id", "integer", "Optional debt_id from debts_and_assets to auto-deduct when paid"),
                  ("notes", "string", "Optional notes, e.g. 'Paid from wife account'")),
            "name", "day_of_month"),
        Tool("update_or_delete_bill",
            "Update or delete an existing bill by bill_id. For action='delete', pass confirm=true ONLY after the user explicitly confirmed.",
            Props(("bill_id", "integer", "The bill_id from list_bills"),
                  ("action", "string", "'update' or 'delete'"),
                  ("confirm", "boolean", "Must be true for delete after user explicitly confirms"),
                  ("name", "string", "New name (optional)"),
                  ("day_of_month", "integer", "New due day 1-31 (optional)"),
                  ("amount", "number", "New typical amount (optional)"),
                  ("linked_debt_id", "integer", "Link to a debt_id, or 0 to unlink (optional)"),
                  ("notes", "string", "New notes (optional)")),
            "bill_id", "action"),
        Tool("mark_bill_paid",
            "Mark a bill as paid for this month and/or link an existing transaction_id to it. Also auto-deducts from any linked debt.",
            Props(("bill_id", "integer", "The bill_id from list_bills"),
                  ("amount", "number", "Amount paid in dollars (optional; defaults to linked transaction amount or bill amount)"),
                  ("transaction_id", "integer", "Optional transaction_id from find_transactions to link to this bill payment")),
            "bill_id"),
        Tool("unpay_bill",
            "Undo a bill's payment for the current month (unlinking any mistakenly linked transaction and restoring any debt balance that was deducted).",
            Props(("bill_id", "integer", "The bill_id from list_bills")),
            "bill_id"),

        // ── Transaction, Debt, Budget Goal & Rule action tools ───────────────
        Tool("add_transaction",
            "Add a new transaction (expense or income) directly to the budget.",
            Props(("description", "string", "Merchant or description, e.g. 'Toyota Car Payment', 'HEB Groceries'"),
                  ("amount", "number", "Positive dollar amount"),
                  ("category", "string", "Category name from list_categories (use 'Income' for income, 'Investments' for Robinhood/Coinbase, etc.)"),
                  ("date", "string", "Date YYYY-MM-DD (optional; defaults to today)"),
                  ("notes", "string", "Optional note")),
            "description", "amount", "category"),
        Tool("update_or_delete_transaction",
            "Edit (recategorize, rename alias, update amount or notes) or delete a transaction by transaction_id. For action='delete', pass confirm=true ONLY after user confirms.",
            Props(("transaction_id", "integer", "The transaction_id from find_transactions"),
                  ("action", "string", "'update' or 'delete'"),
                  ("confirm", "boolean", "Must be true for delete after user explicitly confirms"),
                  ("category", "string", "New category name (optional)"),
                  ("alias", "string", "Friendly display name (optional)"),
                  ("amount", "number", "New positive dollar amount (optional)"),
                  ("notes", "string", "Notes (optional)")),
            "transaction_id", "action"),
        Tool("manage_debt",
            "Add, update, log a payment on, mark paid off, reopen, or delete a debt. For action='delete', pass confirm=true ONLY after user confirms.",
            Props(("action", "string", "One of: 'add', 'log_payment', 'update', 'mark_paid', 'reopen', 'delete'"),
                  ("confirm", "boolean", "Must be true for delete after user explicitly confirms"),
                  ("debt_id", "integer", "Required for log_payment, update, mark_paid, reopen, delete (get from debts_and_assets)"),
                  ("creditor_name", "string", "Creditor name"),
                  ("type", "string", "'CreditCard', 'AutoLoan', 'PersonalLoan', or 'Other' (optional)"),
                  ("balance", "number", "Current balance in dollars (for add, update, or reopen)"),
                  ("payment_amount", "number", "Payment amount to subtract from balance (for log_payment)"),
                  ("minimum_payment", "number", "Monthly minimum payment (optional)"),
                  ("interest_rate", "number", "APR percent (optional)"),
                  ("notes", "string", "Optional notes")),
            "action"),
        Tool("set_budget_goal",
            "Set or update a monthly budget limit for a category (set monthly_limit to 0 to remove).",
            Props(("category", "string", "Category name from list_categories"),
                  ("monthly_limit", "number", "Monthly dollar limit (0 removes the goal)"),
                  ("month", "string", "Month YYYY-MM (optional; defaults to current month)")),
            "category", "monthly_limit"),
        Tool("add_merchant_rule",
            "Create a merchant auto-rename and auto-categorize rule and immediately apply it to existing transactions.",
            Props(("keyword", "string", "Text to match in bank descriptions, e.g. 'metro', 'mustang'"),
                  ("category", "string", "Category name from list_categories"),
                  ("alias", "string", "Optional friendly name to display instead of raw bank text")),
            "keyword", "category"),
    ];

    public string Describe(string name, JsonObject a) => name switch
    {
        "spending_summary"            => $"Spending summary {Str(a, "start_month")} to {Str(a, "end_month")}",
        "category_spending"           => $"{Str(a, "category")} spending {Str(a, "start_month")} to {Str(a, "end_month")}",
        "find_transactions"           => "Transaction search" + (Str(a, "text") is { Length: > 0 } t ? $" \"{t}\"" : "") +
                                         (Str(a, "category") is { Length: > 0 } c ? $" in {c}" : ""),
        "list_categories"             => "Category list",
        "debts_and_assets"            => "Debts and assets",
        "list_bills"                  => "Bills list",
        "add_bill"                    => $"Add bill \"{Str(a, "name")}\"",
        "update_or_delete_bill"       => $"{Str(a, "action")} bill #{Int(a, "bill_id")}",
        "mark_bill_paid"              => $"Mark bill #{Int(a, "bill_id")} paid",
        "unpay_bill"                  => $"Unlink / unpay bill #{Int(a, "bill_id")}",
        "add_transaction"             => $"Add transaction \"{Str(a, "description")}\"",
        "update_or_delete_transaction"=> $"{Str(a, "action")} transaction #{Int(a, "transaction_id")}",
        "manage_debt"                 => $"Debt: {Str(a, "action")}",
        "set_budget_goal"             => $"Budget goal: {Str(a, "category")}",
        "add_merchant_rule"           => $"Rule \"{Str(a, "keyword")}\"",
        _ => name
    };

    public async Task<string> RunAsync(string name, JsonObject a, CancellationToken ct)
    {
        try
        {
            object result = name switch
            {
                "spending_summary"             => await SpendingSummaryAsync(Month(a, "start_month"), Month(a, "end_month"), ct),
                "category_spending"            => await CategorySpendingAsync(Str(a, "category"), Month(a, "start_month"), Month(a, "end_month"), ct),
                "find_transactions"            => await FindAsync(a, ct),
                "list_categories"              => (await NamesAsync(ct)).Values.Order().ToList(),
                "debts_and_assets"             => await DebtsAndAssetsAsync(ct),
                "list_bills"                   => await ListBillsAsync(ct),
                "add_bill"                     => await AddBillAsync(a, ct),
                "update_or_delete_bill"        => await UpdateOrDeleteBillAsync(a, ct),
                "mark_bill_paid"               => await MarkBillPaidAsync(a, ct),
                "unpay_bill"                   => await UnpayBillAsync(a, ct),
                "add_transaction"              => await AddTransactionAsync(a, ct),
                "update_or_delete_transaction" => await UpdateOrDeleteTransactionAsync(a, ct),
                "manage_debt"                  => await ManageDebtAsync(a, ct),
                "set_budget_goal"              => await SetBudgetGoalAsync(a, ct),
                "add_merchant_rule"            => await AddMerchantRuleAsync(a, ct),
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

    private async Task<int> RecordActionAsync(
        string actionType, string entityType, int entityId, string summary, object? beforeObj, object? afterObj, CancellationToken ct)
    {
        var log = new AiActionLog
        {
            UserId = userId,
            ActionType = actionType,
            EntityType = entityType,
            EntityId = entityId,
            Summary = summary.Length <= 500 ? summary : summary[..500],
            BeforeJson = beforeObj is null ? null : JsonSerializer.Serialize(beforeObj, Json),
            AfterJson = afterObj is null ? null : JsonSerializer.Serialize(afterObj, Json),
            CreatedUtc = DateTime.UtcNow
        };
        db.AiActionLogs.Add(log);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        _actions.Add(new ChatActionSummary(log.Id, log.Summary, false));
        return log.Id;
    }

    // ── Read tools ───────────────────────────────────────────────────────────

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
        var min = Dec(a, "min_amount");
        ExpenseCategory? cat = catName.Length > 0 ? await ResolveCategoryAsync(catName, ct).ConfigureAwait(false) : null;

        var q = db.ParsedTransactions.AsNoTracking()
            .Where(t => householdIds.Contains(t.UserId) && !t.IsSplit && t.PostedDate >= start && t.PostedDate <= end);
        if (cat is not null) q = q.Where(t => t.Category == cat);
        var all = await q.Select(t => new { t.Id, t.PostedDate, t.Description, t.Alias, t.Amount, t.Category }).ToListAsync(ct).ConfigureAwait(false);
        if (min is not null) all = all.Where(t => Math.Abs(t.Amount) >= min).ToList();

        var names = await NamesAsync(ct).ConfigureAwait(false);
        if (text.Length > 0)
        {
            var words = text.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            all = all.Where(t =>
            {
                var hay = $"{t.Description} {t.Alias} {Name(names, t.Category)}";
                return words.All(w => hay.Contains(w, StringComparison.OrdinalIgnoreCase));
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
            transactions = all.OrderByDescending(t => t.PostedDate).ThenByDescending(t => Math.Abs(t.Amount)).Take(25).Select(t => new
            {
                transaction_id = t.Id,
                date = t.PostedDate.ToString("yyyy-MM-dd"),
                description = t.Alias ?? t.Description,
                raw_description = t.Description,
                amount = Money(t.Amount),
                category = Name(names, t.Category),
            }),
        };
    }

    private async Task<object> DebtsAndAssetsAsync(CancellationToken ct)
    {
        var allDebts = await db.Debts.AsNoTracking()
            .Where(x => householdIds.Contains(x.UserId))
            .OrderByDescending(x => x.IsActive).ThenBy(x => x.CreditorName)
            .ToListAsync(ct).ConfigureAwait(false);
        var activeDebts = allDebts.Where(d => d.IsActive).ToList();
        var assets = await db.Assets.AsNoTracking().Where(x => householdIds.Contains(x.UserId)).ToListAsync(ct).ConfigureAwait(false);
        return new
        {
            active_debts = activeDebts.Select(x => new
            {
                debt_id = x.Id,
                name = x.CreditorName,
                type = x.Type.ToString(),
                balance = Money(x.Balance),
                minimum_payment = Money(x.MinimumPayment),
                interest_rate_percent = x.InterestRate,
                notes = x.Notes
            }),
            paid_off_debts = allDebts.Where(d => !d.IsActive).Select(x => new
            {
                debt_id = x.Id,
                name = x.CreditorName,
                type = x.Type.ToString(),
                notes = x.Notes
            }),
            total_debt = Money(activeDebts.Sum(x => x.Balance)),
            total_minimum_payments = Money(activeDebts.Sum(x => x.MinimumPayment)),
            assets = assets.Select(x => new { name = x.Name, type = x.Type.ToString(), value = Money(x.Value) }),
            total_assets = Money(assets.Sum(x => x.Value)),
            net_worth = Money(assets.Sum(x => x.Value) - activeDebts.Sum(x => x.Balance)),
        };
    }

    private async Task<object> ListBillsAsync(CancellationToken ct)
    {
        await etl.AutoMatchBillsAsync(userId, null, ct).ConfigureAwait(false);

        var today = DateOnly.FromDateTime(DateTime.Today);
        var monthStart = new DateOnly(today.Year, today.Month, 1);

        var bills = await db.BillAlerts
            .Where(b => householdIds.Contains(b.UserId) && b.IsActive)
            .Include(b => b.LinkedDebt)
            .Include(b => b.Payments.Where(p => p.Month == monthStart))
                .ThenInclude(p => p.LinkedTransaction)
            .OrderBy(b => b.DayOfMonth == 31 ? 32 : b.DayOfMonth)
            .AsNoTracking()
            .ToListAsync(ct).ConfigureAwait(false);

        return new
        {
            month = monthStart.ToString("yyyy-MM"),
            count = bills.Count,
            paid_count = bills.Count(b => b.Payments.Any()),
            unpaid_count = bills.Count(b => !b.Payments.Any()),
            bills = bills.Select(b =>
            {
                var pmt = b.Payments.FirstOrDefault();
                return new
                {
                    bill_id = b.Id,
                    name = b.Name,
                    amount = b.Amount.HasValue ? Money(b.Amount.Value) : "variable",
                    day_of_month = b.DayOfMonth == 31 ? "end of month (31)" : b.DayOfMonth.ToString(CultureInfo.InvariantCulture),
                    linked_debt_id = b.LinkedDebtId,
                    linked_debt = b.LinkedDebt?.CreditorName,
                    paid_this_month = pmt is not null,
                    paid_amount = pmt is not null ? Money(pmt.Amount) : null,
                    linked_transaction_id = pmt?.LinkedTransactionId,
                    linked_transaction = pmt?.LinkedTransaction is null ? null : (pmt.LinkedTransaction.Alias ?? pmt.LinkedTransaction.Description),
                    notes = b.Notes
                };
            })
        };
    }

    // ── Write tools (all AI-attributed & logged for 1-click Undo) ────────────

    private async Task<object> AddBillAsync(JsonObject a, CancellationToken ct)
    {
        var name = Str(a, "name").Trim();
        if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("Bill name is required.");

        var day = Int(a, "day_of_month") ?? throw new ArgumentException("day_of_month (1-31) is required.");
        if (day < 1 || day > 31) throw new ArgumentException("day_of_month must be between 1 and 31.");

        var existing = await db.BillAlerts.AsNoTracking()
            .FirstOrDefaultAsync(b => householdIds.Contains(b.UserId) && b.IsActive &&
                b.Name.ToLower() == name.ToLower(), ct).ConfigureAwait(false);
        if (existing is not null)
            return new { already_exists = true, bill_id = existing.Id, name = existing.Name, day_of_month = existing.DayOfMonth, amount = existing.Amount.HasValue ? Money(existing.Amount.Value) : "variable" };

        var amount = Dec(a, "amount");
        if (amount.HasValue && amount.Value <= 0m) amount = null;

        var linkedDebtId = Int(a, "linked_debt_id");
        if (linkedDebtId.HasValue && linkedDebtId.Value > 0)
        {
            var validDebt = await db.Debts.AnyAsync(d => d.Id == linkedDebtId.Value && householdIds.Contains(d.UserId), ct).ConfigureAwait(false);
            if (!validDebt) linkedDebtId = null;
        }
        else linkedDebtId = null;

        var bill = new BillAlert
        {
            UserId = userId,
            Name = name,
            Amount = amount,
            DayOfMonth = day,
            LinkedDebtId = linkedDebtId,
            Notes = Str(a, "notes").Trim(),
            AddedByName = AiStamp,
            IsActive = true
        };
        db.BillAlerts.Add(bill);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);

        var amtDesc = bill.Amount.HasValue ? $", {Money(bill.Amount.Value)}" : "";
        var logId = await RecordActionAsync(
            "AddBill", "BillAlert", bill.Id,
            $"Added bill \"{bill.Name}\" (due day {bill.DayOfMonth}{amtDesc})",
            null,
            new ChatService.BillSnapshot(bill.Name, bill.Amount, bill.DayOfMonth, bill.LinkedDebtId, bill.Notes, bill.IsActive),
            ct).ConfigureAwait(false);

        var autoMatched = await etl.AutoMatchBillsAsync(userId, null, ct).ConfigureAwait(false);

        return new
        {
            ok = true,
            log_id = logId,
            bill_id = bill.Id,
            name = bill.Name,
            day_of_month = bill.DayOfMonth,
            amount = bill.Amount.HasValue ? Money(bill.Amount.Value) : "variable",
            linked_debt_id = bill.LinkedDebtId,
            auto_matched_this_month = autoMatched > 0
        };
    }

    private async Task<object> UpdateOrDeleteBillAsync(JsonObject a, CancellationToken ct)
    {
        var billId = Int(a, "bill_id") ?? throw new ArgumentException("bill_id is required.");
        var action = Str(a, "action").Trim().ToLowerInvariant();
        var bill = await db.BillAlerts
            .FirstOrDefaultAsync(b => b.Id == billId && householdIds.Contains(b.UserId) && b.IsActive, ct)
            .ConfigureAwait(false);
        if (bill is null) throw new ArgumentException($"Active bill #{billId} not found.");

        var before = new ChatService.BillSnapshot(bill.Name, bill.Amount, bill.DayOfMonth, bill.LinkedDebtId, bill.Notes, bill.IsActive);

        if (action == "delete")
        {
            if (!Bool(a, "confirm"))
            {
                return new
                {
                    needs_confirmation = true,
                    message = $"Ask the user to confirm before deleting bill \"{bill.Name}\" (due day {bill.DayOfMonth}, {(bill.Amount.HasValue ? Money(bill.Amount.Value) : "variable")})."
                };
            }
            bill.IsActive = false;
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            var delLogId = await RecordActionAsync(
                "DeleteBill", "BillAlert", bill.Id,
                $"Deleted bill \"{bill.Name}\"",
                before, null, ct).ConfigureAwait(false);
            return new { ok = true, log_id = delLogId, deleted = true, bill_id = bill.Id, name = bill.Name };
        }

        if (action != "update")
            throw new ArgumentException("action must be 'update' or 'delete'.");

        var newName = Str(a, "name").Trim();
        if (!string.IsNullOrWhiteSpace(newName)) bill.Name = newName;

        var newDay = Int(a, "day_of_month");
        if (newDay.HasValue)
        {
            if (newDay.Value < 1 || newDay.Value > 31) throw new ArgumentException("day_of_month must be 1-31.");
            bill.DayOfMonth = newDay.Value;
        }

        var newAmount = Dec(a, "amount");
        if (newAmount.HasValue) bill.Amount = newAmount.Value > 0 ? newAmount.Value : null;

        var newDebtId = Int(a, "linked_debt_id");
        if (newDebtId.HasValue)
        {
            if (newDebtId.Value <= 0) bill.LinkedDebtId = null;
            else if (await db.Debts.AnyAsync(d => d.Id == newDebtId.Value && householdIds.Contains(d.UserId), ct).ConfigureAwait(false))
                bill.LinkedDebtId = newDebtId.Value;
        }

        if (a.ContainsKey("notes")) bill.Notes = Str(a, "notes").Trim();

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        var after = new ChatService.BillSnapshot(bill.Name, bill.Amount, bill.DayOfMonth, bill.LinkedDebtId, bill.Notes, bill.IsActive);
        var logId = await RecordActionAsync(
            "UpdateBill", "BillAlert", bill.Id,
            $"Updated bill \"{bill.Name}\" (due day {bill.DayOfMonth})",
            before, after, ct).ConfigureAwait(false);

        return new
        {
            ok = true,
            log_id = logId,
            bill_id = bill.Id,
            name = bill.Name,
            day_of_month = bill.DayOfMonth,
            amount = bill.Amount.HasValue ? Money(bill.Amount.Value) : "variable",
            linked_debt_id = bill.LinkedDebtId,
            notes = bill.Notes
        };
    }

    private async Task<object> MarkBillPaidAsync(JsonObject a, CancellationToken ct)
    {
        var billId = Int(a, "bill_id") ?? throw new ArgumentException("bill_id is required.");
        var txId = Int(a, "transaction_id");

        var today = DateOnly.FromDateTime(DateTime.Today);
        var monthKey = new DateOnly(today.Year, today.Month, 1);

        var bill = await db.BillAlerts
            .Include(b => b.LinkedDebt)
            .Include(b => b.Payments.Where(p => p.Month == monthKey))
            .FirstOrDefaultAsync(b => b.Id == billId && householdIds.Contains(b.UserId) && b.IsActive, ct)
            .ConfigureAwait(false);
        if (bill is null) throw new ArgumentException($"Active bill #{billId} not found.");

        ParsedTransaction? linkedTx = null;
        if (txId.HasValue && txId.Value > 0)
        {
            linkedTx = await db.ParsedTransactions
                .FirstOrDefaultAsync(t => t.Id == txId.Value && householdIds.Contains(t.UserId), ct)
                .ConfigureAwait(false);
            if (linkedTx is null) throw new ArgumentException($"Transaction #{txId.Value} not found.");
        }

        var paidAmount = Dec(a, "amount") ?? (linkedTx is not null ? Math.Abs(linkedTx.Amount) : bill.Amount ?? 0m);
        if (paidAmount < 0m) paidAmount = Math.Abs(paidAmount);

        var existing = bill.Payments.FirstOrDefault(p => p.Month == monthKey);
        if (existing is not null)
        {
            var beforeSnap = new ChatService.BillPaymentUndoSnapshot(true, existing.Amount, existing.LinkedTransactionId, null, null, null);
            if (linkedTx is not null) existing.LinkedTransactionId = linkedTx.Id;
            if (paidAmount > 0m) existing.Amount = paidAmount;
            await db.SaveChangesAsync(ct).ConfigureAwait(false);

            var updLogId = await RecordActionAsync(
                "MarkBillPaid", "BillPayment", existing.Id,
                linkedTx is not null
                    ? $"Linked transaction \"{linkedTx.Alias ?? linkedTx.Description}\" to bill \"{bill.Name}\""
                    : $"Updated payment on bill \"{bill.Name}\" ({Money(existing.Amount)})",
                beforeSnap, new { existing.Amount, existing.LinkedTransactionId }, ct).ConfigureAwait(false);

            return new
            {
                ok = true,
                log_id = updLogId,
                already_paid = true,
                bill_id = bill.Id,
                bill_name = bill.Name,
                amount = Money(existing.Amount),
                linked_transaction_id = existing.LinkedTransactionId,
                linked_transaction = linkedTx is not null ? (linkedTx.Alias ?? linkedTx.Description) : null
            };
        }

        var deductedDebt = false;
        decimal? prevDebtBal = null;
        bool? prevDebtActive = null;
        int? affectedDebtId = null;
        decimal? newDebtBalance = null;
        if (bill.LinkedDebtId.HasValue && paidAmount > 0m)
        {
            var debt = bill.LinkedDebt
                ?? await db.Debts.FindAsync(new object[] { bill.LinkedDebtId.Value }, ct).ConfigureAwait(false);
            if (debt is not null && householdIds.Contains(debt.UserId))
            {
                affectedDebtId = debt.Id;
                prevDebtBal = debt.Balance;
                prevDebtActive = debt.IsActive;
                debt.Balance = Math.Max(0m, debt.Balance - paidAmount);
                if (debt.Balance == 0m) debt.IsActive = false;
                debt.UpdatedUtc = DateTime.UtcNow;
                deductedDebt = true;
                newDebtBalance = debt.Balance;
            }
        }

        var payment = new BillPayment
        {
            BillAlertId = bill.Id,
            Month = monthKey,
            Amount = paidAmount,
            AcknowledgedByName = AiStamp,
            DebtDeducted = deductedDebt,
            LinkedTransactionId = linkedTx?.Id
        };
        db.BillPayments.Add(payment);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);

        var logId = await RecordActionAsync(
            "MarkBillPaid", "BillPayment", payment.Id,
            $"Marked bill \"{bill.Name}\" paid ({Money(paidAmount)})",
            new ChatService.BillPaymentUndoSnapshot(false, 0m, null, affectedDebtId, prevDebtBal, prevDebtActive),
            new { payment.BillAlertId, payment.Amount, payment.LinkedTransactionId },
            ct).ConfigureAwait(false);

        return new
        {
            ok = true,
            log_id = logId,
            bill_id = bill.Id,
            bill_name = bill.Name,
            month = monthKey.ToString("yyyy-MM"),
            amount = Money(paidAmount),
            linked_transaction_id = linkedTx?.Id,
            linked_transaction = linkedTx is not null ? (linkedTx.Alias ?? linkedTx.Description) : null,
            debt_deducted = deductedDebt,
            remaining_debt_balance = newDebtBalance.HasValue ? Money(newDebtBalance.Value) : null
        };
    }

    private async Task<object> UnpayBillAsync(JsonObject a, CancellationToken ct)
    {
        var billId = Int(a, "bill_id") ?? throw new ArgumentException("bill_id is required.");
        var today = DateOnly.FromDateTime(DateTime.Today);
        var monthKey = new DateOnly(today.Year, today.Month, 1);

        var bill = await db.BillAlerts
            .Include(b => b.LinkedDebt)
            .Include(b => b.Payments.Where(p => p.Month == monthKey))
            .FirstOrDefaultAsync(b => b.Id == billId && householdIds.Contains(b.UserId) && b.IsActive, ct)
            .ConfigureAwait(false);
        if (bill is null) throw new ArgumentException($"Active bill #{billId} not found.");

        var existing = bill.Payments.FirstOrDefault(p => p.Month == monthKey);
        if (existing is null)
            return new { ok = true, already_unpaid = true, bill_id = bill.Id, bill_name = bill.Name };

        int? affectedDebtId = null;
        decimal? prevDebtBal = null;
        bool? prevDebtActive = null;
        decimal? restoredDebtBal = null;

        if (existing.DebtDeducted && bill.LinkedDebtId.HasValue && existing.Amount > 0m)
        {
            var debt = bill.LinkedDebt
                ?? await db.Debts.FindAsync(new object[] { bill.LinkedDebtId.Value }, ct).ConfigureAwait(false);
            if (debt is not null && householdIds.Contains(debt.UserId))
            {
                affectedDebtId = debt.Id;
                prevDebtBal = debt.Balance;
                prevDebtActive = debt.IsActive;
                debt.Balance += existing.Amount;
                if (debt.Balance > 0m) debt.IsActive = true;
                debt.UpdatedUtc = DateTime.UtcNow;
                restoredDebtBal = debt.Balance;
            }
        }

        var snap = new ChatService.UnpayBillUndoSnapshot(
            existing.BillAlertId, existing.Month.ToString("yyyy-MM-dd"), existing.Amount,
            existing.AcknowledgedByName, existing.DebtDeducted, existing.LinkedTransactionId,
            affectedDebtId, prevDebtBal, prevDebtActive);

        var removedId = existing.Id;
        var removedAmt = existing.Amount;
        db.BillPayments.Remove(existing);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);

        var logId = await RecordActionAsync(
            "UnpayBill", "BillPayment", removedId,
            $"Unmarked / unlinked payment ({Money(removedAmt)}) on bill \"{bill.Name}\"",
            snap, null, ct).ConfigureAwait(false);

        return new
        {
            ok = true,
            log_id = logId,
            bill_id = bill.Id,
            bill_name = bill.Name,
            removed_payment_amount = Money(removedAmt),
            restored_debt_balance = restoredDebtBal.HasValue ? Money(restoredDebtBal.Value) : null
        };
    }

    private async Task<object> AddTransactionAsync(JsonObject a, CancellationToken ct)
    {
        var desc = Str(a, "description").Trim();
        if (string.IsNullOrWhiteSpace(desc)) throw new ArgumentException("description is required.");
        var amount = Dec(a, "amount") ?? throw new ArgumentException("amount is required.");
        if (amount <= 0m) throw new ArgumentException("amount must be greater than 0.");

        var catName = Str(a, "category").Trim();
        var cat = string.IsNullOrWhiteSpace(catName)
            ? ExpenseCategory.Uncategorized
            : await ResolveCategoryAsync(catName, ct).ConfigureAwait(false);

        var date = Date(a, "date") ?? DateOnly.FromDateTime(DateTime.Today);
        var notes = Str(a, "notes").Trim();
        var uniqueRef = $"ai_chat:{Guid.NewGuid():N}";
        var hash = ExpenseClassifier.ComputeDedupeHash(date, amount, desc, uniqueRef, userId);

        var tx = new ParsedTransaction
        {
            UserId = userId,
            PostedDate = date,
            Description = desc.Length <= 512 ? desc : desc[..512],
            Amount = amount,
            Category = cat,
            Source = StatementSource.Unknown,
            SourceFileName = "ai_chat",
            DedupeHash = hash,
            CategoryOverridden = true,
            Notes = string.IsNullOrWhiteSpace(notes) ? "Added by AI Assistant" : notes
        };
        db.ParsedTransactions.Add(tx);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);

        var names = await NamesAsync(ct).ConfigureAwait(false);
        var logId = await RecordActionAsync(
            "AddTransaction", "ParsedTransaction", tx.Id,
            $"Added transaction \"{tx.Description}\" ({Money(tx.Amount)}, {Name(names, tx.Category)})",
            null, new { tx.Id, tx.Description, tx.Amount, Category = Name(names, tx.Category) }, ct).ConfigureAwait(false);

        await etl.AutoMatchBillsAsync(userId, null, ct).ConfigureAwait(false);

        return new
        {
            ok = true,
            log_id = logId,
            transaction_id = tx.Id,
            date = tx.PostedDate.ToString("yyyy-MM-dd"),
            description = tx.Description,
            amount = Money(tx.Amount),
            category = Name(names, tx.Category)
        };
    }

    private async Task<object> UpdateOrDeleteTransactionAsync(JsonObject a, CancellationToken ct)
    {
        var txId = Int(a, "transaction_id") ?? throw new ArgumentException("transaction_id is required.");
        var action = Str(a, "action").Trim().ToLowerInvariant();

        var tx = await db.ParsedTransactions
            .FirstOrDefaultAsync(t => t.Id == txId && householdIds.Contains(t.UserId), ct)
            .ConfigureAwait(false);
        if (tx is null) throw new ArgumentException($"Transaction #{txId} not found.");

        var before = new ChatService.TxSnapshot(
            tx.UserId, tx.PostedDate.ToString("yyyy-MM-dd"), tx.Description, tx.Alias, tx.Amount,
            (int)tx.Category, (int)tx.Source, tx.SourceFileName, tx.DedupeHash, tx.CategoryOverridden, tx.Notes, tx.PlaidTransactionId);

        if (action == "delete")
        {
            if (!Bool(a, "confirm"))
            {
                return new
                {
                    needs_confirmation = true,
                    message = $"Ask the user to confirm before deleting transaction \"{tx.Alias ?? tx.Description}\" ({Money(tx.Amount)} on {tx.PostedDate:yyyy-MM-dd})."
                };
            }
            var removedDesc = tx.Alias ?? tx.Description;
            var removedAmt = Money(tx.Amount);
            db.ParsedTransactions.Remove(tx);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);

            var delLogId = await RecordActionAsync(
                "DeleteTransaction", "ParsedTransaction", txId,
                $"Deleted transaction \"{removedDesc}\" ({removedAmt})",
                before, null, ct).ConfigureAwait(false);
            return new { ok = true, log_id = delLogId, deleted = true, transaction_id = txId, description = removedDesc, amount = removedAmt };
        }

        if (action != "update")
            throw new ArgumentException("action must be 'update' or 'delete'.");

        var catName = Str(a, "category").Trim();
        if (!string.IsNullOrWhiteSpace(catName))
        {
            tx.Category = await ResolveCategoryAsync(catName, ct).ConfigureAwait(false);
            tx.CategoryOverridden = true;
        }
        if (a.ContainsKey("alias"))
        {
            var alias = Str(a, "alias").Trim();
            tx.Alias = string.IsNullOrWhiteSpace(alias) ? null : alias;
        }
        var newAmt = Dec(a, "amount");
        if (newAmt.HasValue && newAmt.Value > 0m) tx.Amount = newAmt.Value;
        if (a.ContainsKey("notes"))
        {
            var notes = Str(a, "notes").Trim();
            tx.Notes = string.IsNullOrWhiteSpace(notes) ? null : notes;
        }

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        var names = await NamesAsync(ct).ConfigureAwait(false);
        var logId = await RecordActionAsync(
            "UpdateTransaction", "ParsedTransaction", tx.Id,
            $"Updated transaction \"{tx.Alias ?? tx.Description}\" ({Money(tx.Amount)}, {Name(names, tx.Category)})",
            before, new { tx.Alias, tx.Amount, Category = Name(names, tx.Category) }, ct).ConfigureAwait(false);

        return new
        {
            ok = true,
            log_id = logId,
            transaction_id = tx.Id,
            description = tx.Alias ?? tx.Description,
            amount = Money(tx.Amount),
            category = Name(names, tx.Category)
        };
    }

    private async Task<object> ManageDebtAsync(JsonObject a, CancellationToken ct)
    {
        var action = Str(a, "action").Trim().ToLowerInvariant();

        if (action == "add")
        {
            var creditor = Str(a, "creditor_name").Trim();
            if (string.IsNullOrWhiteSpace(creditor)) throw new ArgumentException("creditor_name is required.");
            var balance = Math.Max(0m, Dec(a, "balance") ?? throw new ArgumentException("balance is required."));
            var typeStr = Str(a, "type").Trim();
            var dtype = Enum.TryParse<DebtType>(typeStr, true, out var parsed) ? parsed : DebtType.Other;

            var debt = new Debt
            {
                UserId = userId,
                CreditorName = creditor,
                Type = dtype,
                Balance = balance,
                MinimumPayment = Math.Max(0m, Dec(a, "minimum_payment") ?? 0m),
                InterestRate = Math.Max(0m, Dec(a, "interest_rate") ?? 0m),
                Notes = Str(a, "notes").Trim(),
                IsActive = balance > 0m,
                UpdatedUtc = DateTime.UtcNow,
                AddedByName = AiStamp
            };
            db.Debts.Add(debt);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);

            var logId = await RecordActionAsync(
                "AddDebt", "Debt", debt.Id,
                $"Added debt \"{debt.CreditorName}\" ({Money(debt.Balance)})",
                null, new { debt.CreditorName, debt.Balance }, ct).ConfigureAwait(false);
            return new { ok = true, log_id = logId, debt_id = debt.Id, name = debt.CreditorName, balance = Money(debt.Balance), is_active = debt.IsActive };
        }

        var debtId = Int(a, "debt_id") ?? throw new ArgumentException("debt_id is required (get it from debts_and_assets).");
        var existing = await db.Debts
            .FirstOrDefaultAsync(d => d.Id == debtId && householdIds.Contains(d.UserId), ct)
            .ConfigureAwait(false);
        if (existing is null) throw new ArgumentException($"Debt #{debtId} not found.");

        var before = new ChatService.DebtSnapshot(
            existing.UserId, existing.CreditorName, (int)existing.Type, existing.Balance,
            existing.MinimumPayment, existing.InterestRate, existing.Notes, existing.IsActive, existing.AddedByName);

        switch (action)
        {
            case "log_payment":
            {
                var pmt = Dec(a, "payment_amount") ?? throw new ArgumentException("payment_amount is required.");
                if (pmt <= 0m) throw new ArgumentException("payment_amount must be > 0.");
                existing.Balance = Math.Max(0m, existing.Balance - pmt);
                if (existing.Balance == 0m) existing.IsActive = false;
                existing.UpdatedUtc = DateTime.UtcNow;
                await db.SaveChangesAsync(ct).ConfigureAwait(false);
                var logId = await RecordActionAsync(
                    "LogDebtPayment", "Debt", existing.Id,
                    $"Logged {Money(pmt)} payment on \"{existing.CreditorName}\" ({Money(existing.Balance)} left)",
                    before, new { existing.Balance, existing.IsActive }, ct).ConfigureAwait(false);
                return new { ok = true, log_id = logId, debt_id = existing.Id, name = existing.CreditorName, payment = Money(pmt), remaining_balance = Money(existing.Balance), paid_off = !existing.IsActive };
            }
            case "mark_paid":
            {
                existing.Balance = 0m;
                existing.IsActive = false;
                existing.UpdatedUtc = DateTime.UtcNow;
                await db.SaveChangesAsync(ct).ConfigureAwait(false);
                var logId = await RecordActionAsync(
                    "MarkDebtPaid", "Debt", existing.Id,
                    $"Marked debt \"{existing.CreditorName}\" paid off",
                    before, new { existing.Balance, existing.IsActive }, ct).ConfigureAwait(false);
                return new { ok = true, log_id = logId, debt_id = existing.Id, name = existing.CreditorName, paid_off = true };
            }
            case "reopen":
            {
                existing.IsActive = true;
                var reopenBal = Dec(a, "balance");
                if (reopenBal.HasValue && reopenBal.Value > 0m) existing.Balance = reopenBal.Value;
                existing.UpdatedUtc = DateTime.UtcNow;
                await db.SaveChangesAsync(ct).ConfigureAwait(false);
                var logId = await RecordActionAsync(
                    "ReopenDebt", "Debt", existing.Id,
                    $"Reopened debt \"{existing.CreditorName}\" ({Money(existing.Balance)})",
                    before, new { existing.Balance, existing.IsActive }, ct).ConfigureAwait(false);
                return new { ok = true, log_id = logId, debt_id = existing.Id, name = existing.CreditorName, balance = Money(existing.Balance), is_active = true };
            }
            case "update":
            {
                var newName = Str(a, "creditor_name").Trim();
                if (!string.IsNullOrWhiteSpace(newName)) existing.CreditorName = newName;
                var newBal = Dec(a, "balance");
                if (newBal.HasValue)
                {
                    existing.Balance = Math.Max(0m, newBal.Value);
                    existing.IsActive = existing.Balance > 0m;
                }
                var newMin = Dec(a, "minimum_payment");
                if (newMin.HasValue) existing.MinimumPayment = Math.Max(0m, newMin.Value);
                var newApr = Dec(a, "interest_rate");
                if (newApr.HasValue) existing.InterestRate = Math.Max(0m, newApr.Value);
                if (a.ContainsKey("notes")) existing.Notes = Str(a, "notes").Trim();
                existing.UpdatedUtc = DateTime.UtcNow;
                await db.SaveChangesAsync(ct).ConfigureAwait(false);
                var logId = await RecordActionAsync(
                    "UpdateDebt", "Debt", existing.Id,
                    $"Updated debt \"{existing.CreditorName}\" ({Money(existing.Balance)})",
                    before, new { existing.CreditorName, existing.Balance, existing.IsActive }, ct).ConfigureAwait(false);
                return new { ok = true, log_id = logId, debt_id = existing.Id, name = existing.CreditorName, balance = Money(existing.Balance), is_active = existing.IsActive };
            }
            case "delete":
            {
                if (!Bool(a, "confirm"))
                {
                    return new
                    {
                        needs_confirmation = true,
                        message = $"Ask the user to confirm before deleting debt \"{existing.CreditorName}\" (balance {Money(existing.Balance)})."
                    };
                }
                var name = existing.CreditorName;
                db.Debts.Remove(existing);
                await db.SaveChangesAsync(ct).ConfigureAwait(false);
                var logId = await RecordActionAsync(
                    "DeleteDebt", "Debt", debtId,
                    $"Deleted debt \"{name}\"",
                    before, null, ct).ConfigureAwait(false);
                return new { ok = true, log_id = logId, deleted = true, debt_id = debtId, name };
            }
            default:
                throw new ArgumentException("action must be add, log_payment, update, mark_paid, reopen, or delete.");
        }
    }

    private async Task<object> SetBudgetGoalAsync(JsonObject a, CancellationToken ct)
    {
        var cat = await ResolveCategoryAsync(Str(a, "category"), ct).ConfigureAwait(false);
        var limit = Dec(a, "monthly_limit") ?? throw new ArgumentException("monthly_limit is required.");
        var monthStr = Str(a, "month").Trim();
        var today = DateOnly.FromDateTime(DateTime.Today);
        var month = string.IsNullOrWhiteSpace(monthStr)
            ? new DateOnly(today.Year, today.Month, 1)
            : Month(a, "month");

        var existing = await db.BudgetGoals
            .FirstOrDefaultAsync(g => g.UserId == userId && g.Category == (int)cat && g.Month == month, ct)
            .ConfigureAwait(false);

        var before = existing is null
            ? new ChatService.GoalSnapshot(false, userId, (int)cat, month.ToString("yyyy-MM-dd"), 0m)
            : new ChatService.GoalSnapshot(true, existing.UserId, existing.Category, existing.Month.ToString("yyyy-MM-dd"), existing.MonthlyLimit);

        var names = await NamesAsync(ct).ConfigureAwait(false);
        if (limit <= 0m)
        {
            var id = existing?.Id ?? 0;
            if (existing is not null)
            {
                db.BudgetGoals.Remove(existing);
                await db.SaveChangesAsync(ct).ConfigureAwait(false);
                await RecordActionAsync(
                    "SetBudgetGoal", "BudgetGoal", id,
                    $"Removed {Name(names, cat)} budget goal for {month:yyyy-MM}",
                    before, null, ct).ConfigureAwait(false);
            }
            return new { ok = true, removed = true, category = Name(names, cat), month = month.ToString("yyyy-MM") };
        }

        if (existing is null)
        {
            existing = new BudgetGoal
            {
                UserId = userId,
                Category = (int)cat,
                Month = month,
                MonthlyLimit = limit,
                CreatedUtc = DateTime.UtcNow
            };
            db.BudgetGoals.Add(existing);
        }
        else
        {
            existing.MonthlyLimit = limit;
        }
        await db.SaveChangesAsync(ct).ConfigureAwait(false);

        var logId = await RecordActionAsync(
            "SetBudgetGoal", "BudgetGoal", existing.Id,
            $"Set {Name(names, cat)} budget to {Money(limit)} ({month:yyyy-MM})",
            before, new { existing.MonthlyLimit }, ct).ConfigureAwait(false);

        return new { ok = true, log_id = logId, category = Name(names, cat), month = month.ToString("yyyy-MM"), monthly_limit = Money(limit) };
    }

    private async Task<object> AddMerchantRuleAsync(JsonObject a, CancellationToken ct)
    {
        var keyword = Str(a, "keyword").Trim();
        if (string.IsNullOrWhiteSpace(keyword)) throw new ArgumentException("keyword is required.");
        var cat = await ResolveCategoryAsync(Str(a, "category"), ct).ConfigureAwait(false);
        var alias = Str(a, "alias").Trim();

        var rule = new MerchantRule
        {
            UserId = userId,
            Keyword = keyword,
            Alias = string.IsNullOrWhiteSpace(alias) ? null : alias,
            Category = (int)cat
        };
        db.MerchantRules.Add(rule);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);

        var names = await NamesAsync(ct).ConfigureAwait(false);
        var logId = await RecordActionAsync(
            "AddMerchantRule", "MerchantRule", rule.Id,
            $"Added rule \"{keyword}\" → {(rule.Alias ?? Name(names, cat))} ({Name(names, cat)})",
            null, new { rule.Keyword, rule.Alias, Category = Name(names, cat) }, ct).ConfigureAwait(false);

        var applied = await aiClassify.ApplyRulesToExistingAsync(userId, householdIds, ct).ConfigureAwait(false);
        return new
        {
            ok = true,
            log_id = logId,
            keyword,
            alias = rule.Alias,
            category = Name(names, cat),
            existing_transactions_updated = applied.TransactionsUpdated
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

    private static bool Bool(JsonObject a, string key)
    {
        if (a[key] is not JsonValue v) return false;
        if (v.TryGetValue<bool>(out var b)) return b;
        if (v.TryGetValue<string>(out var s) && bool.TryParse(s.Trim(), out var parsed)) return parsed;
        return false;
    }

    private static int? Int(JsonObject a, string key)
    {
        if (a[key] is not JsonValue v) return null;
        if (v.TryGetValue<int>(out var i)) return i;
        if (v.TryGetValue<long>(out var l)) return (int)l;
        if (v.TryGetValue<double>(out var d)) return (int)Math.Round(d);
        if (v.TryGetValue<string>(out var s) && int.TryParse(s.Trim(), out var parsed)) return parsed;
        return null;
    }

    private static decimal? Dec(JsonObject a, string key)
    {
        if (a[key] is not JsonValue v) return null;
        if (v.TryGetValue<decimal>(out var d)) return d;
        if (v.TryGetValue<double>(out var dbl)) return (decimal)dbl;
        if (v.TryGetValue<int>(out var i)) return i;
        if (v.TryGetValue<string>(out var s) && decimal.TryParse(s.Trim().TrimStart('$'), NumberStyles.Any, CultureInfo.InvariantCulture, out var parsed))
            return parsed;
        return null;
    }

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
/// Runs chat requests in the background so a slow answer never hits the Cloudflare tunnel's ~100 s response
/// limit: the page starts a job and polls for the result.
/// </summary>
public sealed class ChatJobs(IServiceScopeFactory scopes, ILogger<ChatJobs> logger)
{
    private sealed record Job(string UserId, DateTime StartedUtc, Task<ChatAnswer> Task);
    private readonly ConcurrentDictionary<string, Job> _jobs = new();

    public string Start(
        string userId,
        string displayName,
        string householdId,
        IReadOnlyList<string> householdIds,
        IReadOnlyList<ChatTurn> history,
        string question,
        string? correction = null,
        IReadOnlyList<int>? undoActionIds = null)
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
                return await chat.AskAsync(userId, displayName, householdId, householdIds, history, question, correction, undoActionIds, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Chat job failed");
                return new ChatAnswer("Something went wrong handling that request.", [], []);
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
