namespace CoinOp.Contracts.Subscriptions;

/// <summary>
/// Published by the Subscriptions module once per bill date, when an active subscription bills within
/// <see cref="SubscriptionRules.RenewalNoticeDays"/> days. <paramref name="Drained"/> says it has gone unused
/// for <see cref="SubscriptionRules.DrainedAfterDays"/> days or more and is waiting for a keep-or-cancel review.
/// </summary>
public sealed record RenewalDue(
    Guid SubscriptionId,
    string TenantId,
    Guid EntityId,
    string Vendor,
    long PriceCents,
    string Currency,
    DateOnly BillsOn,
    bool Drained,
    DateTimeOffset NoticedAt);

/// <summary>Published by the Subscriptions module the first time a subscription is cancelled.</summary>
public sealed record SubscriptionCancelled(
    Guid SubscriptionId,
    string TenantId,
    Guid EntityId,
    string Vendor,
    long MonthlyCostCents,
    string Currency,
    DateTimeOffset CancelledAt);

/// <summary>The numbers behind the events, so consumers and the UI agree on them.</summary>
public static class SubscriptionRules
{
    /// <summary>A subscription unused (and unreviewed) for this many days loses a life.</summary>
    public const int DrainedAfterDays = 60;

    /// <summary>How far ahead of a bill date <see cref="RenewalDue"/> is published.</summary>
    public const int RenewalNoticeDays = 7;
}
