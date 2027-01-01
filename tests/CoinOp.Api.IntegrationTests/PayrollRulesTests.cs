using CoinOp.Payroll;

namespace CoinOp.Api.IntegrationTests;

// Payroll (#43): the pure rules of a pay run, its totals, and reading a payroll export through a column mapping. Made-up
// figures and a made-up column layout only; the "ID numbers" here are invented and only shaped like real ones.
public sealed class PayrollRulesTests
{
    private static PayRunDetails Run(string label = "Owner", long gross = 500_000, long withheld = 110_000, long employer = 38_250,
        long fees = 4_500, long other = 25_000, long net = 365_000, DateOnly? pay = null) =>
        new(pay ?? new DateOnly(2031, 1, 15), new DateOnly(2031, 1, 1), new DateOnly(2031, 1, 15), label, gross, withheld, employer, fees, other, net);

    private static PayRun Stored(PayRunDetails d)
    {
        var r = new PayRun { Id = Guid.NewGuid(), EntityId = Guid.NewGuid() };
        r.Apply(d, DateTimeOffset.UnixEpoch);
        return r;
    }

    [Fact]
    public void Net_pay_is_checked_against_gross_minus_withheld_and_other_deductions()
    {
        var good = Run();
        PayRunRules.ExpectedNet(good).ShouldBe(365_000);
        PayRunRules.NetMismatch(good).ShouldBeFalse();
        // Employer taxes and fees are on top of gross: they change the cost, not the net.
        PayRunRules.TotalCost(good).ShouldBe(500_000 + 38_250 + 4_500);

        PayRunRules.NetMismatch(good with { NetCents = 364_999 }).ShouldBeTrue();
        PayRunRules.NetMismatch(good with { EmployerTaxesCents = 1, FeesCents = 2 }).ShouldBeFalse();
    }

    [Fact]
    public void The_key_is_pay_date_employee_and_gross_whatever_the_case_or_spacing()
    {
        PayRunRules.Key(Run(" owner ")).ShouldBe(PayRunRules.Key(Run("OWNER")));
        PayRunRules.Key(Run("Sample  Employee")).ShouldBe(PayRunRules.Key(Run("sample employee")));
        PayRunRules.Key(Run()).ShouldBe("2031-01-15|OWNER|500000");
        // The other figures do not make it another pay run.
        PayRunRules.Key(Run(net: 1, fees: 9)).ShouldBe(PayRunRules.Key(Run()));
        PayRunRules.Key(Run(gross: 500_001)).ShouldNotBe(PayRunRules.Key(Run()));
        PayRunRules.Key(Run(pay: new DateOnly(2031, 1, 16))).ShouldNotBe(PayRunRules.Key(Run()));
        PayRunRules.Key(Run("Sample Employee")).ShouldNotBe(PayRunRules.Key(Run()));
    }

    [Theory]
    [InlineData("900-12-3456")] // shaped like an SSN
    [InlineData("900 12 3456")]
    [InlineData("98-7654321")] // shaped like an EIN
    [InlineData("Owner 000123456789")] // like an account number
    [InlineData("12345")]
    public void A_label_that_looks_like_an_id_or_account_number_is_refused(string label)
    {
        PayRunRules.LooksLikeANumber(label).ShouldBeTrue();
        PayRunRules.Validate(Run(label)).Keys.ShouldBe(["employeeLabel"]);
    }

    [Theory]
    [InlineData("Owner")]
    [InlineData("Sample Employee 2")]
    [InlineData("Contractor #1234")]
    public void A_plain_label_is_fine(string label)
    {
        PayRunRules.LooksLikeANumber(label).ShouldBeFalse();
        PayRunRules.Validate(Run(label)).ShouldBeEmpty();
    }

