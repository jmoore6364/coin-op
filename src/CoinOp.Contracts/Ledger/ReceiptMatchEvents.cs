namespace CoinOp.Contracts.Ledger;

/// <summary>
/// Published by the Ledger module when the owner confirms a receipt against a charge (#20); the ledger records
/// ReceiptMatched on the charge's account-period stream in the same transaction. The receipt and the charge are
/// always under the same entity. The Documents module marks the receipt matched.
/// </summary>
/// <param name="Description">The charge as the statement describes it (long digit runs already masked).</param>
public sealed record ReceiptMatchedToTransaction(
    Guid ReceiptId,
    Guid TransactionId,
    string TenantId,
    Guid EntityId,
    DateOnly PostedOn,
    long AmountCents,
    string Description,
    DateTimeOffset MatchedAt);

/// <summary>Published by the Ledger module when a receipt is unmatched from its charge.</summary>
public sealed record ReceiptUnmatchedFromTransaction(
    Guid ReceiptId,
    Guid TransactionId,
    string TenantId,
    Guid EntityId,
    DateTimeOffset UnmatchedAt);
