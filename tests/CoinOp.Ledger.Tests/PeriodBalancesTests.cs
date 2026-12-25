using CoinOp.Ledger.Reconciliation;

namespace CoinOp.Ledger.Tests;

public sealed class PeriodBalancesTests
{
    private static PeriodFacts Month(string period, long activity, long? opening = null, long? ending = null, bool reconciled = false, bool closed = false) =>
        new(period, opening, activity, ending, reconciled, closed);

    [Fact]
    public void Each_month_opens_where_the_one_before_closed()
    {
        var chain = PeriodBalances.Chain([Month("2026-03", -500), Month("2026-01", 2000, opening: 10_000), Month("2026-02", -1500)]);

        chain.Select(b => b.Period).ShouldBe(["2026-01", "2026-02", "2026-03"]);
        chain.Select(b => b.OpeningCents).ShouldBe([10_000L, 12_000L, 10_500L]);
        chain.Select(b => b.ClosingCents).ShouldBe([12_000L, 10_500L, 10_000L]);
        chain.Select(b => b.OpeningEntered).ShouldBe([true, false, false]);
    }

    [Fact]
    public void Without_an_opening_balance_nothing_can_be_worked_out()
    {
        var b = PeriodBalances.Chain([Month("2026-01", 2000, ending: 5000)]).Single();

        b.OpeningCents.ShouldBeNull();
        b.ClosingCents.ShouldBeNull();
        b.DifferenceCents.ShouldBeNull();
        b.Status.ShouldBe(PeriodStatus.OutOfBalance);
    }

    [Fact]
    public void An_entered_opening_balance_wins_over_the_carried_one()
    {
        var chain = PeriodBalances.Chain([Month("2026-01", 100, opening: 0), Month("2026-02", 100, opening: 5000)]);

        chain[1].OpeningCents.ShouldBe(5000);
        chain[1].ClosingCents.ShouldBe(5100);
    }

    [Fact]
    public void The_difference_is_the_statement_less_the_closing_balance()
    {
        var b = PeriodBalances.Chain([Month("2026-01", -4510, opening: 10_000, ending: 5000)]).Single();

        b.ClosingCents.ShouldBe(5490);
        b.DifferenceCents.ShouldBe(-490);
        b.Status.ShouldBe(PeriodStatus.OutOfBalance);
    }

    [Theory]
    [InlineData(null, false, false, PeriodStatus.Open)]
    [InlineData(5490L, false, false, PeriodStatus.OutOfBalance)]
    [InlineData(5490L, true, false, PeriodStatus.Reconciled)]
    [InlineData(5000L, true, false, PeriodStatus.OutOfBalance)] // marked, but an earlier month changed under it
    [InlineData(5490L, true, true, PeriodStatus.Closed)]
    public void Status_follows_the_statement_and_the_marks(long? ending, bool reconciled, bool closed, PeriodStatus status) =>
        PeriodBalances.Chain([Month("2026-01", -4510, opening: 10_000, ending: ending, reconciled: reconciled, closed: closed)])
            .Single().Status.ShouldBe(status);

    [Fact]
    public void A_card_owing_money_has_negative_balances()
    {
        var chain = PeriodBalances.Chain([Month("2026-01", -12_000, opening: -3000, ending: -15_000, reconciled: true), Month("2026-02", 15_000)]);

        chain[0].Status.ShouldBe(PeriodStatus.Reconciled);
        chain[1].OpeningCents.ShouldBe(-15_000);
        chain[1].ClosingCents.ShouldBe(0);
    }

    [Fact]
    public void With_no_opening_the_statement_ending_carries_into_the_next_month()
    {
        PeriodBalances.CarriedInto([Month("2026-01", 100, ending: 7000)], "2026-02").ShouldBe(7000);
    }

    [Fact]
    public void The_carried_opening_comes_from_the_latest_earlier_month()
    {
        IReadOnlyList<PeriodFacts> months = [Month("2026-01", 100, opening: 1000), Month("2026-03", 50), Month("2026-05", 1)];

        PeriodBalances.CarriedInto(months, "2026-01").ShouldBeNull();
        PeriodBalances.CarriedInto(months, "2026-02").ShouldBe(1100);
        PeriodBalances.CarriedInto(months, "2026-04").ShouldBe(1150);
    }

    [Fact]
    public void Balances_and_reasons_are_checked()
    {
        PeriodBalances.BalanceProblem(-25_00, "ending balance").ShouldBeNull();
        PeriodBalances.BalanceProblem(null, "opening balance").ShouldBeNull();
        PeriodBalances.BalanceProblem(PeriodBalances.MaxBalanceCents + 1, "ending balance")!.ShouldContain("too big");

        PeriodBalances.ReasonProblem("Late fee posted").ShouldBeNull();
        PeriodBalances.ReasonProblem("  ")!.ShouldContain("why");
        PeriodBalances.ReasonProblem(new string('x', PeriodBalances.MaxReasonLength + 1))!.ShouldContain("characters");
    }
}
