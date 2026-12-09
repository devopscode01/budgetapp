using System.Globalization;
using System.Text;
using BudgetApp.Models;

namespace BudgetApp.Services;

/// <summary>
/// Reads the "download account activity" CSV files from Chase and Bank of America (checking and credit card).
/// Every row carries a full date, so no year guessing is needed. Amounts come out in the same sign convention
/// as the PDF parsers: cards list purchases as positive, banks list withdrawals as negative.
/// </summary>
public static class CsvStatementParser
{
    private static readonly string[] DateFormats = ["M/d/yyyy", "MM/dd/yyyy", "M/d/yy", "yyyy-MM-dd"];

    /// <summary>Detects the bank and layout from the header row and parses the rows.</summary>
    public static bool TryParse(string text, out StatementSource source, out List<RawStatementLine> lines, out string? error)
    {
        source = StatementSource.Unknown;
        lines = [];
        error = null;

        var rows = ReadRows(text);
        for (var i = 0; i < rows.Count; i++)
        {
            var header = rows[i].Select(h => h.Trim().ToLowerInvariant()).ToList();
            int Col(string name) => header.IndexOf(name);

            // Chase credit card: Transaction Date,Post Date,Description,Category,Type,Amount,Memo
            if (Col("transaction date") >= 0 && Col("post date") >= 0 && Col("description") >= 0 && Col("amount") >= 0)
            {
                source = StatementSource.ChaseCardCsv;
                int date = Col("transaction date"), desc = Col("description"), amt = Col("amount"), type = Col("type");
                foreach (var r in rows.Skip(i + 1))
                {
                    if (type >= 0 && Get(r, type).Equals("Payment", StringComparison.OrdinalIgnoreCase)) continue;
                    // CSV: purchases negative. Card convention: purchases positive.
                    if (TryRow(r, date, desc, amt, out var line)) lines.Add(line with { SignedAmount = -line.SignedAmount });
                }
                return true;
            }

            // Chase checking/savings: Details,Posting Date,Description,Amount,Type,Balance,Check or Slip #
            if (Col("details") >= 0 && Col("posting date") >= 0 && Col("amount") >= 0)
            {
                source = StatementSource.ChaseBankCsv;
                int date = Col("posting date"), desc = Col("description"), amt = Col("amount");
                foreach (var r in rows.Skip(i + 1))
                    if (TryRow(r, date, desc, amt, out var line)) lines.Add(line);
                return true;
            }

            // Bank of America credit card: Posted Date,Reference Number,Payee,Address,Amount
            if (Col("posted date") >= 0 && Col("payee") >= 0 && Col("amount") >= 0)
            {
                source = StatementSource.BofACardCsv;
                int date = Col("posted date"), desc = Col("payee"), amt = Col("amount");
                foreach (var r in rows.Skip(i + 1))
                    if (TryRow(r, date, desc, amt, out var line)) lines.Add(line with { SignedAmount = -line.SignedAmount });
                return true;
            }

            // Bank of America checking/savings: a summary block, then Date,Description,Amount,Running Bal.
            if (Col("date") >= 0 && Col("description") >= 0 && Col("amount") >= 0 && header.Any(h => h.StartsWith("running bal")))
            {
                source = StatementSource.BofABankCsv;
                int date = Col("date"), desc = Col("description"), amt = Col("amount");
                foreach (var r in rows.Skip(i + 1))
                {
                    if (Get(r, desc).StartsWith("Beginning balance", StringComparison.OrdinalIgnoreCase)) continue;
                    if (TryRow(r, date, desc, amt, out var line)) lines.Add(line);
                }
                return true;
            }
        }

        error = "This CSV isn't a Chase or Bank of America activity download (no recognised header row).";
        return false;
    }

    private static string Get(IReadOnlyList<string> row, int index) => index < row.Count ? row[index].Trim() : "";

    private static bool TryRow(IReadOnlyList<string> r, int dateCol, int descCol, int amtCol, out RawStatementLine line)
    {
        line = default;
        if (!DateTime.TryParseExact(Get(r, dateCol), DateFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt))
            return false;
        var desc = string.Join(' ', Get(r, descCol).Split(' ', StringSplitOptions.RemoveEmptyEntries));
        if (desc.Length == 0) return false;
        var rawAmt = Get(r, amtCol).Replace("$", "").Replace(",", "");
        if (rawAmt.StartsWith('(') && rawAmt.EndsWith(')')) rawAmt = "-" + rawAmt[1..^1];
        if (!decimal.TryParse(rawAmt, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var amt))
            return false;
        line = new RawStatementLine(DateOnly.FromDateTime(dt), desc, amt);
        return true;
    }

    /// <summary>Minimal RFC 4180 reader: quoted fields, doubled quotes, commas and line breaks inside quotes.</summary>
    private static List<List<string>> ReadRows(string text)
    {
        var rows = new List<List<string>>();
        var row = new List<string>();
        var field = new StringBuilder();
        var inQuotes = false;
        if (text.Length > 0 && text[0] == '﻿') text = text[1..];

        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (inQuotes)
            {
                if (c == '"' && i + 1 < text.Length && text[i + 1] == '"') { field.Append('"'); i++; }
                else if (c == '"') inQuotes = false;
                else field.Append(c);
            }
            else if (c == '"') inQuotes = true;
            else if (c == ',') { row.Add(field.ToString()); field.Clear(); }
            else if (c is '\r' or '\n')
            {
                if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i++;
                row.Add(field.ToString()); field.Clear();
                if (row.Any(f => f.Length > 0)) rows.Add(row);
                row = [];
            }
            else field.Append(c);
        }
        row.Add(field.ToString());
        if (row.Any(f => f.Length > 0)) rows.Add(row);
        return rows;
    }
}
