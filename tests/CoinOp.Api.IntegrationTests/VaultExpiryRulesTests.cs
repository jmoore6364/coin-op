using CoinOp.Contracts.Documents;
using CoinOp.Documents.Vault;

namespace CoinOp.Api.IntegrationTests;

// Inventory (#29): when a document is expiring or expired, and when DocumentExpiring is due. Pure rules, no database.
public sealed class VaultExpiryRulesTests
{
    private static readonly DateOnly Today = new(2030, 3, 15);

    [Fact]
    public void Expiring_from_30_days_before_through_the_day_itself_then_expired()
    {
        VaultExpiry.StateOf(null, Today).ShouldBe(VaultExpiryState.None);
        VaultExpiry.StateOf(Today.AddDays(DocumentExpiryRules.NoticeDays + 1), Today).ShouldBe(VaultExpiryState.Current);
        VaultExpiry.StateOf(Today.AddDays(DocumentExpiryRules.NoticeDays), Today).ShouldBe(VaultExpiryState.Expiring);
        VaultExpiry.StateOf(Today.AddDays(1), Today).ShouldBe(VaultExpiryState.Expiring);
        VaultExpiry.StateOf(Today, Today).ShouldBe(VaultExpiryState.Expiring);
        VaultExpiry.StateOf(Today.AddDays(-1), Today).ShouldBe(VaultExpiryState.Expired);
        VaultExpiry.StateOf(Today.AddYears(-3), Today).ShouldBe(VaultExpiryState.Expired);
    }

    [Fact]
    public void Days_left_count_down_through_zero()
    {
        VaultExpiry.DaysLeft(null, Today).ShouldBeNull();
        VaultExpiry.DaysLeft(Today.AddDays(30), Today).ShouldBe(30);
        VaultExpiry.DaysLeft(Today, Today).ShouldBe(0);
        VaultExpiry.DaysLeft(Today.AddDays(-2), Today).ShouldBe(-2);
        // Across a month and a leap day.
        VaultExpiry.DaysLeft(new DateOnly(2032, 3, 1), new DateOnly(2032, 2, 28)).ShouldBe(2);
        VaultExpiry.NoticeFrom(new DateOnly(2030, 4, 14)).ShouldBe(Today);
    }

    [Fact]
    public void A_notice_is_due_once_per_expiry_date_while_expiring()
    {
        var soon = Today.AddDays(10);
        VaultExpiry.NoticeDue(soon, null, Today).ShouldBeTrue();
        VaultExpiry.NoticeDue(soon, soon, Today).ShouldBeFalse();
        // A new date (renewed) is a new notice, once it comes near.
        VaultExpiry.NoticeDue(soon, Today.AddDays(-300), Today).ShouldBeTrue();
        VaultExpiry.NoticeDue(Today.AddDays(31), null, Today).ShouldBeFalse();
        VaultExpiry.NoticeDue(Today, null, Today).ShouldBeTrue();
        // Already run out: too late for a heads-up.
        VaultExpiry.NoticeDue(Today.AddDays(-1), null, Today).ShouldBeFalse();
        VaultExpiry.NoticeDue(null, null, Today).ShouldBeFalse();
    }
}
