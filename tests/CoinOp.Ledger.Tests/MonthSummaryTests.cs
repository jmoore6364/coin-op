using CoinOp.Ledger.Transactions;

namespace CoinOp.Ledger.Tests;

public sealed class MonthSummaryTests
{
    private static (long, IReadOnlyList<CategoryLine>) Row(long cents, params CategoryLine[] lines) => (cents, lines);

    [Fact]
    public void An_empty_month_is_all_zero()
    {
        MonthSummary.Of([], null).ShouldBe(new MonthFigures(0, 0, 0, 0));
    }

    [Fact]
    public void Money_in_and_out_are_kept_apart_even_uncategorized()
    {
        var figures = MonthSummary.Of([Row(250000), Row(-12000), Row(-3050)], null);

        figures.ShouldBe(new MonthFigures(250000, -15050, 234950, 0));
    }

    [Fact]
    public void A_split_counts_each_line_on_its_own_side()
    {
        // A refund line inside a split charge is money in.
        var figures = MonthSummary.Of([Row(-8000, new CategoryLine("Software", -10000), new CategoryLine("Refunds", 2000))], null);

        figures.ShouldBe(new MonthFigures(2000, -10000, -8000, 0));
    }

    [Fact]
    public void Transfers_count_on_this_sides_own_sign()
    {
        var transfers = new Dictionary<string, long> { ["Owner contribution"] = 500000, ["Owner distribution"] = -100000 };

        var figures = MonthSummary.Of([Row(-2500)], transfers);

        figures.ShouldBe(new MonthFigures(500000, -102500, 397500, 400000));
    }
}
