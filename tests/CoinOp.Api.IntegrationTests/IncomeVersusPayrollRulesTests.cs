using CoinOp.Payroll;

namespace CoinOp.Api.IntegrationTests;

// Payroll (#44): the cents arithmetic of contract income against payroll cost, by month and year to date, and the proportional
// split of payroll cost across contracts. Made-up figures only.
public sealed class IncomeVersusPayrollRulesTests
{
    private static readonly Guid Entity = Guid.NewGuid();
    private static readonly Guid ContractA = Guid.Parse("00000000-0000-0000-0000-00000000000a");
    private static readonly Guid ContractB = Guid.Parse("00000000-0000-0000-0000-00000000000b");
    private static readonly Guid Client = Guid.NewGuid();

    private static DateOnly D(int y, int m, int d) => new(y, m, d);

    private static ContractIncome In(Guid contract, long cents, DateOnly on) => new()
    {
        Id = Guid.NewGuid(), EntityId = Entity, ClientId = Client, ContractId = contract, ExpectedPaymentId = Guid.NewGuid(),
        AmountCents = cents, ReceivedOn = on,
    };

    private static PayRun Run(DateOnly pay, long gross, long employer = 0, long fees = 0, long withheld = 0)
    {
        var r = new PayRun { Id = Guid.NewGuid(), EntityId = Entity };
        r.Apply(new PayRunDetails(pay, pay.AddDays(-14), pay, "Owner", gross, withheld, employer, fees, 0, gross - withheld), DateTimeOffset.UnixEpoch);
        return r;
    }

    [Fact]
    public void Payroll_cost_is_gross_plus_employer_taxes_plus_fees_and_left_is_income_minus_it()
    {
        // Taxes withheld come out of gross pay: they are not added to the cost again.
        var view = IncomeVersusPayrollCalc.For(Entity,
            [In(ContractA, 10_000_01, D(2031, 1, 5)), In(ContractB, 2_500_00, D(2031, 1, 20))],
            [Run(D(2031, 1, 15), 5_000_00, 382_50, 45_00, withheld: 1_100_00), Run(D(2031, 1, 31), 5_000_00, 382_50, 45_00)],
            2031, D(2031, 12, 31));

        var jan = view.Months[0];
        jan.ShouldBe(new IncomeMonth("2031-01", 2, 12_500_01, 2, 10_000_00, 765_00, 90_00, 10_855_00, 1_645_01));
        view.ToDate.ShouldBe(jan with { Month = "2031" });
        view.Months.Count.ShouldBe(12);
        view.Months.Skip(1).ShouldAllBe(m => m.IncomeCents == 0 && m.PayrollCostCents == 0 && m.LeftCents == 0);
    }

    [Fact]
    public void Left_is_negative_when_payroll_cost_more_than_the_income()
    {
        var view = IncomeVersusPayrollCalc.For(Entity, [In(ContractA, 1_000_00, D(2031, 2, 1))], [Run(D(2031, 2, 15), 2_000_00, 153_00, 9_99)],
            2031, D(2031, 2, 28));
        view.ToDate.LeftCents.ShouldBe(1_000_00 - 2_162_99);
        view.Months.Select(m => m.Month).ShouldBe(["2031-01", "2031-02"]);
    }

    [Fact]
    public void Only_the_year_through_today_counts()
    {
        var income = new[] { In(ContractA, 100, D(2030, 12, 31)), In(ContractA, 200, D(2031, 3, 10)), In(ContractA, 400, D(2031, 3, 11)), In(ContractA, 800, D(2032, 1, 1)) };
        var runs = new[] { Run(D(2031, 3, 10), 10), Run(D(2031, 3, 11), 20) };

        var view = IncomeVersusPayrollCalc.For(Entity, income, runs, 2031, D(2031, 3, 10));
        view.Through.ShouldBe(D(2031, 3, 10));
        view.ToDate.IncomeCents.ShouldBe(200);
        view.ToDate.PayrollCostCents.ShouldBe(10);
        view.Months.Count.ShouldBe(3);
        view.Years.ShouldBe([2032, 2031, 2030]);

        var past = IncomeVersusPayrollCalc.For(Entity, income, runs, 2030, D(2031, 3, 10));
        past.Through.ShouldBe(D(2030, 12, 31));
        past.ToDate.IncomeCents.ShouldBe(100);

        var toCome = IncomeVersusPayrollCalc.For(Entity, income, runs, 2032, D(2031, 3, 10));
        toCome.Through.ShouldBeNull();
        toCome.Months.ShouldBeEmpty();
        toCome.Contracts.ShouldBeEmpty();
        toCome.ToDate.IncomeCents.ShouldBe(0);
    }

