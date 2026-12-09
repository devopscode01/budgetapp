namespace BudgetApp.Models;

public enum StatementSource
{
    Unknown = 0,
    ChaseCredit = 1,
    BankOfAmerica = 2,
    BofATextExport = 3,
    OcrScreenshot = 4,
    ChaseCardCsv = 5,
    ChaseBankCsv = 6,
    BofABankCsv = 7,
    BofACardCsv = 8,
    PlaidCard = 9,
    PlaidBank = 10
}

public static class StatementSourceKinds
{
    /// <summary>
    /// Credit card sources list purchases as positive amounts and payments/refunds as negative; bank sources list
    /// withdrawals as negative and deposits as positive. CSV parsers normalize to the same conventions.
    /// </summary>
    public static bool IsCard(this StatementSource s) =>
        s is StatementSource.ChaseCredit or StatementSource.ChaseCardCsv or StatementSource.BofACardCsv or StatementSource.PlaidCard;
}
