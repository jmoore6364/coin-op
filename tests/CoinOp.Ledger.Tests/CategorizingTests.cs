using CoinOp.Ledger.Transactions;
using CoinOp.SharedKernel.Tenancy;

namespace CoinOp.Ledger.Tests;

public sealed class CategorizingTests
{
    private static readonly IReadOnlyList<string> Set = DefaultCategories.Business;

    [Fact]
    public void A_business_and_personal_start_with_their_own_categories()
    {
        DefaultCategories.For(EntityKind.Business).ShouldContain("Contractors");
        DefaultCategories.For(EntityKind.Personal).ShouldContain("Groceries");
        DefaultCategories.For(EntityKind.Personal).ShouldNotContain("Contractors");
        DefaultCategories.Business.ShouldBeUnique();
        DefaultCategories.Personal.ShouldBeUnique();
    }

    [Fact]
    public void One_line_categorizes_and_takes_the_set_spelling()
    {
        var (lines, errors) = CategoryRules.CleanLines(-1200, [new CategoryLine(" software ", -1200)], Set);

        errors.ShouldBeEmpty();
        lines.ShouldBe([new CategoryLine("Software", -1200)]);
    }

    [Fact]
    public void No_lines_clears_the_category()
    {
        var (lines, errors) = CategoryRules.CleanLines(-1200, [], Set);

        errors.ShouldBeEmpty();
        lines.ShouldBeEmpty();
    }

    [Fact]
    public void A_split_must_add_up_to_the_cent()
    {
        CategoryRules.CleanLines(-1000, [new("Software", -333), new("Office", -333), new("Fees", -334)], Set).Errors.ShouldBeEmpty();

        var (_, errors) = CategoryRules.CleanLines(-1000, [new("Software", -333), new("Office", -333), new("Fees", -333)], Set);
        errors["lines"][0].ShouldBe("The lines add up to -9.99, not -10.00.");
    }

    [Theory]
    [InlineData(-1000, -1100, 100)]
    [InlineData(-1000, -1000, 0)]
    [InlineData(1000, 1100, -100)]
    public void Split_lines_share_the_sign_of_the_total(long total, long first, long second)
    {
        var (_, errors) = CategoryRules.CleanLines(total, [new("Software", first), new("Office", second)], Set);

        errors["lines"][0].ShouldContain("same sign");
    }

    [Fact]
    public void A_single_line_must_match_the_amount_too()
    {
        CategoryRules.CleanLines(-1000, [new("Software", -999)], Set).Errors.ShouldContainKey("lines");
    }

    [Fact]
    public void Unknown_blank_and_repeated_categories_are_refused()
    {
        CategoryRules.CleanLines(-10, [new("Groceries", -10)], Set).Errors["lines"][0].ShouldContain("not one of");
        CategoryRules.CleanLines(-10, [new(" ", -10)], Set).Errors["lines"][0].ShouldBe("Pick a category for every line.");
        CategoryRules.CleanLines(-10, [new("Fees", -5), new("fees", -5)], Set).Errors["lines"][0].ShouldContain("more than one line");
        CategoryRules.CleanLines(-21, [.. Enumerable.Range(0, 21).Select(_ => new CategoryLine("Fees", -1))], Set)
            .Errors["lines"][0].ShouldContain("20 lines or fewer");
    }

    [Fact]
    public void A_category_set_is_trimmed_and_checked()
    {
        var (names, errors) = CategoryRules.CleanSet([" Software ", "Pets"]);
        errors.ShouldBeEmpty();
        names.ShouldBe(["Software", "Pets"]);

        CategoryRules.CleanSet([]).Errors.ShouldContainKey("categories");
        CategoryRules.CleanSet(["Pets", "PETS"]).Errors["categories"][0].ShouldContain("twice");
        CategoryRules.CleanSet(["Pets", ""]).Errors["categories"][0].ShouldContain("needs a name");
        CategoryRules.CleanSet([new string('x', 41)]).Errors["categories"][0].ShouldContain("too long");
    }

    [Fact]
    public void Totals_add_and_take_away_lines_and_drop_empty_categories()
    {
        var cents = new Dictionary<string, long>();
        var counts = new Dictionary<string, int>();

        CategoryTotals.Apply(cents, counts, CategoryTotals.Effective(-1000, []), 1);
        cents.ShouldBe(new Dictionary<string, long> { [CategoryTotals.Uncategorized] = -1000 });

        // Split it: uncategorized goes away, the two lines arrive.
        List<CategoryLine> split = [new("Software", -600), new("Office", -400)];
        CategoryTotals.Apply(cents, counts, CategoryTotals.Effective(-1000, []), -1);
        CategoryTotals.Apply(cents, counts, CategoryTotals.Effective(-1000, split), 1);

        cents.ShouldBe(new Dictionary<string, long> { ["Software"] = -600, ["Office"] = -400 });
        counts.ShouldBe(new Dictionary<string, int> { ["Software"] = 1, ["Office"] = 1 });
    }

    [Fact]
    public void A_zero_amount_row_still_counts_until_it_goes()
    {
        var cents = new Dictionary<string, long>();
        var counts = new Dictionary<string, int>();

        CategoryTotals.Apply(cents, counts, CategoryTotals.Effective(0, []), 1);
        counts[CategoryTotals.Uncategorized].ShouldBe(1);
        CategoryTotals.Apply(cents, counts, CategoryTotals.Effective(0, []), -1);
        cents.ShouldBeEmpty();
    }

    [Fact]
    public void Transaction_ids_are_stable_per_account_and_row()
    {
        var account = Guid.NewGuid();

        TransactionIds.For(account, "abc").ShouldBe(TransactionIds.For(account, "abc"));
        TransactionIds.For(account, "abc").ShouldNotBe(TransactionIds.For(account, "abd"));
        TransactionIds.For(account, "abc").ShouldNotBe(TransactionIds.For(Guid.NewGuid(), "abc"));
    }
}
