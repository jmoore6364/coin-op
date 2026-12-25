namespace CoinOp.Ledger.Transactions;

/// <summary>
/// One entity's month for the home screen (#16). Coins in is every line that brought money in, coins out every
/// line that took money out, so a refund and a charge do not cancel each other out. Transfers count on this
/// entity's side only. Only ever given one entity's month: money never mixes between entities.
/// </summary>
public static class MonthSummary
{
    /// <param name="transactions">The entity's transactions in the month: amount and category lines (empty = uncategorized).</param>
    /// <param name="transfers">The entity's side of its transfers that month, by category (transfer totals projection).</param>
    public static MonthFigures Of(
        IEnumerable<(long AmountCents, IReadOnlyList<CategoryLine> Lines)> transactions,
        IReadOnlyDictionary<string, long>? transfers)
    {
        long inCents = 0, outCents = 0, transferCents = 0;
        foreach (var (amount, lines) in transactions)
        foreach (var line in CategoryTotals.Effective(amount, lines))
        {
            if (line.AmountCents > 0) inCents += line.AmountCents;
            else outCents += line.AmountCents;
        }

        // Each kind of transfer has one sign on each side, so its category sum is all in or all out.
        foreach (var cents in transfers?.Values ?? [])
        {
            if (cents > 0) inCents += cents;
            else outCents += cents;
            transferCents += cents;
        }

        return new MonthFigures(inCents, outCents, inCents + outCents, transferCents);
    }
}

/// <param name="OutCents">Zero or negative.</param>
/// <param name="TransfersCents">This entity's side of its transfers, already counted in in and out.</param>
public sealed record MonthFigures(long InCents, long OutCents, long NetCents, long TransfersCents);
