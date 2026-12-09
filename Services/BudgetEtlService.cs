using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using BudgetApp.Data;
using BudgetApp.Models;
using BudgetApp.Options;
using BudgetApp.ViewModels;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace BudgetApp.Services;

public sealed record PdfUploadResult(int Saved, int Skipped, IReadOnlyList<string> Messages);

public sealed class BudgetEtlService(
    IOptions<BudgetOptions> options,
    BudgetDbContext db,
    PdfTextExtractor pdf,
    ExpenseClassifier classifier,
    IWebHostEnvironment env,
    ILogger<BudgetEtlService> logger)
{
    private static readonly CultureInfo English = CultureInfo.GetCultureInfo("en-US");
    private readonly BudgetOptions _opt = options.Value;

    public string ResolvePath(string relativeOrAbsolute)
    {
        if (Path.IsPathRooted(relativeOrAbsolute)) return relativeOrAbsolute;
        return Path.Combine(env.ContentRootPath, relativeOrAbsolute);
    }

    public static string NormalizeRelativePath(string relativePath) =>
        relativePath.Replace("\\", "/", StringComparison.Ordinal);

    public InboxOverviewViewModel GetInboxOverview()
    {
        var inbox = ResolvePath(_opt.StatementInboxPath);
        if (!Directory.Exists(inbox))
        {
            return new InboxOverviewViewModel
            {
                AbsoluteInboxPath = inbox,
                ScanRecursively = _opt.ScanInboxRecursively,
                TotalPdfCount = 0,
                Folders = [],
                SampleRelativePdfPaths = [],
                TopLevelSubfolders = []
            };
        }

        var topLevel = Directory.EnumerateDirectories(inbox)
            .Select(d => NormalizeRelativePath(Path.GetRelativePath(inbox, d)))
            .OrderBy(s => s, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var search = _opt.ScanInboxRecursively ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly;
        var fullPaths = Directory.EnumerateFiles(inbox, "*.pdf", search).OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList();
        var groups = fullPaths
            .Select(f => (Full: f, Rel: NormalizeRelativePath(Path.GetRelativePath(inbox, f))))
            .GroupBy(x => GetFolderKey(x.Rel))
            .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
            .Select(g => new InboxFolderRow(
                RelativeFolder: g.Key == "." ? "(inbox root)" : g.Key,
                PdfCount: g.Count()))
            .ToList();

        return new InboxOverviewViewModel
        {
            AbsoluteInboxPath = Path.GetFullPath(inbox),
            ScanRecursively = _opt.ScanInboxRecursively,
            TotalPdfCount = fullPaths.Count,
            Folders = groups,
            SampleRelativePdfPaths = fullPaths
                .Take(40)
                .Select(f => NormalizeRelativePath(Path.GetRelativePath(inbox, f)))
                .ToList(),
            TopLevelSubfolders = topLevel
        };
    }

    private static string GetFolderKey(string relativePdfPath)
    {
        var dir = Path.GetDirectoryName(relativePdfPath);
        if (string.IsNullOrEmpty(dir)) return ".";
        return NormalizeRelativePath(dir);
    }

    /// <summary>Creates <c>january_yyyy</c>-style folders under the inbox (idempotent).</summary>
    public IReadOnlyList<string> EnsureMonthFolders(int startYear, int endYear)
    {
        var inbox = ResolvePath(_opt.StatementInboxPath);
        Directory.CreateDirectory(inbox);
        return MonthInboxFolderFactory.EnsureEnglishMonthFolders(inbox, startYear, endYear);
    }

    public bool TryCreateInboxSubfolder(string? relativeUserPath, out string? message)
    {
        message = null;
        if (string.IsNullOrWhiteSpace(relativeUserPath))
        {
            message = "Enter a folder path to create (for example chase_inbox or january_2026/scans).";
            return false;
        }

        var inbox = ResolvePath(_opt.StatementInboxPath);
        Directory.CreateDirectory(inbox);
        var inboxFull = Path.GetFullPath(inbox);
        if (!InboxPathGuard.TryGetSafeDirectoryUnderInbox(inboxFull, relativeUserPath, out var dest, out var norm, out var err))
        {
            message = err;
            return false;
        }

        Directory.CreateDirectory(dest);
        message = string.IsNullOrEmpty(norm)
            ? "Inbox root already exists."
            : $"Folder ready: {norm}";
        return true;
    }

    public bool TryDeleteInboxSubfolder(string? relativeUserPath, bool deleteContents, out string? message)
    {
        message = null;
        if (string.IsNullOrWhiteSpace(relativeUserPath))
        {
            message = "Choose a folder to delete (or type a custom path).";
            return false;
        }

        var inbox = ResolvePath(_opt.StatementInboxPath);
        Directory.CreateDirectory(inbox);
        var inboxFull = Path.GetFullPath(inbox);
        if (!InboxPathGuard.TryGetSafeDirectoryUnderInbox(inboxFull, relativeUserPath, out var dest, out var norm, out var err))
        {
            message = err;
            return false;
        }

        if (string.Equals(Path.GetFullPath(dest), inboxFull, StringComparison.OrdinalIgnoreCase))
        {
            message = "Cannot delete the inbox root itself.";
            return false;
        }

        if (!Directory.Exists(dest))
        {
            message = $"Folder does not exist: {norm}";
            return false;
        }

        if (!deleteContents)
        {
            if (Directory.EnumerateFileSystemEntries(dest).Any())
            {
                message =
                    "Folder is not empty. Remove files first, or check \"Delete including all files and subfolders\" to remove everything.";
                return false;
            }

            Directory.Delete(dest, recursive: false);
            message = $"Deleted empty folder: {norm}";
            return true;
        }

        Directory.Delete(dest, recursive: true);
        message = $"Deleted folder and all contents: {norm}";
        return true;
    }

    /// <summary>Lists PDFs under a specific inbox subfolder (e.g. june_2026) with size, for display/delete in the UI.</summary>
    public IReadOnlyList<InboxFileRow> GetFilesInFolder(string relativeFolder)
    {
        var inboxFull = Path.GetFullPath(ResolvePath(_opt.StatementInboxPath));
        if (!InboxPathGuard.TryGetSafeDirectoryUnderInbox(inboxFull, relativeFolder, out var dir, out _, out _))
            return [];
        if (!Directory.Exists(dir))
            return [];

        return Directory.EnumerateFiles(dir, "*.pdf", SearchOption.AllDirectories)
            .Select(f => new InboxFileRow(
                RelativePath: NormalizeRelativePath(Path.GetRelativePath(inboxFull, f)),
                FileName: Path.GetFileName(f),
                SizeBytes: new FileInfo(f).Length))
            .OrderBy(r => r.RelativePath, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>Deletes a single PDF from the inbox, identified by its path relative to the inbox root.</summary>
    public bool TryDeleteInboxFile(string? relativeFilePath, out string message)
    {
        if (string.IsNullOrWhiteSpace(relativeFilePath))
        {
            message = "No file specified.";
            return false;
        }

        var inboxFull = Path.GetFullPath(ResolvePath(_opt.StatementInboxPath));
        var dirPart = NormalizeRelativePath(Path.GetDirectoryName(relativeFilePath) ?? "");
        var fileName = Path.GetFileName(relativeFilePath);

        if (string.IsNullOrEmpty(fileName) ||
            !fileName.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase) ||
            fileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            message = "Invalid file name.";
            return false;
        }

        if (!InboxPathGuard.TryGetSafeDirectoryUnderInbox(inboxFull, dirPart, out var dir, out _, out var dirError))
        {
            message = dirError ?? "Invalid folder.";
            return false;
        }

        var fullPath = Path.Combine(dir, fileName);
        if (!File.Exists(fullPath))
        {
            message = $"File not found: {relativeFilePath}";
            return false;
        }

        File.Delete(fullPath);
        message = $"Deleted {relativeFilePath}";
        return true;
    }

    /// <summary>Lists PDF paths for ETL. <paramref name="inboxSubfolderScope"/> is a path under the inbox (e.g. april_2026), or null for full inbox rules.</summary>
    public (IReadOnlyList<string> Paths, string? ErrorMessage) GetPdfPathsForEtl(string? inboxSubfolderScope)
    {
        var inboxRootFull = Path.GetFullPath(ResolvePath(_opt.StatementInboxPath));
        Directory.CreateDirectory(inboxRootFull);
        if (string.IsNullOrWhiteSpace(inboxSubfolderScope))
        {
            var so = _opt.ScanInboxRecursively ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly;
            return (Directory.EnumerateFiles(inboxRootFull, "*.pdf", so).ToList(), null);
        }

        if (!InboxPathGuard.TryGetSafeDirectoryUnderInbox(inboxRootFull, inboxSubfolderScope, out var scoped, out _, out var err))
            return ([], err);

        if (!Directory.Exists(scoped))
            return ([], null);

        return (Directory.EnumerateFiles(scoped, "*.pdf", SearchOption.AllDirectories).ToList(), null);
    }

    public int CountPdfsInScope(string? inboxSubfolderScope)
    {
        var (paths, _) = GetPdfPathsForEtl(inboxSubfolderScope);
        return paths.Count;
    }

    public async Task<EtlRun> RunAsync(
        int? defaultYear = null,
        string? inboxSubfolderScope = null,
        string userId = "",
        CancellationToken ct = default)
    {
        var year = defaultYear ?? DateTime.UtcNow.Year;
        var inbox = ResolvePath(_opt.StatementInboxPath);
        var inboxRootFull = Path.GetFullPath(inbox);
        var processed = ResolvePath(_opt.StatementProcessedPath);
        var processedFull = Path.GetFullPath(processed);
        Directory.CreateDirectory(inbox);
        Directory.CreateDirectory(processedFull);

        var run = new EtlRun { StartedUtc = DateTime.UtcNow, UserId = userId };
        db.EtlRuns.Add(run);

        var log = new StringBuilder();
        try
        {
            log.AppendLine($"Inbox: {inboxRootFull}");
            log.AppendLine(
                string.IsNullOrWhiteSpace(inboxSubfolderScope)
                    ? $"Scope: entire inbox (recursive={_opt.ScanInboxRecursively})"
                    : $"Scope: subfolder \"{inboxSubfolderScope}\" (always recursive under scope)");

            var (paths, err) = GetPdfPathsForEtl(inboxSubfolderScope);
            if (err is not null)
            {
                log.AppendLine(err);
                run.FilesSeen = 0;
                run.Success = false;
                run.Log = ClampForEtlRunLog(log.ToString());
                return run;
            }

            var files = paths.ToList();
            var pendingHashes = new HashSet<string>(StringComparer.Ordinal);
            // Content keys (date|amount|description) used as secondary dedup to catch same file at different paths
            var pendingContentKeys = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            run.FilesSeen = files.Count;
            log.AppendLine($"PDF files in scope: {files.Count}");

            foreach (var path in files)
            {
                ct.ThrowIfCancellationRequested();
                var relFromInbox = NormalizeRelativePath(Path.GetRelativePath(inboxRootFull, path));
                var text = pdf.ExtractAllText(path);
                if (string.IsNullOrWhiteSpace(text))
                {
                    log.AppendLine($"SKIP (no text): {relFromInbox}");
                    continue;
                }

                var fromName = StatementDetection.DetectFromFileName(relFromInbox);
                var source = StatementDetection.DetectFromText(text, fromName);
                if (source == StatementSource.Unknown)
                    log.AppendLine($"WARN: Unknown source, using generic parser: {relFromInbox}");

                var lines = StatementLineParser.Parse(source, text, year);

                var (linesInserted, linesSkipped) = await PersistLinesAsync(
                    lines, source, relFromInbox, userId, pendingHashes, pendingContentKeys, ct).ConfigureAwait(false);
                run.TransactionsInserted += linesInserted;
                run.TransactionsSkippedDuplicate += linesSkipped;
                log.AppendLine($"{relFromInbox}: {lines.Count} parsed ({source}) → {linesInserted} new, {linesSkipped} duplicate");

                if (_opt.MoveFilesAfterImport)
                {
                    var dest = Path.Combine(processedFull, relFromInbox);
                    var destDir = Path.GetDirectoryName(dest);
                    if (!string.IsNullOrEmpty(destDir))
                        Directory.CreateDirectory(destDir);
                    if (File.Exists(dest))
                        dest = Path.Combine(
                            Path.GetDirectoryName(dest)!,
                            $"{Path.GetFileNameWithoutExtension(dest)}_{DateTime.UtcNow:yyyyMMddHHmmss}.pdf");
                    File.Move(path, dest);
                    log.AppendLine($"Moved to processed: {NormalizeRelativePath(Path.GetRelativePath(processedFull, dest))}");
                }
            }

            run.Success = true;
            run.Log = ClampForEtlRunLog(log.ToString());

            // Auto-match newly inserted transactions against active bills
            if (run.TransactionsInserted > 0)
                await AutoMatchBillsAsync(userId, log, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            run.Success = false;
            log.AppendLine("ERROR: " + ex.Message);
            run.Log = ClampForEtlRunLog(log.ToString());
            logger.LogError(ex, "ETL failed");
        }
        finally
        {
            run.FinishedUtc = DateTime.UtcNow;
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }

        return run;
    }

    /// <summary>Deletes parsed PDF transactions for a calendar month scoped to the given user.</summary>
    public Task<int> DeleteParsedTransactionsForMonthAsync(DateOnly month, string userId, CancellationToken ct = default)
    {
        var start = month;
        var end = month.AddMonths(1);
        return db.ParsedTransactions
            .Where(t => t.UserId == userId && t.PostedDate >= start && t.PostedDate < end)
            .ExecuteDeleteAsync(ct);
    }

    /// <summary>Saves uploaded PDFs under the inbox. Custom folder field overrides the dropdown when set.</summary>
    public async Task<PdfUploadResult> UploadPdfFilesAsync(
        IReadOnlyList<IFormFile> files,
        string? targetFolderSelect,
        string? targetFolderCustom,
        CancellationToken ct = default)
    {
        var messages = new List<string>();
        var inbox = ResolvePath(_opt.StatementInboxPath);
        Directory.CreateDirectory(inbox);
        var inboxFull = Path.GetFullPath(inbox);

        var custom = targetFolderCustom?.Trim();
        var sel = targetFolderSelect?.Trim();
        var raw = !string.IsNullOrEmpty(custom) ? custom : sel ?? "";

        if (!InboxPathGuard.TryGetSafeDirectoryUnderInbox(inboxFull, raw, out var destDir, out _, out var dirError))
        {
            messages.Add(dirError ?? "Invalid folder.");
            return new PdfUploadResult(0, files?.Count ?? 0, messages);
        }

        Directory.CreateDirectory(destDir);
        var maxBytes = _opt.MaxUploadBytesPerFile;
        if (maxBytes <= 0) maxBytes = 52_428_800L;

        var saved = 0;
        var skipped = 0;
        var nonEmpty = files.Where(f => f is { Length: > 0 }).ToList();
        if (nonEmpty.Count == 0)
        {
            messages.Add("No files selected.");
            return new PdfUploadResult(0, 0, messages);
        }

        foreach (var file in nonEmpty)
        {
            if (file.Length > maxBytes)
            {
                messages.Add($"Skipped (too large, max {maxBytes} bytes): {Path.GetFileName(file.FileName)}");
                skipped++;
                continue;
            }

            var name = Path.GetFileName(file.FileName);
            if (string.IsNullOrEmpty(name) || !name.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase))
            {
                messages.Add($"Skipped (not a .pdf): {name}");
                skipped++;
                continue;
            }

            if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            {
                messages.Add($"Skipped (bad file name): {name}");
                skipped++;
                continue;
            }

            var destPath = Path.Combine(destDir, name);
            var replaced = File.Exists(destPath);

            await using (var fs = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536, true))
            {
                await file.CopyToAsync(fs, ct).ConfigureAwait(false);
            }

            saved++;
            var rel = NormalizeRelativePath(Path.GetRelativePath(inboxFull, destPath));
            messages.Add(replaced ? $"Updated (replaced existing): {rel}" : $"Saved {rel}");
        }

        return new PdfUploadResult(saved, skipped, messages);
    }

    /// <summary>
    /// Normalize so positive means money out (expense), using the sign convention of each institution.
    /// BofA, txt exports, and OCR all use negative = debit convention so we take Abs().
    /// </summary>
    /// <summary>
    /// Turns statement lines into transactions. Amounts are normalized to "money out is positive":
    /// <list type="bullet">
    /// <item>Spending: positive, in its category.</item>
    /// <item>Card refunds/returns: negative, in the merchant's category, so they reduce spending.</item>
    /// <item>Payments arriving on a card: skipped (the bank-side withdrawal records the transfer).</item>
    /// <item>Bank deposits: Income, unless they come from another of your own accounts (Transfer).</item>
    /// <item>Bank withdrawals to your own accounts or imported cards: Transfer (not spending).</item>
    /// </list>
    /// Identical lines in one file (two same-price coffees on the same day) are kept as separate transactions;
    /// re-importing the same data (or the same period in another format) is skipped.
    /// </summary>
    private async Task<(int Inserted, int Skipped)> PersistLinesAsync(
        IReadOnlyList<RawStatementLine> lines,
        StatementSource source,
        string sourceRef,
        string userId,
        HashSet<string> pendingHashes,
        Dictionary<string, int> insertedThisRun,
        CancellationToken ct)
    {
        var inserted = 0;
        var skipped = 0;
        var isCard = source.IsCard();
        var occurrences = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        var userCats = await db.UserCategories
            .Where(c => c.UserId == userId && c.Keywords != "")
            .AsNoTracking()
            .ToListAsync(ct).ConfigureAwait(false);

        var merchantRules = await db.MerchantRules
            .Where(r => r.UserId == userId && r.Keyword != "")
            .OrderByDescending(r => r.Keyword.Length)
            .AsNoTracking()
            .ToListAsync(ct).ConfigureAwait(false);

        foreach (var line in lines)
        {
            var moneyOut = isCard ? line.SignedAmount : -line.SignedAmount;
            if (moneyOut == 0) continue;
            if (isCard && moneyOut < 0 && ExpenseClassifier.IsCardPaymentReceived(line.Description)) continue;

            var bankDeposit = !isCard && moneyOut < 0;
            var refund      = isCard && moneyOut < 0;
            // Refunds keep their sign so they net against spending; everything else is stored positive.
            var amount = refund ? moneyOut : Math.Abs(moneyOut);

            var clampedDesc = ClampForParsedDescription(line.Description);
            var descPrefix  = DescDedupePrefix(clampedDesc);
            var likePattern = descPrefix.Replace("%", @"\%") + "%";
            var contentKey  = $"{line.Date:O}|{amount.ToString(CultureInfo.InvariantCulture)}|{descPrefix}|{userId}";

            // The n-th identical line in this file is new only if we don't already hold n of them.
            var occurrence = occurrences[contentKey] = occurrences.GetValueOrDefault(contentKey) + 1;
            var alreadyHeld = await db.ParsedTransactions.CountAsync(t =>
                    t.UserId == userId &&
                    t.PostedDate == line.Date &&
                    t.Amount == amount &&
                    (t.Description == clampedDesc || EF.Functions.Like(t.Description, likePattern)), ct)
                .ConfigureAwait(false) + insertedThisRun.GetValueOrDefault(contentKey);

            var hash = ExpenseClassifier.ComputeDedupeHash(
                line.Date, amount, line.Description, occurrence > 1 ? $"{sourceRef}#{occurrence}" : sourceRef, userId);

            if (occurrence <= alreadyHeld ||
                pendingHashes.Contains(hash) ||
                await db.ParsedTransactions.AnyAsync(t => t.DedupeHash == hash, ct).ConfigureAwait(false))
            {
                skipped++;
                continue;
            }

            var matchedRule = merchantRules.FirstOrDefault(r =>
                clampedDesc.Contains(r.Keyword.Trim(), StringComparison.OrdinalIgnoreCase));

            var cat = matchedRule is not null
                ? (ExpenseCategory)matchedRule.Category
                : await CategorizeAsync(line.Description, likePattern, amount, source, bankDeposit, userId, userCats, ct)
                    .ConfigureAwait(false);

            db.ParsedTransactions.Add(new ParsedTransaction
            {
                UserId = userId,
                PostedDate = line.Date,
                Description = clampedDesc,
                Alias = !string.IsNullOrWhiteSpace(matchedRule?.Alias) ? matchedRule.Alias.Trim() : null,
                Amount = amount,
                Category = cat,
                Source = source,
                SourceFileName = ClampForSourceFileName(sourceRef),
                DedupeHash = hash,
                CategoryOverridden = false
            });
            pendingHashes.Add(hash);
            insertedThisRun[contentKey] = insertedThisRun.GetValueOrDefault(contentKey) + 1;
            inserted++;
        }

        return (inserted, skipped);
    }

    private async Task<ExpenseCategory> CategorizeAsync(
        string description, string likePattern, decimal amount, StatementSource source, bool bankDeposit,
        string userId, IReadOnlyList<UserCategory> userCats, CancellationToken ct)
    {
        // A category the user picked by hand for a similar line earlier wins, if it fits the direction of money.
        var learned = await db.ParsedTransactions
            .Where(t => t.UserId == userId && t.CategoryOverridden && EF.Functions.Like(t.Description, likePattern))
            .Select(t => (ExpenseCategory?)t.Category)
            .FirstOrDefaultAsync(ct).ConfigureAwait(false);

        if (bankDeposit)
        {
            if (learned is ExpenseCategory.Income or ExpenseCategory.Transfer) return learned.Value;
            return ExpenseClassifier.IsOwnTransfer(description) ? ExpenseCategory.Transfer : ExpenseCategory.Income;
        }

        if (learned is { } l && l != ExpenseCategory.Income) return l;

        var descLower = description.ToLowerInvariant();
        foreach (var uc in userCats.OrderBy(c => c.SortOrder).ThenBy(c => c.Id))
        {
            var keywords = uc.Keywords.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (keywords.Any(kw => descLower.Contains(kw.ToLowerInvariant())))
                return (ExpenseCategory)uc.Id;
        }

        if (!source.IsCard() && ExpenseClassifier.IsOwnTransfer(description))
            return ExpenseCategory.Transfer;

        return classifier.Classify(description, Math.Abs(amount), source);
    }

    public sealed record CsvImportResult(string FileName, StatementSource Source, int Inserted, int Skipped, string? Error);

    /// <summary>Imports Chase / Bank of America activity CSVs. Each file is parsed and saved straight away.</summary>
    public async Task<IReadOnlyList<CsvImportResult>> ImportCsvFilesAsync(
        IReadOnlyList<(string FileName, string Text)> files, string userId, CancellationToken ct)
    {
        var results = new List<CsvImportResult>();
        var pendingHashes = new HashSet<string>(StringComparer.Ordinal);
        var insertedThisRun = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var total = 0;
        foreach (var (fileName, text) in files)
        {
            if (!CsvStatementParser.TryParse(text, out var source, out var lines, out var error))
            {
                results.Add(new CsvImportResult(fileName, StatementSource.Unknown, 0, 0, error));
                continue;
            }
            // Same sourceRef per bank format, so re-downloading an overlapping date range doesn't double up.
            var (inserted, skipped) = await PersistLinesAsync(
                lines, source, $"csv:{source}", userId, pendingHashes, insertedThisRun, ct).ConfigureAwait(false);
            results.Add(new CsvImportResult(fileName, source, inserted, skipped, null));
            total += inserted;
        }
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        if (total > 0)
            await AutoMatchBillsAsync(userId, new StringBuilder(), ct).ConfigureAwait(false);
        return results;
    }

    public async Task<(int Inserted, int Skipped)> ImportTxtAsync(string text, string userId, CancellationToken ct)
    {
        var lines = StatementLineParser.Parse(StatementSource.BofATextExport, text, DateTime.UtcNow.Year);
        var pendingHashes = new HashSet<string>(StringComparer.Ordinal);
        var pendingContentKeys = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var (inserted, skipped) = await PersistLinesAsync(
            lines, StatementSource.BofATextExport, "txt_import", userId, pendingHashes, pendingContentKeys, ct).ConfigureAwait(false);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        if (inserted > 0)
            await AutoMatchBillsAsync(userId, new StringBuilder(), ct).ConfigureAwait(false);
        return (inserted, skipped);
    }

    public async Task<(int Inserted, int Skipped)> ImportFromOcrAsync(IReadOnlyList<RawStatementLine> lines, string userId, CancellationToken ct)
    {
        var pendingHashes = new HashSet<string>(StringComparer.Ordinal);
        var pendingContentKeys = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var (inserted, skipped) = await PersistLinesAsync(
            lines, StatementSource.OcrScreenshot, "screenshot_import", userId, pendingHashes, pendingContentKeys, ct).ConfigureAwait(false);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        if (inserted > 0)
            await AutoMatchBillsAsync(userId, new StringBuilder(), ct).ConfigureAwait(false);
        return (inserted, skipped);
    }

    public sealed record PlaidSyncRecord(
        string TransactionId,
        DateOnly Date,
        string Description,
        string? MerchantName,
        decimal PlaidAmount,
        bool IsCard,
        string AccountLabel,
        string? PersonalFinancePrimary,
        string? PersonalFinanceDetailed);

    public sealed record PlaidSyncBatchResult(int Inserted, int Updated, int Removed, int Skipped);

    /// <summary>
    /// Persists a batch of posted transactions from Plaid /transactions/sync using the same normalization,
    /// cross-source deduplication, category learning, and bill auto-matching as CSV/PDF imports.
    /// </summary>
    public async Task<PlaidSyncBatchResult> ApplyPlaidSyncBatchAsync(
        IReadOnlyList<PlaidSyncRecord> upserts,
        IReadOnlyList<string> removedIds,
        string institutionName,
        string userId,
        CancellationToken ct)
    {
        var inserted = 0;
        var updated = 0;
        var removed = 0;
        var skipped = 0;

        var userCats = await db.UserCategories
            .Where(c => c.UserId == userId && c.Keywords != "")
            .AsNoTracking()
            .ToListAsync(ct).ConfigureAwait(false);

        var merchantRules = await db.MerchantRules
            .Where(r => r.UserId == userId && r.Keyword != "")
            .OrderByDescending(r => r.Keyword.Length)
            .AsNoTracking()
            .ToListAsync(ct).ConfigureAwait(false);

        var pendingHashes = new HashSet<string>(StringComparer.Ordinal);
        var insertedThisRun = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var occurrences = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        foreach (var rec in upserts)
        {
            ct.ThrowIfCancellationRequested();
            var moneyOut = rec.PlaidAmount; // Plaid convention: positive = money out, negative = money in
            if (moneyOut == 0) continue;

            if (rec.IsCard && moneyOut < 0 &&
                (ExpenseClassifier.IsCardPaymentReceived(rec.Description) ||
                 string.Equals(rec.PersonalFinanceDetailed, "LOAN_PAYMENTS_CREDIT_CARD_PAYMENT", StringComparison.OrdinalIgnoreCase)))
            {
                skipped++;
                continue;
            }

            var bankDeposit = !rec.IsCard && moneyOut < 0;
            var refund      = rec.IsCard && moneyOut < 0;
            var amount      = refund ? moneyOut : Math.Abs(moneyOut);
            var source      = rec.IsCard ? StatementSource.PlaidCard : StatementSource.PlaidBank;
            var clampedDesc = ClampForParsedDescription(rec.Description);
            var descPrefix  = DescDedupePrefix(clampedDesc);
            var likePattern = descPrefix.Replace("%", @"\%") + "%";
            var sourceLabel = ClampForSourceFileName(
                string.IsNullOrWhiteSpace(rec.AccountLabel)
                    ? $"plaid:{institutionName}"
                    : $"plaid:{institutionName} - {rec.AccountLabel}");

            var matchedRule = merchantRules.FirstOrDefault(r =>
                clampedDesc.Contains(r.Keyword.Trim(), StringComparison.OrdinalIgnoreCase));

            var cleanAlias = !string.IsNullOrWhiteSpace(matchedRule?.Alias)
                ? ClampForParsedDescription(matchedRule.Alias.Trim())
                : !string.IsNullOrWhiteSpace(rec.MerchantName) &&
                  !string.Equals(rec.MerchantName.Trim(), clampedDesc.Trim(), StringComparison.OrdinalIgnoreCase)
                    ? ClampForParsedDescription(rec.MerchantName.Trim())
                    : null;

            // 1. Existing Plaid-imported row (modified update)
            var existing = await db.ParsedTransactions
                .FirstOrDefaultAsync(t => t.UserId == userId && t.PlaidTransactionId == rec.TransactionId, ct)
                .ConfigureAwait(false);

            if (existing is not null)
            {
                existing.PostedDate = rec.Date;
                existing.Description = clampedDesc;
                existing.Amount = amount;
                existing.Source = source;
                existing.SourceFileName = sourceLabel;
                if (existing.Alias is null && cleanAlias is not null)
                    existing.Alias = cleanAlias;
                if (!existing.CategoryOverridden)
                {
                    existing.Category = await CategorizePlaidAsync(
                        rec, likePattern, amount, source, bankDeposit, userId, userCats, ct).ConfigureAwait(false);
                }
                updated++;
                continue;
            }

            // 2. Cross-source dedup so connecting Plaid doesn't duplicate previously uploaded CSV/PDF rows
            var contentKey = $"{rec.Date:O}|{amount.ToString(CultureInfo.InvariantCulture)}|{descPrefix}|{userId}";
            var occurrence = occurrences[contentKey] = occurrences.GetValueOrDefault(contentKey) + 1;
            var alreadyHeld = await db.ParsedTransactions.CountAsync(t =>
                    t.UserId == userId &&
                    t.PostedDate == rec.Date &&
                    t.Amount == amount &&
                    (t.Description == clampedDesc || EF.Functions.Like(t.Description, likePattern)), ct)
                .ConfigureAwait(false) + insertedThisRun.GetValueOrDefault(contentKey);

            var hash = ExpenseClassifier.ComputeDedupeHash(
                rec.Date, amount, rec.Description, $"plaid:{rec.TransactionId}", userId);

            if (occurrence <= alreadyHeld ||
                pendingHashes.Contains(hash) ||
                await db.ParsedTransactions.AnyAsync(t => t.DedupeHash == hash, ct).ConfigureAwait(false))
            {
                skipped++;
                continue;
            }

            var cat = matchedRule is not null
                ? (ExpenseCategory)matchedRule.Category
                : await CategorizePlaidAsync(
                    rec, likePattern, amount, source, bankDeposit, userId, userCats, ct).ConfigureAwait(false);

            db.ParsedTransactions.Add(new ParsedTransaction
            {
                UserId = userId,
                PostedDate = rec.Date,
                Description = clampedDesc,
                Alias = cleanAlias,
                Amount = amount,
                Category = cat,
                Source = source,
                SourceFileName = sourceLabel,
                DedupeHash = hash,
                PlaidTransactionId = rec.TransactionId,
                CategoryOverridden = false
            });
            pendingHashes.Add(hash);
            insertedThisRun[contentKey] = insertedThisRun.GetValueOrDefault(contentKey) + 1;
            inserted++;
        }

        if (removedIds.Count > 0)
        {
            var idSet = removedIds.Distinct(StringComparer.Ordinal).ToList();
            var toRemove = await db.ParsedTransactions
                .Where(t => t.UserId == userId && t.PlaidTransactionId != null && idSet.Contains(t.PlaidTransactionId) && !t.IsSplit)
                .ToListAsync(ct).ConfigureAwait(false);
            if (toRemove.Count > 0)
            {
                db.ParsedTransactions.RemoveRange(toRemove);
                removed = toRemove.Count;
            }
        }

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        if (inserted > 0 || updated > 0)
            await AutoMatchBillsAsync(userId, new StringBuilder(), ct).ConfigureAwait(false);

        return new PlaidSyncBatchResult(inserted, updated, removed, skipped);
    }

    private async Task<ExpenseCategory> CategorizePlaidAsync(
        PlaidSyncRecord rec, string likePattern, decimal amount, StatementSource source, bool bankDeposit,
        string userId, IReadOnlyList<UserCategory> userCats, CancellationToken ct)
    {
        var cat = await CategorizeAsync(rec.Description, likePattern, amount, source, bankDeposit, userId, userCats, ct)
            .ConfigureAwait(false);
        if (cat != ExpenseCategory.Uncategorized)
            return cat;

        return MapPlaidPersonalFinanceCategory(rec.PersonalFinancePrimary, rec.PersonalFinanceDetailed);
    }

    private static ExpenseCategory MapPlaidPersonalFinanceCategory(string? primary, string? detailed)
    {
        if (string.IsNullOrWhiteSpace(primary) && string.IsNullOrWhiteSpace(detailed))
            return ExpenseCategory.Uncategorized;

        var d = (detailed ?? "").ToUpperInvariant();
        if (d == "FOOD_AND_DRINK_GROCERIES") return ExpenseCategory.Groceries;
        if (d == "RENT_AND_UTILITIES_WATER") return ExpenseCategory.Water;
        if (d is "RENT_AND_UTILITIES_GAS_AND_ELECTRICITY" or "RENT_AND_UTILITIES_INTERNET_AND_CABLE" or "RENT_AND_UTILITIES_TELEPHONE")
            return ExpenseCategory.Utilities;
        if (d == "LOAN_PAYMENTS_MORTGAGE_PAYMENT") return ExpenseCategory.Mortgage;
        if (d == "GENERAL_SERVICES_INSURANCE") return ExpenseCategory.Insurance;
        if (d == "TRANSFER_OUT_INVESTMENT_AND_RETIREMENT_FUNDS") return ExpenseCategory.Investments;
        if (d is "TRANSFER_IN_ACCOUNT_TRANSFER" or "TRANSFER_OUT_ACCOUNT_TRANSFER" or "LOAN_PAYMENTS_CREDIT_CARD_PAYMENT")
            return ExpenseCategory.Transfer;

        return (primary ?? "").ToUpperInvariant() switch
        {
            "FOOD_AND_DRINK" => ExpenseCategory.Dining,
            "TRANSPORTATION" => ExpenseCategory.Transport,
            "MEDICAL"        => ExpenseCategory.Healthcare,
            _                => ExpenseCategory.Uncategorized
        };
    }

    /// <summary>Parses a folder name like "may_2026" into the first day of that month. Returns null if unrecognised.</summary>
    private static DateOnly? TryParseMonthFromFolderName(string folderName)
    {
        var top = folderName.Split('/')[0].Trim();
        var parts = top.Split('_');
        if (parts.Length != 2) return null;
        if (!int.TryParse(parts[1], out var year) || year < 2000 || year > 2100) return null;
        for (var m = 1; m <= 12; m++)
        {
            if (string.Equals(English.DateTimeFormat.GetMonthName(m), parts[0], StringComparison.OrdinalIgnoreCase))
                return new DateOnly(year, m, 1);
        }
        return null;
    }

    private static readonly HashSet<string> BillStopWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "bill", "bills", "payment", "payments", "pay", "monthly", "auto", "autopay", "the", "and", "for",
        "loan", "card", "account", "car", "home", "mart", "online", "service", "services", "energy",
        "water", "electric", "electricity", "gas", "insurance", "credit", "union", "bank", "financial",
        "mortgage", "rent", "phone", "internet", "mobile", "wireless", "utility", "utilities", "medical",
        "hospital", "plan", "fee", "fees", "personal"
    };

    /// <summary>
    /// Automatically marks active household bills as paid for the current month when a matching posted transaction
    /// exists (from Plaid daily sync, CSV, or PDF imports) and deducts any linked debt balance.
    /// </summary>
    public async Task<int> AutoMatchBillsAsync(string userId, StringBuilder? log = null, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(userId)) return 0;

        var today = DateOnly.FromDateTime(DateTime.Today);
        var monthKey = new DateOnly(today.Year, today.Month, 1);

        // Include all members in the same household so synced transactions match shared bills
        var user = await db.BudgetUsers.AsNoTracking().FirstOrDefaultAsync(u => u.Id == userId, ct).ConfigureAwait(false);
        var hid = user?.HouseholdId ?? userId;
        var householdIds = await db.BudgetUsers.AsNoTracking()
            .Where(u => u.HouseholdId == hid || (u.HouseholdId == null && u.Id == hid))
            .Select(u => u.Id)
            .ToListAsync(ct).ConfigureAwait(false);
        if (!householdIds.Contains(userId)) householdIds.Add(userId);

        var bills = await db.BillAlerts
            .Where(b => householdIds.Contains(b.UserId) && b.IsActive)
            .Include(b => b.LinkedDebt)
            .Include(b => b.Payments.Where(p => p.Month == monthKey))
            .ToListAsync(ct).ConfigureAwait(false);

        if (bills.Count == 0) return 0;

        var alreadyLinkedTxIds = bills
            .SelectMany(b => b.Payments)
            .Where(p => p.LinkedTransactionId.HasValue)
            .Select(p => p.LinkedTransactionId!.Value)
            .ToHashSet();

        var recentTxs = await db.ParsedTransactions
            .Where(t => householdIds.Contains(t.UserId) &&
                        !t.IsSplit &&
                        t.Amount > 0 &&
                        t.Category != ExpenseCategory.Income &&
                        t.PostedDate >= monthKey &&
                        t.PostedDate < monthKey.AddMonths(1))
            .OrderByDescending(t => t.PostedDate)
            .ToListAsync(ct).ConfigureAwait(false);

        if (recentTxs.Count == 0) return 0;

        static string Compact(string s) => Regex.Replace(s.ToLowerInvariant(), @"[^a-z0-9]", "");
        static List<string> SignificantWords(string? s) =>
            string.IsNullOrWhiteSpace(s)
                ? []
                : Regex.Split(s.ToLowerInvariant(), @"[^a-z0-9]+")
                    .Where(w => w.Length >= 4 && !BillStopWords.Contains(w))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();

        var matchedCount = 0;

        foreach (var bill in bills)
        {
            if (bill.Payments.Any(p => p.Month == monthKey)) continue;

            var billCompact = Compact(bill.Name);
            var debtCompact = bill.LinkedDebt is not null ? Compact(bill.LinkedDebt.CreditorName) : "";
            // Match strictly against bill name and linked creditor name (never Notes, which contain generic words)
            var billWords = SignificantWords(bill.Name)
                .Concat(SignificantWords(bill.LinkedDebt?.CreditorName))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            var matched = recentTxs.FirstOrDefault(t =>
            {
                if (alreadyLinkedTxIds.Contains(t.Id)) return false;

                // Avoid matching tiny convenience fees (< $5) unless the bill itself is small
                if (t.Amount < 5m && (!bill.Amount.HasValue || bill.Amount.Value > 10m))
                    return false;

                var hayRaw = $"{t.Alias ?? ""} {t.Description}".ToLowerInvariant();
                var hayCompact = Compact(hayRaw);
                if (string.IsNullOrEmpty(hayCompact)) return false;

                var hayTokens = Regex.Split(hayRaw, @"[^a-z0-9]+")
                    .Where(tok => tok.Length >= 3)
                    .ToArray();

                var nameMatch =
                    (billCompact.Length >= 6 && hayCompact.Contains(billCompact, StringComparison.Ordinal)) ||
                    (debtCompact.Length >= 6 && hayCompact.Contains(debtCompact, StringComparison.Ordinal)) ||
                    billWords.Any(w => hayTokens.Any(tok =>
                        tok.Equals(w, StringComparison.Ordinal) ||
                        (w.Length >= 5 && tok.StartsWith(w, StringComparison.Ordinal))));

                if (!nameMatch) return false;

                // If the bill has a fixed amount, sanity-check it's not wildly off (allows utility fluctuations ±40% or ±$25)
                if (bill.Amount.HasValue && bill.Amount.Value > 0m)
                {
                    var diff = Math.Abs(t.Amount - bill.Amount.Value);
                    var tol = Math.Max(25m, bill.Amount.Value * 0.40m);
                    if (diff > tol) return false;
                }

                return true;
            });

            if (matched is null) continue;
            alreadyLinkedTxIds.Add(matched.Id);

            var amount = matched.Amount > 0 ? matched.Amount : (bill.Amount ?? 0m);
            var deductedDebt = false;

            if (bill.LinkedDebtId.HasValue && amount > 0)
            {
                var debt = bill.LinkedDebt
                    ?? await db.Debts.FindAsync(new object[] { bill.LinkedDebtId.Value }, ct).ConfigureAwait(false);
                if (debt is not null && householdIds.Contains(debt.UserId))
                {
                    debt.Balance = Math.Max(0, debt.Balance - amount);
                    if (debt.Balance == 0m)
                        debt.IsActive = false;
                    debt.UpdatedUtc = DateTime.UtcNow;
                    deductedDebt = true;
                }
            }

            db.BillPayments.Add(new BillPayment
            {
                BillAlertId         = bill.Id,
                Month               = monthKey,
                Amount              = amount,
                AcknowledgedByName  = "Auto-matched from bank sync",
                DebtDeducted        = deductedDebt,
                LinkedTransactionId = matched.Id,
            });
            matchedCount++;

            log?.AppendLine($"Auto-matched bill \"{bill.Name}\" to transaction \"{matched.Alias ?? matched.Description}\" (${amount:F2})");
        }

        if (matchedCount > 0)
            await db.SaveChangesAsync(ct).ConfigureAwait(false);

        return matchedCount;
    }

    // Strips BofA TXT reference numbers (e.g. " #000331462") and ACH trailing codes,
    // then returns the first 20 uppercase chars for cross-source dedup.
    private static readonly Regex TxRefPattern = new(@"\s+#\d{5,}", RegexOptions.Compiled);
    private static string DescDedupePrefix(string desc)
    {
        var s = TxRefPattern.Replace(desc, " ");
        s = Regex.Replace(s, @"\s+", " ").Trim();
        const int maxPrefix = 20;
        return (s.Length > maxPrefix ? s[..maxPrefix] : s).ToUpperInvariant();
    }

    private static string ClampForParsedDescription(string description)
    {
        const int max = 512;
        if (string.IsNullOrEmpty(description)) return "";
        return description.Length <= max ? description : description[..max];
    }

    private static string ClampForEtlRunLog(string logText)
    {
        const int max = 7900;
        if (string.IsNullOrEmpty(logText)) return logText;
        return logText.Length <= max ? logText : logText[..max] + "\n…(log truncated)";
    }

    private static string ClampForSourceFileName(string relativePath)
    {
        const int max = 260;
        if (string.IsNullOrEmpty(relativePath)) return "";
        return relativePath.Length <= max ? relativePath : relativePath[..max];
    }
}
