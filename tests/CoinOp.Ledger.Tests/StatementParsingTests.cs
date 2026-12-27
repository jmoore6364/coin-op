using CoinOp.Ledger.Statements;

namespace CoinOp.Ledger.Tests;

// Statement import (#11): made-up sample files only.
public sealed class CsvStatementImporterTests
{
    private static readonly CsvMapping Signed = CsvPresets.All.Single(p => p.Id == "signed-amount").Mapping;
    private static readonly CsvMapping DebitCredit = CsvPresets.All.Single(p => p.Id == "debit-credit").Mapping;

    private static StatementParse Parse(string csv, CsvMapping mapping) => new CsvStatementImporter().Parse(csv, mapping);

    [Fact]
    public void Reads_a_signed_amount_file_into_cents()
    {
        const string csv = """
            Date,Description,Amount
            12/01/2026,Coffee Shop,-4.50
            12/02/2026,"Payroll, Acme LLC","1,250.00"
            12/03/2026,Refund,$12
            """;

        var result = Parse(csv, Signed);

        result.Problems.ShouldBeEmpty();
        result.Rows.Select(r => (r.PostedOn, r.Description, r.AmountCents)).ShouldBe([
            (new DateOnly(2026, 12, 1), "Coffee Shop", -450L),
            (new DateOnly(2026, 12, 2), "Payroll, Acme LLC", 125_000L),
            (new DateOnly(2026, 12, 3), "Refund", 1_200L),
        ]);
    }

    [Fact]
    public void Flips_card_charges_that_are_shown_as_positive()
    {
        var mapping = Signed with { ChargesArePositive = true };

        var result = Parse("Date,Description,Amount\n12/05/2026,Grocery,23.10\n12/06/2026,Payment thank you,-100.00\n", mapping);

        result.Rows.Select(r => r.AmountCents).ShouldBe([-2_310L, 10_000L]);
    }

    [Fact]
    public void Reads_separate_debit_and_credit_columns()
    {
        const string csv = """
            Date,Description,Debit,Credit
            12/01/2026,Rent,1500.00,
            12/02/2026,Deposit,,200.00
            12/03/2026,Fee,-3.00,
            """;

        var result = Parse(csv, DebitCredit);

        result.Problems.ShouldBeEmpty();
        result.Rows.Select(r => r.AmountCents).ShouldBe([-150_000L, 20_000L, -300L]);
    }

    [Fact]
    public void Skips_lines_before_the_header_and_matches_columns_in_any_case()
    {
        const string csv = """
            Sample Bank export
            Account ending 1234

            posted;memo;value
            2026-12-01;Book store;-19.99
            """;
        var mapping = new CsvMapping("POSTED", "yyyy-MM-dd", "Memo", CsvAmountStyle.SignedAmount, "Value", null, null, false, 2, true, ";");

        var result = Parse(csv, mapping);

        result.Problems.ShouldBeEmpty();
        result.Rows.ShouldHaveSingleItem().AmountCents.ShouldBe(-1_999L);
    }

    [Fact]
    public void Reads_columns_by_number_when_there_is_no_header()
    {
        var mapping = new CsvMapping("2", "M/d/yyyy", "1", CsvAmountStyle.SignedAmount, "3", null, null, false, 0, false, "tab");

        var result = Parse("Gas\t1/9/2026\t-30.00\n", mapping);

        result.Rows.ShouldHaveSingleItem().ShouldSatisfyAllConditions(
            r => r.Description.ShouldBe("Gas"),
            r => r.PostedOn.ShouldBe(new DateOnly(2026, 1, 9)),
            r => r.AmountCents.ShouldBe(-3_000L));
    }

    [Fact]
    public void Reports_unreadable_rows_by_line_without_echoing_them()
    {
        const string csv = "Date,Description,Amount\n12/01/2026,Ok,-1.00\nTotal,4111111111111111,abc\n12/02/2026,Bad amount,1.234\n";

        var result = Parse(csv, Signed);

        result.Rows.Count.ShouldBe(1);
        result.Problems.Select(p => p.Line).ShouldBe([3, 4]);
        result.Problems.ShouldAllBe(p => !p.Message.Contains("4111"));
    }

    [Fact]
    public void Reports_a_column_that_is_not_in_the_header()
    {
        var result = Parse("When,What,How much\n", Signed);

        result.Rows.ShouldBeEmpty();
        result.Problems.ShouldContain(p => p.Message.Contains("\"Date\""));
    }

    [Fact]
    public void Keeps_quoted_line_breaks_and_doubled_quotes_in_one_field()
    {
        var records = CsvStatementImporter.ReadRecords("a,\"b \"\"x\"\"\nc\",d\r\ne,f,g", ',').ToList();

        records.Count.ShouldBe(2);
        records[0].Fields.ShouldBe(["a", "b \"x\"\nc", "d"]);
        records[1].Line.ShouldBe(3);
    }