    [Fact]
    public void Income_is_by_contract_largest_first_with_its_share_of_payroll()
    {
        var view = IncomeVersusPayrollCalc.For(Entity,
            [In(ContractB, 1_000_00, D(2031, 1, 2)), In(ContractA, 4_000_00, D(2031, 1, 3)), In(ContractA, 4_000_00, D(2031, 2, 3))],
            [Run(D(2031, 1, 15), 4_000_00, 306_00, 90_00)],
            2031, D(2031, 3, 1));

        view.Contracts.ShouldBe([
            new ContractIncomeLine(ContractA, Client, 2, 8_000_00, 3_907_56, 4_092_44),
            new ContractIncomeLine(ContractB, Client, 1, 1_000_00, 488_44, 511_56),
        ]);
        view.Contracts.Sum(c => c.PayrollShareCents).ShouldBe(view.ToDate.PayrollCostCents);
        view.Contracts.Sum(c => c.LeftAfterShareCents).ShouldBe(view.ToDate.LeftCents);
    }

    [Fact]
    public void The_split_is_in_whole_cents_and_always_adds_up()
    {
        IncomeVersusPayrollCalc.Allocate(100, [1, 1, 1]).ShouldBe([34, 33, 33]);
        IncomeVersusPayrollCalc.Allocate(2, [1, 1, 1]).ShouldBe([1, 1, 0]);
        IncomeVersusPayrollCalc.Allocate(10, [1, 2, 7]).ShouldBe([1, 2, 7]);
        // Largest remainder: 5 × 0.3 = 1.5, 5 × 0.7 = 3.5 → a tie goes to the earlier one.
        IncomeVersusPayrollCalc.Allocate(5, [3, 7]).ShouldBe([2, 3]);
        IncomeVersusPayrollCalc.Allocate(7, [1, 0, 2]).ShouldBe([2, 0, 5]);
        IncomeVersusPayrollCalc.Allocate(0, [5, 5]).ShouldBe([0, 0]);
        // No income: nothing to split by.
        IncomeVersusPayrollCalc.Allocate(1_000, [0, 0]).ShouldBe([0, 0]);
        IncomeVersusPayrollCalc.Allocate(1_000, []).ShouldBeEmpty();

        var random = new Random(44);
        for (var i = 0; i < 500; i++)
        {
            var total = random.NextInt64(0, PayRunRules.MaxCents * 12);
            var weights = Enumerable.Range(0, random.Next(1, 9)).Select(_ => random.NextInt64(0, PayRunRules.MaxCents)).ToArray();
            var parts = IncomeVersusPayrollCalc.Allocate(total, weights);
            if (weights.Sum() == 0) { parts.ShouldAllBe(p => p == 0); continue; }
            parts.Sum().ShouldBe(total);
            parts.ShouldAllBe(p => p >= 0);
        }
    }

    [Fact]
    public void Big_figures_do_not_overflow()
    {
        var parts = IncomeVersusPayrollCalc.Allocate(PayRunRules.MaxCents * 100, [PayRunRules.MaxCents * 50, PayRunRules.MaxCents * 50, 1]);
        parts.Sum().ShouldBe(PayRunRules.MaxCents * 100);
        parts[2].ShouldBeInRange(0, 1);
    }

    [Fact]
    public void A_negative_total_or_weight_is_refused()
    {
        Should.Throw<ArgumentOutOfRangeException>(() => IncomeVersusPayrollCalc.Allocate(-1, [1]));
        Should.Throw<ArgumentOutOfRangeException>(() => IncomeVersusPayrollCalc.Allocate(1, [1, -1]));
    }
}