    [Fact]
    public void Refuses_missing_negative_and_impossible_figures()
    {
        PayRunRules.Validate(Run("  ")).Keys.ShouldBe(["employeeLabel"]);
        PayRunRules.Validate(Run(new string('x', PayRunRules.MaxLabelLength + 1))).Keys.ShouldBe(["employeeLabel"]);
        PayRunRules.Validate(Run(gross: 0)).Keys.ShouldBe(["grossCents"]);
        PayRunRules.Validate(Run(withheld: -1, net: -5)).Keys.ShouldBe(["employeeTaxesCents", "netCents"], ignoreOrder: true);
        PayRunRules.Validate(Run(fees: PayRunRules.MaxCents + 1)).Keys.ShouldBe(["feesCents"]);
        PayRunRules.Validate(Run() with { PeriodEnd = new DateOnly(2030, 12, 31) }).Keys.ShouldBe(["periodEnd"]);
        PayRunRules.Validate(Run() with { PeriodStart = new DateOnly(2029, 1, 1) }).Keys.ShouldBe(["periodEnd"]);
        PayRunRules.Validate(Run() with { PayDate = default }).Keys.ShouldBe(["payDate"]);
        // A net that does not add up is only a warning.
        PayRunRules.Validate(Run(net: 1)).ShouldBeEmpty();
    }

    [Fact]
    public void Totals_are_by_month_of_pay_date_and_for_the_year()
    {
        var runs = new[]
        {
            Stored(Run(pay: new DateOnly(2031, 1, 15))),
            Stored(Run(pay: new DateOnly(2031, 1, 31), gross: 100_000, withheld: 20_000, employer: 7_650, fees: 0, other: 0, net: 80_000)),
            Stored(Run(pay: new DateOnly(2031, 3, 15))),
            Stored(Run(pay: new DateOnly(2030, 12, 31))),
        };

        var totals = PayrollTotalsCalc.For(runs, 2031);

        totals.Year.ShouldBe(2031);
        totals.Years.ShouldBe([2031, 2030]);
        totals.Months.Select(m => m.Month).ShouldBe(["2031-01", "2031-03"]);
        var jan = totals.Months[0];
        jan.PayRuns.ShouldBe(2);
        jan.GrossCents.ShouldBe(600_000);
        jan.EmployeeTaxesCents.ShouldBe(130_000);
        jan.EmployerTaxesCents.ShouldBe(45_900);
        jan.FeesCents.ShouldBe(4_500);
        jan.OtherDeductionsCents.ShouldBe(25_000);
        jan.NetCents.ShouldBe(445_000);
        jan.TotalCostCents.ShouldBe(600_000 + 45_900 + 4_500);
        totals.YearTotal.Month.ShouldBe("2031");
        totals.YearTotal.PayRuns.ShouldBe(3);
        totals.YearTotal.GrossCents.ShouldBe(1_100_000);

        var empty = PayrollTotalsCalc.For(runs, 2029);
        empty.Months.ShouldBeEmpty();
        empty.YearTotal.PayRuns.ShouldBe(0);
        empty.YearTotal.GrossCents.ShouldBe(0);
    }
}

public sealed class PayrollCsvTests
{
    /// <summary>A made-up export layout, with columns Coin-Op must never read.</summary>
    internal static readonly PayrollCsvMapping SampleMapping = new("Check Date", "Period Begin", "Period End", "Worker", "Gross",
        "EE Taxes", "ER Taxes", "Service Fee", "Deductions", "Net", "M/d/yyyy", true, 0, ",");

    internal const string SampleHeader = "Check Date,Worker,SSN,Period Begin,Period End,Gross,EE Taxes,ER Taxes,Service Fee,Deductions,Net,Bank Account,Routing Number,Home Address";

