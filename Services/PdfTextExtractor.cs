using System.Text.RegularExpressions;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;

namespace BudgetApp.Services;

public sealed class PdfTextExtractor(ILogger<PdfTextExtractor> logger)
{
    public string ExtractAllText(string pdfPath)
    {
        try
        {
            using var document = PdfDocument.Open(pdfPath);
            var parts = new List<string>(document.NumberOfPages);
            for (var i = 1; i <= document.NumberOfPages; i++)
            {
                var page = document.GetPage(i);
                parts.Add(FixGluedReferenceAmounts(page.Text, page.GetWords()));
            }

            return string.Join('\n', parts);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to read PDF: {Path}", pdfPath);
            return string.Empty;
        }
    }

    /// <summary>Bare reference/trace number (10+ digits) — e.g. a wire trace ID — never a dollar amount on its own.</summary>
    private static readonly Regex PureDigitRun = new(@"^\d{10,}$", RegexOptions.Compiled);

    /// <summary>A clean, standalone amount token as PdfPig segments it (optionally signed, optionally comma-grouped).</summary>
    private static readonly Regex CleanAmountWord = new(@"^-?\d{1,3}(?:,\d{3})*\.\d{2}$", RegexOptions.Compiled);

    /// <summary>
    /// Column gap (points) between a table's reference-number column and its amount column, comfortably above
    /// ordinary same-row word spacing (~2-20pt in these statements) but well below it never mattering if we're wrong.
    /// </summary>
    private const double MinColumnGap = 40;

    /// <summary>
    /// <c>page.Text</c> sometimes reconstructs two adjacent table cells with zero separating whitespace even
    /// though they sit ~150-200pt apart on the page — e.g. a long wire/trace reference number immediately
    /// followed by the amount column, rendered as <c>...705705268 205.99</c> becoming <c>...70570526852.99</c>.
    /// Downstream regexes then read trailing digits of the reference number as leading digits of the amount
    /// (turning $52.99 into $852.99), since flat text alone can't tell where the reference number ends. Words
    /// have no such ambiguity — PdfPig keeps them separate with the true column gap intact — so this cross-checks
    /// the flat text against word positions and reinserts the missing space only for this specific glued pattern.
    /// Negative amounts (already delimited by their own '-' sign) are also covered here — harmless, since an
    /// extra space before a sign-delimited amount doesn't change how it's parsed.
    /// </summary>
    private static string FixGluedReferenceAmounts(string pageText, IEnumerable<Word> words)
    {
        var wordList = words as IReadOnlyList<Word> ?? words.ToList();
        for (var i = 0; i < wordList.Count - 1; i++)
        {
            var reference = wordList[i];
            var amount = wordList[i + 1];
            if (!PureDigitRun.IsMatch(reference.Text) || !CleanAmountWord.IsMatch(amount.Text)) continue;

            var gap = amount.BoundingBox.Left - reference.BoundingBox.Right;
            if (gap < MinColumnGap) continue;

            var glued = reference.Text + amount.Text;
            if (pageText.Contains(glued, StringComparison.Ordinal))
                pageText = pageText.Replace(glued, reference.Text + " " + amount.Text, StringComparison.Ordinal);
        }

        return pageText;
    }
}
