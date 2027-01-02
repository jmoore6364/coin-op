using CoinOp.Contracts.Documents;
using CoinOp.Contracts.Intake;
using CoinOp.Intake.Worker.Documents;

namespace CoinOp.Intake.Worker.Tests;

// #49: SSNs, tax IDs, account, routing and card numbers and ID numbers keep at most their last four digits, however they
// are written; ordinary numbers (amounts, dates, invoice numbers, short numbers) are not spoiled. Made-up numbers only:
// the SSNs start with 000 or 9xx, which are never issued, and the card numbers are well-known test numbers.
public sealed class SensitiveNumbersTests
{
    private static readonly DateTimeOffset Now = new(2027, 1, 2, 12, 0, 0, TimeSpan.Zero);

    /// <summary>A made-up number of each kind, with its digits only.</summary>
    private static readonly (string Kind, string Digits, int[] Groups)[] Numbers =
    [
        ("SSN", "000456789", [3, 2, 4]),
        ("SSN", "900123456", [3, 2, 4]),
        ("EIN", "001234567", [2, 7]),
        ("routing", "011000015", [9]),
        ("card", "4111111111111111", [4, 4, 4, 4]),
        ("card", "4242424242424242", [4, 4, 4, 4]),
        ("card", "378282246310005", [4, 6, 5]),
        ("account", "0001234567", [10]),
        ("account", "00012345678901", [4, 4, 6]),
        ("account", "00001234567890123", [17]),
        ("license", "00012345", [4, 4]),
        ("license", "000123456789", [3, 3, 3, 3]),
    ];

    private static readonly string[] Joiners =
        ["", " ", "-", ".", "/", "_", "  ", "   ", " - ", "- ", " -", "\u2013", " \u2014 ", "\u2011", "\u00A0", "\n", "\r\n"];

    private static readonly (string Before, string After)[] Contexts =
    [
        ("", ""),
        ("SSN ", ""),
        ("Social Security Number: ", " on file"),
        ("Tax ID no. ", "."),
        ("Routing # ", ", account on the back"),
        ("Card ending ", " approved"),
        ("Acct: ", " (checking)"),
        ("Sample Bank account number is ", "; thanks"),
        ("DL ", " class C"),
        ("(", ")"),
    ];

    public static TheoryData<string, string, string> Written()
    {
        var data = new TheoryData<string, string, string>();
        foreach (var (kind, digits, groups) in Numbers)
        foreach (var joiner in Joiners)
        foreach (var (before, after) in Contexts)
        {
            // Grouped as printed, and as plain digits with the joiner every three or four digits.
            data.Add(kind, digits, before + Group(digits, groups, joiner) + after);
            if (joiner.Length > 0) data.Add(kind, digits, before + Group(digits, [.. Chunks(digits.Length, 3)], joiner) + after);
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(Written))]
    public void A_sensitive_number_keeps_at_most_its_last_four_digits_however_it_is_written(string kind, string digits, string text)
    {
        foreach (var masked in new[] { AccountNumbers.Mask(text)!, AccountNumbers.MaskFolded(text)! })
        {
            var left = new string(masked.Where(char.IsAsciiDigit).ToArray());
            left.ShouldBe(digits[^4..], $"{kind} in \"{text}\" became \"{masked}\"");
        }
    }

    [Theory]
    [InlineData("SSN 000-45-6789", "SSN •••-••-6789")]
    [InlineData("SSN 000 45 6789", "SSN ••• •• 6789")]
    [InlineData("SSN 000456789", "SSN •••••6789")]
    [InlineData("SSN 000 - 45 - 6789", "SSN ••• - •• - 6789")]
    [InlineData("SSN 000\u201345\u20136789", "SSN •••\u2013••\u20136789")]
    [InlineData("EIN 00-1234567", "EIN ••-•••4567")]
    [InlineData("Routing 011000015", "Routing •••••0015")]
    [InlineData("Account 0001234567", "Account ••••••4567")]
    [InlineData("Card 4111-1111-1111-1111", "Card ••••-••••-••••-1111")]
    [InlineData("Card 4111  1111  1111  1111", "Card ••••  ••••  ••••  1111")]
    [InlineData("License D0001234567", "License D••••••4567")]
    [InlineData("License A0B1C2D3E4", "License A•B1C2D3E4")]
    [InlineData("Passport number X00A12345", "Passport number X••A•2345")]
    [InlineData("ID: 0A1B2C3D4", "ID: •A1B2C3D4")]
    public void Sensitive_numbers_are_masked_as_written(string text, string masked)
    {
        AccountNumbers.Mask(text).ShouldBe(masked);
    }

