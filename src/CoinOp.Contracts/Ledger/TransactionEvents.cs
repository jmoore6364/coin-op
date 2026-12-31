namespace CoinOp.Contracts.Ledger;

// Coins: every transaction the ledger records, for modules that keep their own copy of what they need (Worlds matches
// deposits to client payments, #40). They never read the ledger's schema.

/// <summary>
/// Published by the Ledger module once for each new transaction it records (a statement row imported from a CSV or OFX
/// file, or approved from a PDF statement), through the outbox in the same transaction. A row already imported is not
/// recorded again, so it is not published again; a redelivery carries the same <paramref name="TransactionId"/>.
/// </summary>
/// <param name="EntityId">The entity the transaction is under: the account's.</param>
/// <param name="AmountCents">Whole cents. Positive = money in, negative = money out.</param>
/// <param name="Description">As the statement describes it, long digit runs already masked (never a full account number).</param>
public sealed record TransactionRecorded(
    string TenantId,
    Guid EntityId,
    Guid AccountId,
    Guid TransactionId,
    DateOnly PostedOn,
    long AmountCents,
    string Description,
    DateTimeOffset RecordedAt);

/// <summary>
/// Published by the Ledger module when a transaction is moved to another entity on the same account (a personal deposit on
/// the business account, say). From then on it is <paramref name="ToEntityId"/>'s.
/// </summary>
public sealed record TransactionMovedToEntity(
    string TenantId,
    Guid TransactionId,
    Guid FromEntityId,
    Guid ToEntityId,
    DateTimeOffset MovedAt);