    [Fact]
    public void Validates_a_mapping()
    {
        CsvStatementImporter.Validate(Signed).ShouldBeEmpty();
        CsvStatementImporter.Validate(null).Keys.ShouldContain("csv");
        CsvStatementImporter.Validate(Signed with { DateFormat = "" }).Keys.ShouldContain("csv.dateFormat");
        CsvStatementImporter.Validate(Signed with { AmountColumn = null }).Keys.ShouldContain("csv.amountColumn");
        CsvStatementImporter.Validate(DebitCredit with { CreditColumn = " " }).Keys.ShouldContain("csv.debitColumn");
        CsvStatementImporter.Validate(Signed with { Delimiter = "x" }).Keys.ShouldContain("csv.delimiter");
        CsvStatementImporter.Validate(Signed with { SkipRows = -1 }).Keys.ShouldContain("csv.skipRows");
    }

    [Fact]
    public void Presets_are_named_by_shape_only()
    {
        CsvPresets.All.Select(p => p.Name).ShouldBe(["Signed amount", "Signed amount, charges positive", "Debit and credit columns"]);
        CsvPresets.All.ShouldAllBe(p => CsvStatementImporter.Validate(p.Mapping).Count == 0);
    }
}

public sealed class OfxStatementImporterTests
{
    private const string Sgml = """
        OFXHEADER:100
        DATA:OFXSGML
        VERSION:102

        <OFX>
        <BANKMSGSRSV1><STMTTRNRS><STMTRS>
        <BANKACCTFROM><BANKID>000000000<ACCTID>99990000123456</BANKACCTFROM>
        <BANKTRANLIST>
        <STMTTRN>
        <TRNTYPE>DEBIT
        <DTPOSTED>20261203120000[-7:MST]
        <TRNAMT>-42.17
        <FITID>SAMPLE-0001
        <NAME>Hardware Store
        <MEMO>POS PURCHASE
        </STMTTRN>
        <STMTTRN>
        <TRNTYPE>CREDIT
        <DTPOSTED>20261204
        <TRNAMT>500.00
        <FITID>SAMPLE-0002
        <NAME>Transfer &amp; deposit
        </STMTTRN>
        </BANKTRANLIST>
        </STMTRS></STMTTRNRS></BANKMSGSRSV1>
        </OFX>
        """;

    [Fact]
    public void Reads_sgml_transactions_with_their_ids()
    {
        var result = new OfxStatementImporter().Parse(Sgml, null);

        result.Problems.ShouldBeEmpty();
        result.Rows.Select(r => (r.PostedOn, r.Description, r.AmountCents, r.ExternalId)).ShouldBe([
            (new DateOnly(2026, 12, 3), "Hardware Store - POS PURCHASE", -4_217L, "SAMPLE-0001"),
            (new DateOnly(2026, 12, 4), "Transfer & deposit", 50_000L, "SAMPLE-0002"),
        ]);
    }

    [Fact]
    public void Reads_xml_ofx()
    {
        const string xml = """
            <?xml version="1.0" encoding="UTF-8"?>
            <?OFX OFXHEADER="200" VERSION="220"?>
            <OFX><CREDITCARDMSGSRSV1><CCSTMTTRNRS><CCSTMTRS><BANKTRANLIST>
            <STMTTRN><TRNTYPE>DEBIT</TRNTYPE><DTPOSTED>20261110</DTPOSTED><TRNAMT>-9.99</TRNAMT><FITID>X1</FITID><MEMO>Streaming</MEMO></STMTTRN>
            </BANKTRANLIST></CCSTMTRS></CCSTMTTRNRS></CREDITCARDMSGSRSV1></OFX>
            """;

        var row = new OfxStatementImporter().Parse(xml, null).Rows.ShouldHaveSingleItem();

        row.Description.ShouldBe("Streaming");
        row.AmountCents.ShouldBe(-999L);
        row.ExternalId.ShouldBe("X1");
    }

    [Fact]
    public void Is_detected_by_extension_or_content()
    {
        StatementImporters.Detect("statement.QFX", "").Format.ShouldBe(StatementFormat.Ofx);
        StatementImporters.Detect(null, Sgml).Format.ShouldBe(StatementFormat.Ofx);
        StatementImporters.Detect("export.csv", "Date,Amount").Format.ShouldBe(StatementFormat.Csv);
        StatementImporters.Detect(null, "Date,Amount").Format.ShouldBe(StatementFormat.Csv);
    }

    [Fact]
    public void Reports_a_file_with_no_transactions()
    {
        new OfxStatementImporter().Parse("<OFX></OFX>", null).Problems.ShouldHaveSingleItem();
    }
}

public sealed class StatementRowsTests
{
    private static readonly Guid Account = Guid.Parse("11111111-2222-3333-4444-555555555555");

