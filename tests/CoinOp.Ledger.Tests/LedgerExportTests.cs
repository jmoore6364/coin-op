using CoinOp.Ledger.Export;
using CoinOp.Ledger.Transactions;
using CoinOp.Ledger.Transfers;

namespace CoinOp.Ledger.Tests;

public sealed class LedgerExportTests
{
    private static readonly Guid Business = Guid.Parse("0b9f6a52-3c1d-4b8e-9a51-0c0f1e7d2a01");
    private static readonly Guid Personal = Guid.Parse("0b9f6a52-3c1d-4b8e-9a51-0c0f1e7d2a02");
    private static readonly Guid OtherBusiness = Guid.Parse("0b9f6a52-3c1d-4b8e-9a51-0c0f1e7d2a09");

    private static readonly Account Card = new() { Id = Guid.NewGuid(), EntityId = Business, Name = "Sample Card", Last4 = "4242" };
    private static readonly Account Checking = new() { Id = Guid.NewGuid(), EntityId = Personal, Name = "Everyday", Last4 = "1111" };
    private static readonly Dictionary<Guid, Account> Accounts = new() { [Card.Id] = Card, [Checking.Id] = Checking };

    private static readonly DateOnly March1 = new(2026, 3, 1);
    private static readonly DateOnly March31 = new(2026, 3, 31);

    private static LedgerTransaction Tx(Guid entity, Account account, DateOnly on, string description, long cents, params CategoryLine[] lines) => new()
    {
        Id = Guid.NewGuid(),
        EntityId = entity,
        HomeEntityId = account.EntityId,
        AccountId = account.Id,
        Period = on.ToString("yyyy-MM"),
        PostedOn = on,
        Description = description,
        AmountCents = cents,
        Lines = [.. lines],
    };

    private static Transfer Transfer(TransferKind kind, DateOnly on, long cents, Guid? business = null, string? memo = null, Guid? source = null, decimal? miles = null) => new()
    {
        Id = Guid.NewGuid(),
        Kind = kind,
        BusinessEntityId = business ?? Business,
        PersonalEntityId = Personal,
        On = on,
        AmountCents = cents,
        Memo = memo,
        SourceTransactionId = source,
        Miles = miles,
        CentsPerMile = miles is null ? null : 70,
    };

    [Fact]
    public void A_split_transaction_gives_one_row_per_line_and_an_uncategorized_one_gives_one_row()
    {
        var split = Tx(Business, Card, new(2026, 3, 5), "Sample Office Supply", -10000, new("Office", -7500), new("Software", -2500));
        var plain = Tx(Business, Card, new(2026, 3, 2), "Sample Diner", -4510);

        var rows = LedgerExport.Rows(Business, March1, March31, [split, plain], Accounts, []);

        rows.Count.ShouldBe(3);
        rows[0].ShouldBe(new ExportRow(new(2026, 3, 2), "Sample Card x4242", "Sample Diner", "", -4510, false, ""));
        rows.Skip(1).Select(r => (r.Category, r.AmountCents)).ShouldBe([("Office", -7500L), ("Software", -2500L)]);
        rows.Skip(1).Sum(r => r.AmountCents).ShouldBe(-10000);
    }

    [Fact]
    public void Only_the_exported_entitys_rows_in_the_period_are_kept()
    {
        var mine = Tx(Business, Card, new(2026, 3, 9), "Sample Client payment", 250000);
        var movedAway = Tx(Personal, Card, new(2026, 3, 10), "Sample Grocer", -4000); // a personal charge on the business card
        var otherMonth = Tx(Business, Card, new(2026, 4, 1), "Sample Hosting", -3000);
        var otherBusiness = Transfer(TransferKind.OwnerContribution, new(2026, 3, 3), 1000, business: OtherBusiness);

        var rows = LedgerExport.Rows(Business, March1, March31, [mine, movedAway, otherMonth], Accounts, [otherBusiness]);

        rows.ShouldHaveSingleItem().Description.ShouldBe("Sample Client payment");
        LedgerExport.Rows(Personal, March1, March31, [mine, movedAway, otherMonth], Accounts, [])
            .ShouldHaveSingleItem().Description.ShouldBe("Sample Grocer");
    }

    [Fact]
    public void A_transfer_gives_each_entity_only_its_own_side()
    {
        var contribution = Transfer(TransferKind.OwnerContribution, new(2026, 3, 15), 500000, memo: "Startup money");

        var business = LedgerExport.Rows(Business, March1, March31, [], Accounts, [contribution]).ShouldHaveSingleItem();
        var personal = LedgerExport.Rows(Personal, March1, March31, [], Accounts, [contribution]).ShouldHaveSingleItem();

        business.ShouldBe(new ExportRow(new(2026, 3, 15), "", "Startup money", "Owner contribution", 500000, null, "Owner contribution"));
        personal.AmountCents.ShouldBe(-500000);
    }