    [Fact]
    public void Reads_the_mapped_columns_and_only_those()
    {
        var csv = SampleHeader + "\n" +
                  "1/15/2031,Owner,900-12-3456,1/1/2031,1/15/2031,\"$5,000.00\",-1100.00,382.50,45.00,(250.00),\"3,650.00\",000123456789,011000015,\"1 Sample St, Sample City\"\n" +
                  "\n" +
                  "1/31/2031,Sample Employee,900-65-4321,1/16/2031,1/31/2031,1000,200,76.50,,,800,000987654321,011000015,2 Sample St\n";

        var parsed = PayrollCsv.Parse(csv, SampleMapping);

        parsed.Problems.ShouldBeEmpty();
        parsed.Rows.Count.ShouldBe(2);
        parsed.Rows[0].Line.ShouldBe(2);
        parsed.Rows[0].Run.ShouldBe(new PayRunDetails(new DateOnly(2031, 1, 15), new DateOnly(2031, 1, 1), new DateOnly(2031, 1, 15), "Owner",
            500_000, 110_000, 38_250, 4_500, 25_000, 365_000));
        // Blank optional figures are 0.
        parsed.Rows[1].Run.FeesCents.ShouldBe(0);
        parsed.Rows[1].Run.OtherDeductionsCents.ShouldBe(0);
        parsed.Rows[1].Line.ShouldBe(4);

        // The columns the mapping does not name are shown as ignored, by header name only.
        parsed.Columns.Select(c => (c.Header, c.MappedTo)).ShouldBe([
            ("Check Date", "payDate"), ("Worker", "employeeLabel"), ("SSN", null), ("Period Begin", "periodStart"), ("Period End", "periodEnd"),
            ("Gross", "grossCents"), ("EE Taxes", "employeeTaxesCents"), ("ER Taxes", "employerTaxesCents"), ("Service Fee", "feesCents"),
            ("Deductions", "otherDeductionsCents"), ("Net", "netCents"), ("Bank Account", null), ("Routing Number", null), ("Home Address", null),
        ]);

        // Nothing read from the file holds a value of an unmapped column.
        var everything = string.Join("|", parsed.Rows.Select(r => r.Run.ToString()))
                         + string.Join("|", parsed.Problems.Select(p => p.Message)) + string.Join("|", parsed.Columns.Select(c => c.ToString()));
        foreach (var secret in new[] { "900-12-3456", "900-65-4321", "000123456789", "011000015", "Sample St" })
            everything.ShouldNotContain(secret);
    }

    [Fact]
    public void Reads_column_numbers_without_a_header_and_other_separators()
    {
        var mapping = new PayrollCsvMapping("1", "2", "3", "4", "5", null, null, null, null, "6", "yyyy-MM-dd", false, 1, ";");
        var parsed = PayrollCsv.Parse("Sample payroll export\n2031-02-15;2031-02-01;2031-02-15;Owner;2000,00x;1500\n2031-02-28;2031-02-16;2031-02-28;Owner;2000;1500\n", mapping);

        parsed.Rows.Count.ShouldBe(1);
        parsed.Rows[0].Run.GrossCents.ShouldBe(200_000);
        parsed.Rows[0].Run.EmployeeTaxesCents.ShouldBe(0);
        parsed.Problems.Single().ShouldBe(new PayrollRowProblem(2, "Line 2: the gross pay is not an amount."));
        parsed.Columns.ShouldBeEmpty();
    }

    [Fact]
    public void A_bad_row_is_a_problem_that_never_quotes_the_row()
    {
        var csv = SampleHeader + "\n" +
                  "2031-01-15,Owner,900-12-3456,1/1/2031,1/15/2031,5000,0,0,0,0,5000,000123456789,011000015,x\n" + // date in another format
                  "1/15/2031,900-12-3456,900-12-3456,1/1/2031,1/15/2031,5000,0,0,0,0,5000,000123456789,011000015,x\n" + // an SSN as the employee
                  "1/15/2031,Owner,900-12-3456,1/1/2031,1/15/2031,-5000,0,0,0,0,5000,000123456789,011000015,x\n" + // negative gross
                  "1/15/2031,Owner,900-12-3456,1/1/2031,1/15/2031,,0,0,0,0,5000,000123456789,011000015,x\n" + // no gross
                  "1/15/2031,Owner,900-12-3456,1/20/2031,1/15/2031,5000,0,0,0,0,5000,000123456789,011000015,x\n"; // period ends before it starts

        var parsed = PayrollCsv.Parse(csv, SampleMapping);

        parsed.Rows.ShouldBeEmpty();
        parsed.Problems.Select(p => p.Line).ShouldBe([2, 3, 4, 5, 6]);
        parsed.Problems[0].Message.ShouldBe("Line 2: the pay date does not match M/d/yyyy.");
        parsed.Problems[1].Message.ShouldBe("Line 3: Use a name or a label such as Owner. An ID or account number is never kept.");
        parsed.Problems[2].Message.ShouldBe("Line 4: the gross pay is negative. Enter a reversal by hand.");
        parsed.Problems[3].Message.ShouldBe("Line 5: the gross pay is missing.");
        parsed.Problems[4].Message.ShouldBe("Line 6: The period ends before it starts.");
        parsed.Problems.ShouldAllBe(p => !p.Message.Contains("900-12-3456") && !p.Message.Contains("000123456789"));
    }

