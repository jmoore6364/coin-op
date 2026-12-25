using CoinOp.Contracts.Subscriptions;
using CoinOp.Subscriptions;

namespace CoinOp.Api.IntegrationTests;

// Home screen (#16): which lives are at risk. Pure rules, no database.
public sealed class LivesAtRiskRulesTests
{
    private static readonly DateOnly Today = new(2030, 6, 15);

    private static Subscription Life(string vendor, DateOnly nextBill, DateOnly? lastUsed, bool cancelled = false) => new()
    {
        Id = Guid.NewGuid(),
        Vendor = vendor,
        PriceCents = 1000,
        BillingCycle = BillingCycle.Monthly,
        NextBillDate = nextBill,
        LastUsedOn = lastUsed,
        CreatedAt = new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero),
        Status = cancelled ? SubscriptionStatus.Cancelled : SubscriptionStatus.Active,
    };

    [Fact]
    public void Drained_and_renewing_within_the_window_are_at_risk_drained_first()
    {
        var lives = LivesAtRiskRules.Pick(
        [
            Life("Renews today", Today, Today),
            Life("Renews last day", Today.AddDays(SubscriptionRules.RenewalNoticeDays), Today),
            Life("Renews after", Today.AddDays(SubscriptionRules.RenewalNoticeDays + 1), Today),
            Life("Billed yesterday", Today.AddDays(-1), Today),
            Life("Drained", Today.AddDays(20), Today.AddDays(-SubscriptionRules.DrainedAfterDays)),
            Life("Cancelled", Today.AddDays(1), Today.AddDays(-90), cancelled: true),
        ], Today);

        lives.Select(l => l.Vendor).ShouldBe(["Drained", "Renews today", "Renews last day"]);
        lives[0].Drained.ShouldBeTrue();
        lives[0].RenewsInDays.ShouldBeNull();
        lives[1].RenewsInDays.ShouldBe(0);
        lives[2].RenewsInDays.ShouldBe(SubscriptionRules.RenewalNoticeDays);
    }

    [Fact]
    public void A_drained_life_renewing_soon_is_listed_once_with_both()
    {
        var lives = LivesAtRiskRules.Pick([Life("Both", Today.AddDays(3), Today.AddDays(-100))], Today);

        lives.Count.ShouldBe(1);
        lives[0].Drained.ShouldBeTrue();
        lives[0].RenewsInDays.ShouldBe(3);
    }
}
