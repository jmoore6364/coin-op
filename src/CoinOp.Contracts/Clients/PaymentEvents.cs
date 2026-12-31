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

/// <summary>The numbers behind expected payments, so consumers and the UI agree on them.</summary>
public static class ExpectedPaymentRules
{
    /// <summary>Recurring payments (retainer and hourly periods) are made this many months ahead of today.</summary>
    public const int HorizonMonths = 3;
}
