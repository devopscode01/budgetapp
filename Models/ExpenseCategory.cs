namespace BudgetApp.Models;

public enum ExpenseCategory
{
    Uncategorized = 0,
    Utilities = 1,
    Insurance = 2,
    Water = 3,
    Subscriptions = 4,
    Mortgage = 5,
    Groceries = 6,
    Dining = 7,
    Transport = 8,
    Healthcare = 9,
    Other = 10,

    /// <summary>Money in (use manual lines or re-categorize imports).</summary>
    Income = 11,

    /// <summary>Savings / transfers to savings (shown separately on summary report).</summary>
    Savings = 12,

    /// <summary>Chase credit card payment.</summary>
    ChaseCredit = 13,

    /// <summary>Texans Credit Union payment or transfer.</summary>
    TexansCreditUnion = 14,

    /// <summary>Nebraska Furniture Mart credit card payment.</summary>
    NebraskaFurnitureMart = 15,
    /// <summary>Money moving between your own accounts (to/from savings, paying a card whose purchases are
    /// imported separately). Not spending and not income.</summary>
    Transfer = 16,

    /// <summary>Brokerage, retirement, and crypto investments (Robinhood, Coinbase, Fidelity, Vanguard, etc.).</summary>
    Investments = 17
}

public static class ExpenseCategoryKinds
{
    /// <summary>
    /// Moves money between your own accounts. Chase card payments count here because the card's purchases are
    /// imported from the Chase statement; counting the payment too would count the same spending twice.
    /// </summary>
    public static bool IsTransfer(this ExpenseCategory c) =>
        c is ExpenseCategory.Transfer or ExpenseCategory.ChaseCredit;

    /// <summary>Counts toward spending totals: everything except income and transfers.</summary>
    public static bool IsSpending(this ExpenseCategory c) =>
        c != ExpenseCategory.Income && !c.IsTransfer();
}
