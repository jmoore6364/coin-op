using CoinOp.Contracts.Subscriptions;

namespace CoinOp.Ledger.Transactions;

/// <summary>
/// When a ledger transaction may be linked to a subscription (#15). The link is made by hand; there is no
/// automatic detection in v1. Money never mixes between entities, so the charge and the subscription must
/// be under the same entity.
/// </summary>
public static class SubscriptionLinkRules
{
    public const string OtherPlayer = "A charge can only be linked to a subscription of the same player.";
    public const string NotActive = "That subscription is cancelled. Link a charge to an active one.";
    public const string NotACharge = "Only a charge (money out) can be linked to a subscription.";

    /// <summary>Why the link is refused, or null when it is allowed. The subscription must have been found.</summary>
    public static string? Refusal(Guid transactionEntityId, long transactionAmountCents, FoundSubscription subscription)
    {
        if (subscription.EntityId != transactionEntityId) return OtherPlayer;
        if (!subscription.Active) return NotActive;
        if (transactionAmountCents >= 0) return NotACharge;
        return null;
    }
}
