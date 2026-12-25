namespace CoinOp.Contracts.Ledger;

/// <summary>
/// Published by the Ledger module when the user links a charge (a ledger transaction) to a subscription.
/// Both are under the same entity: the ledger refuses any other link. The Subscriptions module takes the
/// subscription's last-billed date from the charges linked to it.
/// </summary>
public sealed record TransactionLinkedToSubscription(
    Guid TransactionId,
    Guid SubscriptionId,
    string TenantId,
    Guid EntityId,
    DateOnly PostedOn,
    long AmountCents,
    DateTimeOffset LinkedAt);

/// <summary>Published by the Ledger module when a charge is unlinked from a subscription (or relinked to another).</summary>
public sealed record TransactionUnlinkedFromSubscription(
    Guid TransactionId,
    Guid SubscriptionId,
    string TenantId,
    Guid EntityId,
    DateTimeOffset UnlinkedAt);
