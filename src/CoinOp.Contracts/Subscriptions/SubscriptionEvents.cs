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

/// <summary>
/// Query answered by the Subscriptions module (request/reply over Wolverine): what other modules may know about
/// one subscription, such as the ledger checking a link before it records one.
/// </summary>
public sealed record FindSubscription(string TenantId, Guid SubscriptionId);

/// <summary>The answer to <see cref="FindSubscription"/>. <paramref name="Found"/> is false for an unknown id.</summary>
public sealed record FoundSubscription(Guid SubscriptionId, bool Found, Guid EntityId, string Vendor, bool Active);

/// <summary>
/// Asks the Subscriptions module (request/reply over Wolverine, run for the account's tenant) to run its renewal check now,
/// as the sweep does on its timer. Levels (#33) sends it for "check now". The answer lists the <see cref="RenewalDue"/>
/// notices it sent: each is also published as usual, once per bill date, so a check finds only what the sweep did not.
/// </summary>
public sealed record CheckRenewals(string TenantId);

/// <summary>The answer to <see cref="CheckRenewals"/>.</summary>
public sealed record RenewalsChecked(IReadOnlyList<RenewalDue> Notices);
