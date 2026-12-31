namespace CoinOp.Contracts.Clients;

/// <summary>
/// Published by the Clients module (Worlds, #39) once for each new expected payment it makes from an active contract's
/// terms: a retainer period, an hourly invoice period or a milestone. Making them again never publishes one twice: the id
/// is stable for the contract and the period or milestone. <paramref name="AmountCents"/> is whole cents;
/// <paramref name="IsEstimate"/> is true for an hourly period (rate times expected hours, or zero without expected hours)
/// until the invoiced amount is set.
/// </summary>
public sealed record PaymentExpected(
    string TenantId,
    Guid EntityId,
    Guid ClientId,
    Guid ContractId,
    Guid ExpectedPaymentId,
    DateOnly DueDate,
    long AmountCents,
    bool IsEstimate);

/// <summary>
/// Published by the Clients module when an expected payment it published as <see cref="PaymentExpected"/> (and not yet
/// settled) takes a new due date or amount: new terms. The same id; the figures replace the earlier ones.
/// </summary>
public sealed record PaymentExpectationChanged(
    string TenantId,
    Guid EntityId,
    Guid ClientId,
    Guid ContractId,
    Guid ExpectedPaymentId,
    DateOnly DueDate,
    long AmountCents,
    bool IsEstimate);

/// <summary>
/// Published by the Clients module when an expected payment it published as <see cref="PaymentExpected"/> (and not yet
/// settled) is no longer expected: new terms no longer have it, or the contract ended before it was due.
/// </summary>
public sealed record PaymentExpectationWithdrawn(
    string TenantId,
    Guid EntityId,
    Guid ClientId,
    Guid ContractId,
    Guid ExpectedPaymentId);

/// <summary>
/// Recorded by the Clients module (Worlds, #40) on the contract's stream when the owner confirms that a deposit (a ledger
/// transaction, money in, under the same entity) pays an expected payment, and published through the outbox in the same
/// transaction. A deposit pays one expected payment at most. <paramref name="Partial"/>: it pays only part, and the rest is
/// still expected; otherwise the expected payment is received. <paramref name="AmountCents"/> is the deposit's, whole cents.
/// </summary>
public sealed record PaymentReceived(
    string TenantId,
    Guid EntityId,
    Guid ClientId,
    Guid ContractId,
    Guid ExpectedPaymentId,
    Guid TransactionId,
    long AmountCents,
    DateOnly ReceivedOn,
    bool Partial);

/// <summary>
/// Recorded by the Clients module on the contract's stream, and published, when a deposit confirmed as
/// <see cref="PaymentReceived"/> is taken off its expected payment again (the owner unmatched it, or the ledger moved the
/// deposit to another entity). The expected payment is expected again, less any other part already received.
/// </summary>
public sealed record PaymentUnmatched(
    string TenantId,
    Guid EntityId,
    Guid ClientId,
    Guid ContractId,
    Guid ExpectedPaymentId,
    Guid TransactionId,
    long AmountCents);

/// <summary>The numbers behind expected payments, so consumers and the UI agree on them.</summary>
public static class ExpectedPaymentRules
{
    /// <summary>Recurring payments (retainer and hourly periods) are made this many months ahead of today.</summary>
    public const int HorizonMonths = 3;
}
