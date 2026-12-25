using CoinOp.Contracts.Subscriptions;
using CoinOp.Ledger.Transactions;

namespace CoinOp.Ledger.Tests;

public sealed class SubscriptionLinkRulesTests
{
    private static readonly Guid Acme = Guid.NewGuid();
    private static readonly Guid Personal = Guid.NewGuid();

    private static FoundSubscription Life(Guid entity, bool active = true) => new(Guid.NewGuid(), true, entity, "Sample Software Co", active);

    [Fact]
    public void A_charge_and_an_active_subscription_of_the_same_player_link()
    {
        SubscriptionLinkRules.Refusal(Acme, -2000, Life(Acme)).ShouldBeNull();
    }

    [Fact]
    public void Another_players_subscription_is_refused()
    {
        SubscriptionLinkRules.Refusal(Acme, -2000, Life(Personal)).ShouldBe(SubscriptionLinkRules.OtherPlayer);
    }

    [Fact]
    public void A_cancelled_subscription_is_refused()
    {
        SubscriptionLinkRules.Refusal(Acme, -2000, Life(Acme, active: false)).ShouldBe(SubscriptionLinkRules.NotActive);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2000)]
    public void Money_in_is_not_a_bill(long cents)
    {
        SubscriptionLinkRules.Refusal(Acme, cents, Life(Acme)).ShouldBe(SubscriptionLinkRules.NotACharge);
    }

    [Fact]
    public void The_player_is_checked_before_anything_else()
    {
        SubscriptionLinkRules.Refusal(Acme, 2000, Life(Personal, active: false)).ShouldBe(SubscriptionLinkRules.OtherPlayer);
    }
}
