namespace CoinOp.Contracts.Documents;

/// <summary>
/// Query answered by the Documents module (request/reply over Wolverine): what the ledger may know about one receipt
/// before it matches it to a transaction (#20).
/// </summary>
public sealed record FindReceipt(string TenantId, Guid ReceiptId);

/// <summary>
/// The answer to <see cref="FindReceipt"/>. <paramref name="Found"/> is false for an unknown id. The figures are only
/// set once the owner has confirmed them (<paramref name="Confirmed"/>); before that a receipt cannot be matched.
/// Which charge it is matched to is the ledger's to know: it owns the matches.
/// </summary>
public sealed record FoundReceipt(
    Guid ReceiptId,
    bool Found,
    Guid EntityId,
    bool Confirmed,
    DateOnly? PurchaseDate,
    long? TotalCents,
    string? Currency);

/// <summary>
/// Query answered by the Documents module: one entity's confirmed receipts, matched or not. The ledger owns the
/// matches, so it decides which are still without a charge: Documents hears of a match (or unmatch) a moment later.
/// </summary>
public sealed record ListConfirmedReceipts(string TenantId, Guid EntityId);

/// <summary>A receipt with confirmed figures. Merchant text is already masked.</summary>
public sealed record ConfirmedReceipt(
    Guid ReceiptId,
    Guid EntityId,
    string FileName,
    string? Merchant,
    DateOnly PurchaseDate,
    long TotalCents,
    string Currency);

/// <summary>The answer to <see cref="ListConfirmedReceipts"/>, oldest receipt first.</summary>
public sealed record ConfirmedReceipts(List<ConfirmedReceipt> Receipts);
