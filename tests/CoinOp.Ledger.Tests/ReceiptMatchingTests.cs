using CoinOp.Contracts.Documents;
using CoinOp.Ledger.Transactions;

namespace CoinOp.Ledger.Tests;

public sealed class ReceiptMatchingTests
{
    private static readonly Guid Acme = Guid.NewGuid();
    private static readonly Guid Personal = Guid.NewGuid();
    private static readonly DateOnly Day = new(2026, 11, 11);
    private static readonly ReceiptMatchingOptions Window = new();

    private static ConfirmedReceipt Receipt(long cents = 1250, Guid? entity = null, string currency = "USD") =>
        new(Guid.NewGuid(), entity ?? Acme, "lunch.png", "Sample Diner", Day, cents, currency);

    private static MatchCandidate Charge(int daysAfter, long cents = -1250, Guid? entity = null, string currency = "USD", string description = "Sample Diner") =>
        new(Guid.NewGuid(), entity ?? Acme, Day.AddDays(daysAfter), cents, currency, description);

    private static FoundReceipt Found(Guid id, long? cents = 1250, Guid? entity = null, bool confirmed = true) =>
        new(id, true, entity ?? Acme, confirmed, Day, cents, "USD");

    [Fact]
    public void Same_amount_charges_in_the_window_are_suggested_closest_first()
    {
        var later = Charge(4);
        var sameDay = Charge(0);
        var next = Charge(1);
        ReceiptMatching.Suggest(Receipt(), [later, sameDay, next], Window)
            .ShouldBe([new(sameDay.TransactionId, 0), new(next.TransactionId, 1), new(later.TransactionId, 4)]);
    }

    [Fact]
    public void The_window_is_zero_to_five_days_after_by_default()
    {
        var before = Charge(-1);
        var edge = Charge(5);
        var tooLate = Charge(6);
        ReceiptMatching.Suggest(Receipt(), [before, edge, tooLate], Window).ShouldBe([new(edge.TransactionId, 5)]);
    }

    [Fact]
    public void The_window_can_be_widened()
    {
        var before = Charge(-2);
        var late = Charge(8);
        var wide = new ReceiptMatchingOptions { DaysBefore = 2, DaysAfter = 10 };
        ReceiptMatching.Suggest(Receipt(), [late, before], wide).ShouldBe([new(before.TransactionId, -2), new(late.TransactionId, 8)]);
    }

    [Fact]
    public void Other_amounts_money_in_other_currencies_and_other_players_are_never_suggested()
    {
        var charges = new[]
        {
            Charge(0, cents: -1251),
            Charge(0, cents: 1250),
            Charge(0, currency: "EUR"),
            Charge(0, entity: Personal),
        };
        ReceiptMatching.Suggest(Receipt(), charges, Window).ShouldBeEmpty();
    }

    [Fact]
    public void Ties_on_distance_go_to_the_earlier_charge()
    {
        var before = Charge(-1);
        var after = Charge(1);
        var wide = new ReceiptMatchingOptions { DaysBefore = 1, DaysAfter = 1 };
        ReceiptMatching.Suggest(Receipt(), [after, before], wide).Select(s => s.TransactionId).ShouldBe([before.TransactionId, after.TransactionId]);
    }

    [Fact]
    public void A_confirmed_receipt_and_a_free_same_amount_charge_of_the_same_player_match()
    {
        var charge = Charge(2);
        ReceiptMatching.Refusal(charge, null, Found(Guid.NewGuid()), null).ShouldBeNull();
    }

    [Fact]
    public void Matching_again_to_the_same_charge_is_allowed()
    {
        var charge = Charge(0);
        var id = Guid.NewGuid();
        ReceiptMatching.Refusal(charge, id, Found(id), null).ShouldBeNull();
    }

    [Fact]
    public void Matches_are_refused_with_the_reason()
    {
        var charge = Charge(0);
        var id = Guid.NewGuid();
        ReceiptMatching.Refusal(charge, null, Found(id, entity: Personal), null).ShouldBe(ReceiptMatching.OtherPlayer);
        ReceiptMatching.Refusal(Charge(0, cents: 1250), null, Found(id), null).ShouldBe(ReceiptMatching.NotACharge);
        ReceiptMatching.Refusal(charge, null, Found(id, confirmed: false), null).ShouldBe(ReceiptMatching.NotConfirmed);
        ReceiptMatching.Refusal(charge, Guid.NewGuid(), Found(id), null).ShouldBe(ReceiptMatching.ChargeTaken);
        ReceiptMatching.Refusal(charge, null, Found(id), Guid.NewGuid()).ShouldBe(ReceiptMatching.ReceiptTaken);
        ReceiptMatching.Refusal(charge, null, Found(id, cents: 1300), null).ShouldBe(ReceiptMatching.DifferentAmount);
        ReceiptMatching.Refusal(Charge(0, currency: "EUR"), null, Found(id), null).ShouldBe(ReceiptMatching.DifferentCurrency);
    }
}
