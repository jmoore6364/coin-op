using CoinOp.Ledger.Transfers;

namespace CoinOp.Ledger.Tests;

public sealed class TransferRulesTests
{
    [Theory]
    [InlineData(TransferKind.OwnerContribution, 1000, -1000)]
    [InlineData(TransferKind.OwnerDistribution, -1000, 1000)]
    [InlineData(TransferKind.Reimbursement, -1000, 1000)]
    [InlineData(TransferKind.Mileage, -1000, 1000)]
    public void Each_kind_posts_opposite_sides_that_cancel_out(TransferKind kind, long business, long personal)
    {
        var sides = TransferRules.Sides(kind, 1000);

        sides.ShouldBe((business, personal));
        (sides.Business + sides.Personal).ShouldBe(0);
    }

    [Fact]
    public void Reimbursements_and_mileage_start_owed_and_owner_transfers_posted()
    {
        TransferRules.StartingStatus(TransferKind.Reimbursement).ShouldBe(TransferStatus.Owed);
        TransferRules.StartingStatus(TransferKind.Mileage).ShouldBe(TransferStatus.Owed);
        TransferRules.StartingStatus(TransferKind.OwnerContribution).ShouldBe(TransferStatus.Posted);
        TransferRules.StartingStatus(TransferKind.OwnerDistribution).ShouldBe(TransferStatus.Posted);
    }

    [Theory]
    [InlineData("10", 70, 700)]
    [InlineData("12.3", 75, 923)] // 922.5 rounds half away from zero
    [InlineData("0.1", 67, 7)] // 6.7
    [InlineData("100.4", 1, 100)]
    public void Mileage_is_miles_times_the_rate_to_the_cent(string miles, long rate, long cents) =>
        TransferRules.MileageCents(decimal.Parse(miles, System.Globalization.CultureInfo.InvariantCulture), rate).ShouldBe(cents);

    [Fact]
    public void The_rate_on_a_day_is_the_latest_starting_on_or_before_it()
    {
        IReadOnlyList<MileageRate> rates = [new(new DateOnly(2030, 1, 1), 70), new(new DateOnly(2031, 1, 1), 72), new(new DateOnly(2030, 7, 1), 71)];

        TransferRules.RateOn(rates, new DateOnly(2029, 12, 31)).ShouldBeNull();
        TransferRules.RateOn(rates, new DateOnly(2030, 1, 1))!.CentsPerMile.ShouldBe(70);
        TransferRules.RateOn(rates, new DateOnly(2030, 8, 15))!.CentsPerMile.ShouldBe(71);
        TransferRules.RateOn(rates, new DateOnly(2031, 1, 1))!.CentsPerMile.ShouldBe(72);
    }

    [Theory]
    [InlineData(null, "Enter the miles")]
    [InlineData("0", "Enter the miles")]
    [InlineData("-3", "Enter the miles")]
    [InlineData("1.25", "one decimal")]
    [InlineData("10001", "or fewer")]
    public void Miles_must_be_positive_with_one_decimal_at_most(string? miles, string problem) =>
        TransferRules.MilesProblem(miles is null ? null : decimal.Parse(miles, System.Globalization.CultureInfo.InvariantCulture))!.ShouldContain(problem);

    [Fact]
    public void Good_miles_have_no_problem()
    {
        TransferRules.MilesProblem(12.5m).ShouldBeNull();
        TransferRules.MilesProblem(10_000m).ShouldBeNull();
    }

    [Fact]
    public void Rates_are_sorted_and_checked()
    {
        var (rates, errors) = TransferRules.CleanRates([new(new DateOnly(2031, 1, 1), 72), new(new DateOnly(2030, 1, 1), 70)]);
        errors.ShouldBeEmpty();
        rates.Select(r => r.CentsPerMile).ShouldBe([70, 72]);

        TransferRules.CleanRates([]).Errors.ShouldContainKey("rates");
        TransferRules.CleanRates([new(new DateOnly(2030, 1, 1), 0)]).Errors["rates"][0].ShouldContain("whole cents");
        TransferRules.CleanRates([new(new DateOnly(2030, 1, 1), 70), new(new DateOnly(2030, 1, 1), 71)]).Errors["rates"][0].ShouldContain("Two rates");
    }

    [Fact]
    public void The_placeholder_rate_applies_from_long_ago()
    {
        TransferRules.RateOn([TransferRules.PlaceholderRate], new DateOnly(2026, 12, 24)).ShouldBe(TransferRules.PlaceholderRate);
    }

    [Fact]
    public void A_transaction_always_gets_the_same_reimbursement_id()
    {
        var tx = Guid.NewGuid();

        TransferRules.ReimbursementIdFor(tx).ShouldBe(TransferRules.ReimbursementIdFor(tx));
        TransferRules.ReimbursementIdFor(tx).ShouldNotBe(TransferRules.ReimbursementIdFor(Guid.NewGuid()));
        TransferRules.ReimbursementIdFor(tx).ShouldNotBe(tx);
    }
}