    [Theory]
    [InlineData("CARD 4111 1111 1111 1234 PURCHASE", "CARD ••••1234 PURCHASE")]
    [InlineData("REF 123456789", "REF ••••6789")]
    [InlineData("ACCT 9999-0000-1234", "ACCT ••••1234")]
    [InlineData("STORE #1234", "STORE #1234")]
    [InlineData("CARD 4111.1111.1111.1234", "CARD ••••1234")]
    [InlineData("CARD 4111/1111/1111/1234", "CARD ••••1234")]
    [InlineData("PAID 2026-12-25 CARD 4111 1111 1111 1234", "PAID 2026-12-25 CARD ••••1234")]
    [InlineData("DUE 12-25-2026 AND 12/25/2026", "DUE 12-25-2026 AND 12/25/2026")]
    [InlineData("TOTAL 1234.56", "TOTAL 1234.56")]
    [InlineData("  Two   spaces ", "Two spaces")]
    public void Masks_digit_runs_longer_than_four(string raw, string masked)
    {
        StatementRows.Mask(raw).ShouldBe(masked);
    }

    [Theory]
    [InlineData("12.34", 1234L)]
    [InlineData("-12.34", -1234L)]
    [InlineData("$1,234.5", 123450L)]
    [InlineData("(4.10)", -410L)]
    [InlineData("4.10-", -410L)]
    [InlineData("+7", 700L)]
    public void Parses_amounts_into_cents(string text, long cents)
    {
        StatementRows.ParseCents(text).ShouldBe(cents);
    }

    [Theory]
    [InlineData("")]
    [InlineData("abc")]
    [InlineData("1.234")]
    [InlineData("1e5")]
    public void Refuses_what_is_not_an_amount(string text)
    {
        StatementRows.ParseCents(text).ShouldBeNull();
    }

    [Fact]
    public void Identical_rows_in_one_file_get_different_hashes_but_the_same_file_gets_the_same_hashes()
    {
        var day = new DateOnly(2026, 12, 1);
        ParsedRow[] rows = [new(2, day, "Parking", -200, null), new(3, day, "Parking", -200, null), new(4, day, "Lunch", -1200, null)];

        var first = StatementRows.Prepare(Account, rows);
        var again = StatementRows.Prepare(Account, rows);

        first.Select(r => r.Hash).Distinct().Count().ShouldBe(3);
        again.Select(r => r.Hash).ShouldBe(first.Select(r => r.Hash));
        // An overlapping file that starts later still lines up with the rows it shares.
        StatementRows.Prepare(Account, rows[2..]).Single().Hash.ShouldBe(first[2].Hash);
    }

    [Fact]
    public void Uses_the_bank_transaction_id_when_there_is_one()
    {
        var day = new DateOnly(2026, 12, 1);
        var a = StatementRows.Prepare(Account, [new ParsedRow(1, day, "Shop", -100, "FIT-1")]).Single();
        // Same id, description reworded by the bank on a later download: still the same row.
        var b = StatementRows.Prepare(Account, [new ParsedRow(1, day, "SHOP INC", -100, "FIT-1")]).Single();

        b.IdHash.ShouldNotBeNull();
        b.IdHash.ShouldBe(a.IdHash);
        b.IsKnown(new HashSet<string> { a.Hash, a.IdHash! }).ShouldBeTrue();
    }

    [Fact]
    public void The_same_row_from_csv_or_ofx_gets_the_same_hash()
    {
        var day = new DateOnly(2026, 12, 1);
        var fromCsv = StatementRows.Prepare(Account, [new ParsedRow(2, day, "Sample  Diner", -1500, null), new ParsedRow(3, day, "Sample Diner", -1500, null)]);
        var fromOfx = StatementRows.Prepare(Account, [new ParsedRow(1, day, "SAMPLE DINER", -1500, "FIT-9"), new ParsedRow(2, day, "Sample Diner", -1500, "FIT-10")]);

        fromOfx.Select(r => r.Hash).ShouldBe(fromCsv.Select(r => r.Hash));
        // Another account never shares them.
        StatementRows.Prepare(Guid.NewGuid(), [new ParsedRow(2, day, "Sample Diner", -1500, null)]).Single().Hash.ShouldNotBe(fromCsv[0].Hash);
    }

    [Fact]
    public void Masks_before_hashing_and_never_keeps_the_full_number()
    {
        var row = StatementRows.Prepare(Account, [new ParsedRow(1, new DateOnly(2026, 12, 1), "XFER TO 99990000123456", -100, null)]).Single();

        row.Description.ShouldBe("XFER TO ••••3456");
        row.Period.ShouldBe("2026-12");
    }

    [Fact]
    public void Account_period_stream_ids_are_deterministic_per_account_and_month()
    {
        var id = AccountPeriod.StreamId(Account, "2026-12");

        AccountPeriod.StreamId(Account, "2026-12").ShouldBe(id);
        AccountPeriod.StreamId(Account, "2026-11").ShouldNotBe(id);
        AccountPeriod.StreamId(Guid.NewGuid(), "2026-12").ShouldNotBe(id);
    }
}
