using CoinOp.Contracts.Ledger;
using CoinOp.Ledger.Statements;

namespace CoinOp.Ledger.Tests;

// PDF-only statements (#21): checking uploads, the worker's rows and the owner's approved rows. Made-up data only.
public sealed class PdfStatementsTests
{
    private static readonly DateOnly Today = new(2026, 12, 25);
    private static readonly Guid Account = Guid.Parse("7d0c3a8e-1f6b-4c2a-9e55-3b1d2f4a6c01");

    [Fact]
    public void Only_bytes_that_start_like_a_pdf_are_a_pdf()
    {
        PdfStatements.IsPdf("%PDF-1.7\n"u8).ShouldBeTrue();
        PdfStatements.IsPdf("Date,Description,Amount"u8).ShouldBeFalse();
        PdfStatements.IsPdf([]).ShouldBeFalse();
    }

    [Theory]
    [InlineData("Statement_1234567890.pdf", "Statement_••••7890.pdf")]
    [InlineData("Statement 2026-11-30 4111-1111-1111-1234.pdf", "Statement 2026-11-30 ••••1234.pdf")]
    [InlineData(@"C:\Users\x\Downloads\Nov.pdf", "Nov.pdf")]
    [InlineData("  ", "statement.pdf")]
    [InlineData(null, "statement.pdf")]
    public void File_names_lose_folders_and_long_numbers(string? name, string expected)
    {
        PdfStatements.CleanName(name).ShouldBe(expected);
    }

    [Fact]
    public void Read_rows_are_masked_again_and_impossible_ones_dropped()
    {
        var (rows, dropped) = PdfStatements.FromRead(
        [
            new(new DateOnly(2026, 11, 3), "Card 4111111111111111", -100),
            new(new DateOnly(1999, 1, 1), "Too old", -100),
            new(new DateOnly(2027, 1, 1), "Future", -100),
            new(new DateOnly(2026, 11, 4), "Huge", PdfStatements.MaxAmountCents + 1),
            new(new DateOnly(2026, 11, 5), "  ", 200),
        ], Today);

        rows.ShouldBe([new PdfStatementRow(new DateOnly(2026, 11, 3), "Card ••••1111", -100), new PdfStatementRow(new DateOnly(2026, 11, 5), "(no description)", 200)]);
        dropped.ShouldBe(3);
    }

    [Fact]
    public void Notes_are_masked_and_cut()
    {
        // The same rule and the same folded style as the rows and the file name.
        PdfStatements.CleanNote("Account 1234567890 page 2\nfaint").ShouldBe("Account ••••7890 page 2 faint");
        PdfStatements.CleanNote("Card 4111.1111.1111.1234, read 2026-12-25").ShouldBe("Card ••••1234, read 2026-12-25");
        PdfStatements.CleanNote(" ").ShouldBeNull();
        PdfStatements.CleanNote(new string('a', 400))!.Length.ShouldBe(PdfStatements.MaxNoteLength);
    }

    [Fact]
    public void Approved_rows_must_each_be_complete()
    {
        var errors = PdfStatements.Check(new ApprovePdfStatementRequest(
        [
            new(new DateOnly(2026, 11, 3), "Fine", -100),
            new(null, "", null),
            new(new DateOnly(2027, 1, 1), "Future", 0),
            new(new DateOnly(1999, 1, 1), new string('x', 201), 1),
        ]), Today);

        errors.Keys.ShouldBe(["rows[1]", "rows[2]", "rows[3]"]);
        errors["rows[1]"].ShouldBe(["Row 2: Enter the date. Enter the description. Enter the amount."]);
        errors["rows[2]"].ShouldBe(["Row 3: The date is in the future. The amount cannot be zero."]);
        errors["rows[3]"].ShouldBe(["Row 4: The date is too far back. Keep the description to 200 characters."]);
    }

    [Fact]
    public void At_least_one_row_is_approved()
    {
        PdfStatements.Check(new ApprovePdfStatementRequest([]), Today)["rows"].ShouldBe(["Pick at least one row to import."]);
    }

    [Fact]
    public void Approved_rows_hash_like_the_same_rows_from_a_csv()
    {
        var approved = PdfStatements.Prepare(Account, [new ReviewedRow(new DateOnly(2026, 11, 3), " Coffee Shop ", -450)]);
        var csv = StatementRows.Prepare(Account, [new ParsedRow(2, new DateOnly(2026, 11, 3), "Coffee Shop", -450, null)]);

        approved.Single().Hash.ShouldBe(csv.Single().Hash);
        approved.Single().Description.ShouldBe("Coffee Shop");
    }

    [Fact]
    public void Two_identical_rows_on_one_statement_both_count()
    {
        var rows = PdfStatements.Prepare(Account,
            [new PdfStatementRow(new DateOnly(2026, 11, 3), "Coffee Shop", -450), new PdfStatementRow(new DateOnly(2026, 11, 3), "Coffee Shop", -450)]);

        rows.Select(r => r.Hash).Distinct().Count().ShouldBe(2);
    }
}