    [Theory]
    // Amounts, dates, invoice numbers and short numbers stay as they are.
    [InlineData("Total 1,250.00 due 2027-02-01")]
    [InlineData("Total 1234.56")]
    [InlineData("Item 1234 56.78")]
    [InlineData("Paid 12.50 on 12/25/2026")]
    [InlineData("Invoice INV-2027-0042")]
    [InlineData("Invoice INV-2027-0042 due 2027-02-01")]
    [InlineData("PO-1999-7")]
    [InlineData("INV-1042")]
    [InlineData("Net 30, suite 200, 3 items")]
    [InlineData("Starts 2027-01-01 and ends 2027-12-31")]
    [InlineData("Card ending in 1111")]
    [InlineData("Account opened 2026-12-25")]
    [InlineData("Renews for 12 months; 30 days' notice")]
    [InlineData("Policy limit 1000000")]
    public void Ordinary_numbers_are_not_spoiled(string text)
    {
        // The policy limit is the one exception: a plain number of more than four digits is masked, as it could be anything.
        var expected = text == "Policy limit 1000000" ? "Policy limit •••0000" : text;
        AccountNumbers.Mask(text).ShouldBe(expected);
    }

    [Theory]
    // A reference is kept only in its own shape: letters, a year, up to four digits, nothing joined on, and no label.
    [InlineData("INV-2027-00042", "INV-••••-•0042")]
    [InlineData("INV-2027-0042-9", "INV-••••-•042-9")]
    [InlineData("Acct-2027-1234", "Acct-••••-1234")]
    [InlineData("SSN-2027-1234", "SSN-••••-1234")]
    [InlineData("2027-0042", "••••-0042")]
    public void A_number_shaped_like_a_reference_but_not_one_is_masked(string text, string masked)
    {
        AccountNumbers.Mask(text).ShouldBe(masked);
    }

    [Fact]
    public void The_folded_style_still_masks_a_reference_so_the_ledger_reads_as_before()
    {
        AccountNumbers.MaskFolded("Payment INV-2027-0042").ShouldBe("Payment INV-••••0042");
    }

    [Theory]
    [MemberData(nameof(Written))]
    public void Every_text_field_of_a_reading_is_masked_before_it_is_sent(string kind, string digits, string text)
    {
        var reading = new DocumentReading(IntakeDocumentKinds.Contract,
            [new ExtractedField("clientName", text, 0.9), new ExtractedField("renewalTerms", "Renews; " + text, 0.9),
             new ExtractedField("ssnCents", digits, 0.9), new ExtractedField("amountCents", "250000", 0.9)],
            [new SuggestedDeadline("Contract ends: " + text, new DateOnly(2027, 12, 31), "Because " + text)],
            "Seen " + text, 0.9);

        var completed = DocumentReadings.ToMessage(Request(), reading, Now);

        var texts = completed.Fields.Where(f => f.Name != "amountCents").Select(f => f.Value)
            .Concat(completed.SuggestedDeadlines.SelectMany(d => new[] { d.Title, d.Reason }))
            .Append(completed.Note!);
        foreach (var value in texts)
            new string(value.Where(char.IsAsciiDigit).ToArray()).Length.ShouldBeLessThanOrEqualTo(4, $"{kind}: \"{value}\"");
        completed.Fields.Single(f => f.Name == "amountCents").Value.ShouldBe("250000");
    }

    [Fact]
    public void Only_the_amount_fields_the_worker_reads_keep_a_plain_number()
    {
        var cents = IntakeDocumentKinds.Classified.SelectMany(DocumentFields.For).Where(f => f.Type == FieldType.Cents).Select(f => f.Name).ToHashSet();
        cents.ShouldBe(IntakeFields.AmountNames, ignoreOrder: true);

        IntakeFields.MaskValue("totalCents", "125000").ShouldBe("125000");
        // A name the worker never sends, a number too long to be an amount, or anything that is not a plain number: masked.
        IntakeFields.MaskValue("ssnCents", "000456789").ShouldBe("•••••6789");
        IntakeFields.MaskValue("totalCents", "4111111111111111").ShouldBe("••••••••••••1111");
        IntakeFields.MaskValue("totalCents", "000-45-6789").ShouldBe("•••-••-6789");
    }

    private static IntakeRequested Request() =>
        new(Guid.NewGuid(), "local", Guid.NewGuid(), Guid.NewGuid(), "sample.pdf", "application/pdf", Now, "/read", Now.AddHours(1), "Contract");

    private static string Group(string digits, IReadOnlyList<int> groups, string joiner)
    {
        var parts = new List<string>();
        var at = 0;
        foreach (var size in groups)
        {
            if (at >= digits.Length) break;
            var take = Math.Min(size, digits.Length - at);
            parts.Add(digits.Substring(at, take));
            at += take;
        }
        if (at < digits.Length) parts.Add(digits[at..]);
        return string.Join(joiner, parts);
    }

    private static IEnumerable<int> Chunks(int length, int size)
    {
        for (var at = 0; at < length; at += size) yield return Math.Min(size, length - at);
    }
}
