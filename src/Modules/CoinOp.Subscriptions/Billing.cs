using CoinOp.Contracts.Ledger;
using CoinOp.Contracts.Subscriptions;

namespace CoinOp.Subscriptions;

// Lives (#15): a subscription's last-billed date comes from the bank. The user links a ledger charge to a
// subscription on the Coins page; the ledger publishes the link and these handlers keep the charges linked
// to each subscription. Linking and unlinking go through one sequential local queue, in order.

/// <summary>A ledger charge linked to a subscription.</summary>
public sealed record BilledCharge(Guid TransactionId, DateOnly PostedOn, long AmountCents);

/// <summary>Answers <see cref="FindSubscription"/> for other modules.</summary>
public static class FindSubscriptionHandler
{
    public static async Task<FoundSubscription> Handle(FindSubscription query, ISubscriptionsStore store, CancellationToken ct)
    {
        await using var session = store.QuerySession(query.TenantId);
        var s = await session.LoadAsync<Subscription>(query.SubscriptionId, ct);
        return s is null
            ? new FoundSubscription(query.SubscriptionId, false, Guid.Empty, "", false)
            : new FoundSubscription(s.Id, true, s.EntityId, s.Vendor, s.Status == SubscriptionStatus.Active);
    }
}

public static class SubscriptionBillingHandler
{
    public static async Task Handle(TransactionLinkedToSubscription message, ISubscriptionsStore store, TimeProvider clock, CancellationToken ct)
    {
        await using var session = store.LightweightSession(message.TenantId);
        var s = await session.LoadAsync<Subscription>(message.SubscriptionId, ct);
        // The ledger only links within one entity; anything else is ignored rather than mixing entities.
        if (s is null || s.EntityId != message.EntityId) return;
        if (!s.RecordCharge(new BilledCharge(message.TransactionId, message.PostedOn, message.AmountCents), clock.GetUtcNow())) return;
        session.Store(s);
        await session.SaveChangesAsync(ct);
    }

    public static async Task Handle(TransactionUnlinkedFromSubscription message, ISubscriptionsStore store, TimeProvider clock, CancellationToken ct)
    {
        await using var session = store.LightweightSession(message.TenantId);
        var s = await session.LoadAsync<Subscription>(message.SubscriptionId, ct);
        if (s is null || !s.RemoveCharge(message.TransactionId, clock.GetUtcNow())) return;
        session.Store(s);
        await session.SaveChangesAsync(ct);
    }
}
