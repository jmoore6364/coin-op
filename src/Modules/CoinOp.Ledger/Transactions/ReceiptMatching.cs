using CoinOp.Contracts.Documents;

namespace CoinOp.Ledger.Transactions;

/// <summary>
/// How far from the receipt date a charge may post and still be suggested (#20). Section "Ledger:ReceiptMatching".
/// A card charge usually posts on the day of the purchase or a few days after it.
/// </summary>
public sealed class ReceiptMatchingOptions
{
    public const string Section = "Ledger:ReceiptMatching";

    /// <summary>Latest a charge may post, in days after the receipt date.</summary>
    public int DaysAfter { get; set; } = 5;

    /// <summary>Earliest a charge may post, in days before the receipt date (0: not before it).</summary>
    public int DaysBefore { get; set; }
}

/// <summary>A charge that may be the one a receipt paid for. Only what the rules need.</summary>
public sealed record MatchCandidate(Guid TransactionId, Guid EntityId, DateOnly PostedOn, long AmountCents, string Currency, string Description);

/// <summary>A suggested charge: how many days after the receipt date it posted (negative: before).</summary>
public sealed record MatchSuggestion(Guid TransactionId, int DaysAfter);

/// <summary>
/// Matching a receipt to a ledger charge (#20). A receipt is suggested against charges of the same entity, with the
/// same amount in cents and currency, posted within the window around the receipt date, closest first. Money never
/// mixes between entities: a receipt of one entity is never suggested for, or matched to, another entity's charge.
/// </summary>
public static class ReceiptMatching
{
    public const string OtherPlayer = "A receipt can only be matched to a charge of the same player.";
    public const string NotConfirmed = "Confirm the receipt's figures before matching it.";
    public const string NotACharge = "Only a charge (money out) can be matched to a receipt.";
    public const string DifferentAmount = "The charge is not the same amount as the receipt.";
    public const string DifferentCurrency = "The charge is not in the receipt's currency.";
    public const string ReceiptTaken = "That receipt is already matched to another charge. Unmatch it first.";
    public const string ChargeTaken = "That charge already has a receipt. Unmatch it first.";

    /// <summary>Suggestions for one receipt, closest date first, then earliest, then by description.</summary>
    public static List<MatchSuggestion> Suggest(ConfirmedReceipt receipt, IEnumerable<MatchCandidate> charges, ReceiptMatchingOptions window)
    {
        var after = Math.Max(0, window.DaysAfter);
        var before = Math.Max(0, window.DaysBefore);
        var currency = Normalize(receipt.Currency);
        return charges
            .Where(c => c.EntityId == receipt.EntityId)
            .Where(c => c.AmountCents < 0 && -c.AmountCents == receipt.TotalCents)
            .Where(c => Normalize(c.Currency) == currency)
            .Select(c => (Charge: c, Days: c.PostedOn.DayNumber - receipt.PurchaseDate.DayNumber))
            .Where(x => x.Days <= after && x.Days >= -before)
            .OrderBy(x => Math.Abs(x.Days))
            .ThenBy(x => x.Days)
            .ThenBy(x => x.Charge.Description, StringComparer.OrdinalIgnoreCase)
            .ThenBy(x => x.Charge.TransactionId)
            .Select(x => new MatchSuggestion(x.Charge.TransactionId, x.Days))
            .ToList();
    }

    /// <summary>
    /// Why the owner's match is refused, or null when it is allowed. The receipt must have been found.
    /// <paramref name="chargeReceiptId"/> is the receipt the charge has now; <paramref name="otherChargeWithReceipt"/>
    /// a different charge the ledger already matched this receipt to, if any.
    /// </summary>
    public static string? Refusal(MatchCandidate charge, Guid? chargeReceiptId, FoundReceipt receipt, Guid? otherChargeWithReceipt)
    {
        if (receipt.EntityId != charge.EntityId) return OtherPlayer;
        if (charge.AmountCents >= 0) return NotACharge;
        if (!receipt.Confirmed || receipt.TotalCents is null || receipt.PurchaseDate is null) return NotConfirmed;
        if (chargeReceiptId is { } has && has != receipt.ReceiptId) return ChargeTaken;
        if (otherChargeWithReceipt is not null) return ReceiptTaken;
        if (-charge.AmountCents != receipt.TotalCents) return DifferentAmount;
        if (Normalize(receipt.Currency) != Normalize(charge.Currency)) return DifferentCurrency;
        return null;
    }

    private static string Normalize(string? currency) =>
        string.IsNullOrWhiteSpace(currency) ? "USD" : currency.Trim().ToUpperInvariant();
}