    [Fact]
    public void A_mapped_column_missing_from_the_header_stops_the_file()
    {
        var parsed = PayrollCsv.Parse("Check Date,Worker\n1/15/2031,Owner\n", SampleMapping);

        parsed.Rows.ShouldBeEmpty();
        parsed.Problems.ShouldContain(new PayrollRowProblem(0, "The gross pay column \"Gross\" is not in the header row."));
        parsed.Columns.Select(c => c.MappedTo).ShouldBe(["payDate", "employeeLabel"]);
    }

    [Fact]
    public void A_header_that_looks_like_a_number_is_never_shown()
    {
        // "First row is a header" on a file without one: the first data row becomes the header.
        var mapping = SampleMapping with { PayDateColumn = "1", PeriodStartColumn = "4", PeriodEndColumn = "5", EmployeeColumn = "2",
            GrossColumn = "6", EmployeeTaxesColumn = null, EmployerTaxesColumn = null, FeesColumn = null, OtherDeductionsColumn = null, NetColumn = "7" };
        var parsed = PayrollCsv.Parse("1/15/2031,Owner,900-12-3456,1/1/2031,1/15/2031,5000,5000\n", mapping);

        parsed.Columns[2].Header.ShouldBe("");
        parsed.Columns[2].MappedTo.ShouldBeNull();
        parsed.Columns.ShouldAllBe(c => !c.Header.Contains("900-12-3456"));
    }

    [Fact]
    public void Validates_the_mapping()
    {
        PayrollCsv.Validate(null).Keys.ShouldBe(["mapping"]);
        PayrollCsv.Validate(PayrollCsvMapping.Default).ShouldBeEmpty();
        PayrollCsv.Validate(SampleMapping with { GrossColumn = " ", NetColumn = "" }).Keys
            .ShouldBe(["mapping.grossColumn", "mapping.netColumn"], ignoreOrder: true);
        PayrollCsv.Validate(SampleMapping with { DateFormat = "yyyy" }).Keys.ShouldBe(["mapping.dateFormat"]);
        PayrollCsv.Validate(SampleMapping with { SkipRows = 51 }).Keys.ShouldBe(["mapping.skipRows"]);
        PayrollCsv.Validate(SampleMapping with { Delimiter = "x" }).Keys.ShouldBe(["mapping.delimiter"]);
        PayrollCsv.Validate(SampleMapping with { FeesColumn = new string('x', 101) }).Keys.ShouldBe(["mapping"]);

        var clean = PayrollCsv.Clean(SampleMapping with { GrossColumn = " Gross ", FeesColumn = "  ", Delimiter = null });
        clean.GrossColumn.ShouldBe("Gross");
        clean.FeesColumn.ShouldBeNull();
        clean.Delimiter.ShouldBe(",");
    }

    [Theory]
    [InlineData("1,234.56", 123_456L)]
    [InlineData("$12.00", 1_200L)]
    [InlineData("(4.10)", -410L)]
    [InlineData("4.10-", -410L)]
    [InlineData("0.005", null)]
    [InlineData("abc", null)]
    public void Reads_amounts_as_cents(string text, long? cents) => PayrollCsv.ParseCents(text).ShouldBe(cents);
}