    [Fact]
    public void A_business_charge_on_a_personal_card_is_marked_as_a_reimbursement()
    {
        var charge = Tx(Personal, Checking, new(2026, 3, 4), "Sample Office Supply", -8999);
        var owed = Transfer(TransferKind.Reimbursement, charge.PostedOn, 8999, source: charge.Id);

        var personal = LedgerExport.Rows(Personal, March1, March31, [charge], Accounts, [owed]);

        personal.Count.ShouldBe(2);
        personal.ShouldContain(r => r.Account == "Everyday x1111" && r.AmountCents == -8999 && r.TransferType == "Reimbursement");
        personal.ShouldContain(r => r.Account == "" && r.AmountCents == 8999 && r.TransferType == "Reimbursement");
        LedgerExport.Rows(Business, March1, March31, [charge], Accounts, [owed]).ShouldHaveSingleItem().AmountCents.ShouldBe(-8999);
    }

    [Fact]
    public void Mileage_says_how_many_miles_at_what_rate()
    {
        var trip = Transfer(TransferKind.Mileage, new(2026, 3, 20), 8680, miles: 124m, memo: "Client visit");

        LedgerExport.Rows(Business, March1, March31, [], Accounts, [trip]).ShouldHaveSingleItem()
            .Description.ShouldBe("Client visit (124 miles at 70 cents a mile)");
    }

    [Fact]
    public void A_matched_receipt_shows_yes()
    {
        var t = Tx(Business, Card, new(2026, 3, 2), "Sample Diner", -4510);
        t.ReceiptId = Guid.NewGuid();

        var csv = LedgerExport.Csv(LedgerExport.Rows(Business, March1, March31, [t], Accounts, []));

        csv.ShouldBe(
            "Date,Account,Description,Category,Amount,Receipt matched,Transfer type\r\n" +
            "2026-03-02,Sample Card x4242,Sample Diner,,-45.10,yes,\r\n");
    }

    [Fact]
    public void Long_digit_runs_in_a_description_are_masked()
    {
        var t = Tx(Business, Card, new(2026, 3, 2), "Payment to card 4111 1111 1111 1234", -100);

        LedgerExport.Rows(Business, March1, March31, [t], Accounts, []).ShouldHaveSingleItem()
            .Description.ShouldBe("Payment to card •••• •••• •••• 1234");
    }

    [Theory]
    [InlineData(0, "0.00")]
    [InlineData(5, "0.05")]
    [InlineData(-4510, "-45.10")]
    [InlineData(123456789, "1234567.89")]
    public void Amounts_are_dollars_with_two_decimals(long cents, string dollars) =>
        LedgerExport.Dollars(cents).ShouldBe(dollars);

    [Fact]
    public void Commas_quotes_and_formulas_are_written_safely()
    {
        var rows = new[] { new ExportRow(new(2026, 3, 1), "Card x1234", "=HYPERLINK(\"x\"), \"quoted\"", "-Fees", -100, false, "") };

        var line = LedgerExport.Csv(rows).Split("\r\n")[1];

        line.ShouldBe("2026-03-01,Card x1234,\"'=HYPERLINK(\"\"x\"\"), \"\"quoted\"\"\",'-Fees,-1.00,no,");
    }

    [Fact]
    public void The_file_starts_with_a_byte_order_mark()
    {
        var bytes = LedgerExport.CsvBytes([]);

        bytes.Take(3).ShouldBe(new byte[] { 0xEF, 0xBB, 0xBF });
    }

    [Theory]
    [InlineData("Acme LLC", "2026-03-01", "2026-03-31", "Acme-LLC-2026-03.csv")]
    [InlineData("Personal", "2026-01-01", "2026-12-31", "Personal-2026-01-01-to-2026-12-31.csv")]
    [InlineData("  ", "2026-02-01", "2026-02-28", "ledger-2026-02.csv")]
    public void The_file_is_named_for_the_entity_and_the_period(string entity, string from, string to, string name) =>
        LedgerExport.FileName(entity, DateOnly.Parse(from), DateOnly.Parse(to)).ShouldBe(name);

    [Fact]
    public void A_period_touches_each_month_it_overlaps()
    {
        LedgerExport.Months(new(2025, 11, 15), new(2026, 2, 1)).ShouldBe(["2025-11", "2025-12", "2026-01", "2026-02"]);
        LedgerExport.MonthRange("2028-02").ShouldBe((new DateOnly(2028, 2, 1), new DateOnly(2028, 2, 29)));
    }

    [Theory]
    [InlineData("2026-03", null, null, true)]
    [InlineData("2026-13", null, null, false)]
    [InlineData("2026-03", "2026-03-01", null, false)]
    [InlineData(null, "2026-01-01", "2026-12-31", true)]
    [InlineData(null, "2026-01-01", null, false)]
    [InlineData(null, "2026-02-01", "2026-01-31", false)]
    [InlineData(null, "2020-01-01", "2026-12-31", false)]
    [InlineData(null, null, null, false)]
    public void The_period_is_a_month_or_a_range_of_two_years_at_most(string? month, string? from, string? to, bool ok)
    {
        var period = LedgerModule.ExportPeriod(month, from is null ? null : DateOnly.Parse(from), to is null ? null : DateOnly.Parse(to));

        (period is not null).ShouldBe(ok);
    }
}
