using System.Text;
using System.Text.Json;
using CoinOp.Contracts.Intake;
using CoinOp.Intake.Worker.Documents;
using CoinOp.Intake.Worker.Receipts;
using static CoinOp.Intake.Worker.Documents.DocumentFields;

namespace CoinOp.Intake.Worker.Tests;

// Structured extraction per document type (#48): the pure checks, the suggested deadlines, the schema and reply parsing, and
// the sample reader. Never calls the Claude API. Made-up values only.
public sealed class DocumentFieldsTests
{
    private static readonly DateOnly Today = new(2027, 1, 1);
    private static readonly DateTimeOffset Now = new(2027, 1, 1, 12, 0, 0, TimeSpan.Zero);

    private static DocumentReading Check(string kind, params (string Name, string? Value)[] fields) =>
        DocumentFields.Check(new DocumentExtraction(kind, 0.9, fields.Select(f => new RawField(f.Name, f.Value, 0.8)).ToList(), null), Today);

    private static string? Value(DocumentReading reading, string name) => reading.Fields.FirstOrDefault(f => f.Name == name)?.Value;

    [Fact]
    public void A_contract_keeps_its_fields_and_suggests_notice_and_end_dates()
    {
        var reading = Check(IntakeDocumentKinds.Contract,
            (Names.ClientName, "  Sample\nClient "), (Names.Title, "Consulting agreement"), (Names.StartDate, "2027-01-01"),
            (Names.EndDate, "2027-12-31"), (Names.NoticeDate, "2027-12-01"), (Names.RenewalTerms, "Renews yearly."),
            (Names.BillingKind, "retainer"), (Names.AmountCents, "250000"), (Names.RetainerEvery, "Monthly"), (Names.DueDay, "1"),
            // Not a retainer's: dropped.
            (Names.HourlyRateCents, "15000"), (Names.InvoiceCadence, "Monthly"),
            ("somethingElse", "ignored"));

        reading.DocumentKind.ShouldBe(IntakeDocumentKinds.Contract);
        reading.KindConfidence.ShouldBe(0.9);
        reading.Fields.Select(f => (f.Name, f.Value)).ShouldBe([
            (Names.ClientName, "Sample Client"), (Names.Title, "Consulting agreement"), (Names.StartDate, "2027-01-01"),
            (Names.EndDate, "2027-12-31"), (Names.RenewalTerms, "Renews yearly."), (Names.NoticeDate, "2027-12-01"),
            (Names.BillingKind, "Retainer"), (Names.AmountCents, "250000"), (Names.RetainerEvery, "Monthly"), (Names.DueDay, "1"),
        ]);
        reading.Fields.ShouldAllBe(f => f.Confidence == 0.8);
        reading.SuggestedDeadlines.Select(d => (d.Title, d.DueOn)).ShouldBe([
            ("Give notice: Consulting agreement", new DateOnly(2027, 12, 1)),
            ("Contract ends: Consulting agreement", new DateOnly(2027, 12, 31)),
        ]);
        reading.SuggestedDeadlines[1].Reason.ShouldBe("The contract's end date. Renews yearly.");
        // Both would be renewals in Levels (#50).
        reading.SuggestedDeadlines.ShouldAllBe(d => d.Kind == IntakeDeadlineKinds.Renewal);
    }

    [Fact]
    public void A_contract_end_before_its_start_is_dropped_with_a_note()
    {
        var reading = Check(IntakeDocumentKinds.Contract, (Names.ClientName, "Sample Client"), (Names.StartDate, "2027-06-01"),
            (Names.EndDate, "2027-01-31"), (Names.BillingKind, "Hourly"), (Names.HourlyRateCents, "15000"), (Names.AmountCents, "1"));

        Value(reading, Names.EndDate).ShouldBeNull();
        Value(reading, Names.HourlyRateCents).ShouldBe("15000");
        Value(reading, Names.AmountCents).ShouldBeNull();
        reading.Note.ShouldBe("The end date read was before the start date, so it was left out.");
        reading.SuggestedDeadlines.ShouldBeEmpty();
    }

    [Fact]
    public void A_notice_date_after_the_end_is_dropped_and_past_deadlines_are_not_suggested()
    {
        var reading = Check(IntakeDocumentKinds.Contract, (Names.ClientName, "Sample Client"), (Names.EndDate, "2026-12-31"), (Names.NoticeDate, "2027-02-01"));

        Value(reading, Names.NoticeDate).ShouldBeNull();
        Value(reading, Names.EndDate).ShouldBe("2026-12-31");
        // Already past: nothing to suggest.
        reading.SuggestedDeadlines.ShouldBeEmpty();
    }

    [Fact]
    public void A_w9_keeps_only_the_last_four_digits_of_the_tax_id_and_suggests_a_yearly_check()
    {
        var reading = Check(IntakeDocumentKinds.W9, (Names.Name, "Owner"), (Names.BusinessName, "Acme LLC"),
            (Names.TaxClassification, "LimitedLiabilityCompany"), (Names.TinLastFour, "00-0001234"), (Names.SignedDate, "2026-12-20"));

        Value(reading, Names.TinLastFour).ShouldBe("1234");
        Value(reading, Names.TaxClassification).ShouldBe("LimitedLiabilityCompany");
        reading.SuggestedDeadlines.ShouldHaveSingleItem().ShouldBe(new SuggestedDeadline(
            "Check the W-9 is current: Acme LLC", new DateOnly(2027, 12, 20), "A yearly check that the details on file have not changed.", IntakeDeadlineKinds.Task));

        // Signed more than a year ago: the check is due now. A classification not on the form, a short TIN and a future signature are dropped.
        var old = Check(IntakeDocumentKinds.W9, (Names.Name, "Owner"), (Names.SignedDate, "2025-06-01"), (Names.TinLastFour, "12"),
            (Names.TaxClassification, "Sole trader"));
        old.SuggestedDeadlines.ShouldHaveSingleItem().DueOn.ShouldBe(Today);
        Value(old, Names.TinLastFour).ShouldBeNull();
        Value(old, Names.TaxClassification).ShouldBeNull();
        Value(Check(IntakeDocumentKinds.W9, (Names.SignedDate, "2027-03-01")), Names.SignedDate).ShouldBeNull();
    }

    [Fact]
    public void A_certificate_of_insurance_suggests_its_expiry_and_drops_one_before_its_start()
    {
        var reading = Check(IntakeDocumentKinds.CertificateOfInsurance, (Names.Insurer, "Sample Insurance Co"),
            (Names.PolicyType, "General liability"), (Names.EffectiveDate, "2026-12-01"), (Names.ExpiryDate, "2027-12-01"));
        reading.SuggestedDeadlines.ShouldHaveSingleItem().ShouldBe(new SuggestedDeadline(
            "Certificate of insurance expires: Sample Insurance Co", new DateOnly(2027, 12, 1), "Ask for a new certificate before this day.", IntakeDeadlineKinds.Renewal));

        var backwards = Check(IntakeDocumentKinds.CertificateOfInsurance, (Names.EffectiveDate, "2027-12-01"), (Names.ExpiryDate, "2027-01-01"));
        Value(backwards, Names.ExpiryDate).ShouldBeNull();
        backwards.Note.ShouldBe("The expiry date read was before the effective date, so it was left out.");
    }

    [Fact]
    public void An_invoice_checks_its_amount_and_dates_and_suggests_its_due_date()
    {
        var reading = Check(IntakeDocumentKinds.Invoice, (Names.Issuer, "Sample Vendor"), (Names.InvoiceNumber, "INV-1042"),
            (Names.AmountCents, "125000"), (Names.IssueDate, "2026-12-27"), (Names.DueDate, "2027-01-26"));
        reading.SuggestedDeadlines.ShouldHaveSingleItem().ShouldBe(new SuggestedDeadline(
            "Invoice due: Sample Vendor INV-1042", new DateOnly(2027, 1, 26), "The due date on the invoice.", IntakeDeadlineKinds.Task));

        var bad = Check(IntakeDocumentKinds.Invoice, (Names.AmountCents, "-5"), (Names.IssueDate, "2027-01-10"), (Names.DueDate, "2027-01-05"));
        Value(bad, Names.AmountCents).ShouldBeNull(); // negative
        Value(bad, Names.IssueDate).ShouldBeNull(); // in the future
        Value(bad, Names.DueDate).ShouldBe("2027-01-05"); // no issue date left to be before

        var reversed = Check(IntakeDocumentKinds.Invoice, (Names.IssueDate, "2026-12-20"), (Names.DueDate, "2026-12-01"));
        Value(reversed, Names.DueDate).ShouldBeNull();
        reversed.Note.ShouldBe("The due date read was before the issue date, so it was left out.");
    }

    [Theory]
    [InlineData(FieldType.Date, "2027-02-30", null)]
    [InlineData(FieldType.Date, "12/31/2027", null)]
    [InlineData(FieldType.Date, "1999-12-31", null)]
    [InlineData(FieldType.Date, "2101-01-01", null)]
    [InlineData(FieldType.Date, " 2030-06-01 ", "2030-06-01")]
    [InlineData(FieldType.PastDate, "2027-01-02", "2027-01-02")] // a day of slack for time zones
    [InlineData(FieldType.PastDate, "2027-01-03", null)]
    [InlineData(FieldType.Cents, "0", "0")]
    [InlineData(FieldType.Cents, "12.50", null)]
    [InlineData(FieldType.Cents, "-1", null)]
    [InlineData(FieldType.Cents, "1000000001", null)]
    [InlineData(FieldType.DayOfMonth, "31", "31")]
    [InlineData(FieldType.DayOfMonth, "0", null)]
    [InlineData(FieldType.DayOfMonth, "32", null)]
    [InlineData(FieldType.LastFour, "123-45-6789", "6789")]
    [InlineData(FieldType.LastFour, "ending 42", null)]
    [InlineData(FieldType.Text, "   ", null)]
    public void Each_value_is_checked_for_its_type(FieldType type, string value, string? expected) =>
        CheckValue(new FieldSpec("x", type, ""), value, Today).ShouldBe(expected);

    [Fact]
    public void Text_is_masked_before_it_is_cut()
    {
        var text = new string('A', 110) + " 4111111111111111";
        var value = CheckValue(new FieldSpec("x", FieldType.Text, ""), text, Today)!;
        value.Length.ShouldBeLessThanOrEqualTo(MaxTextLength);
        value.ShouldNotContain("4111");
    }

    [Fact]
    public void A_government_id_keeps_nothing_and_an_unknown_kind_reads_as_unknown()
    {
        var id = DocumentFields.Check(new DocumentExtraction("governmentid", 0.97, [new RawField("number", "X1234567", 1)], "A passport"), Today);
        id.DocumentKind.ShouldBe(IntakeDocumentKinds.GovernmentId);
        id.Fields.ShouldBeEmpty();
        id.SuggestedDeadlines.ShouldBeEmpty();
        id.Note.ShouldBeNull();

        var unknown = DocumentFields.Check(new DocumentExtraction("Recipe", 0.5, [new RawField(Names.Title, "Soup", 1)], null), Today);
        unknown.DocumentKind.ShouldBe(IntakeDocumentKinds.Unknown);
        unknown.Fields.ShouldBeEmpty();
    }

    [Fact]
    public void A_statement_keeps_its_summary_suggests_no_deadline_and_drops_a_period_end_before_its_start()
    {
        var reading = Check(IntakeDocumentKinds.BankStatement,
            (Names.Issuer, "Sample Bank"), (Names.PeriodStart, "2026-11-01"), (Names.PeriodEnd, "2026-11-30"),
            (Names.ClosingBalanceCents, "883125"),
            // Not a statement's field: dropped.
            (Names.TotalCents, "1250"));
        reading.Fields.Select(f => (f.Name, f.Value)).ShouldBe([
            (Names.Issuer, "Sample Bank"), (Names.PeriodStart, "2026-11-01"), (Names.PeriodEnd, "2026-11-30"), (Names.ClosingBalanceCents, "883125"),
        ]);
        reading.SuggestedDeadlines.ShouldBeEmpty();

        var backwards = Check(IntakeDocumentKinds.BankStatement, (Names.PeriodStart, "2026-11-30"), (Names.PeriodEnd, "2026-11-01"));
        Value(backwards, Names.PeriodEnd).ShouldBeNull();
        backwards.Note.ShouldBe("The period's end read was before its start, so it was left out.");

        // A statement dated ahead of today, or a balance below zero, is not kept.
        var ahead = Check(IntakeDocumentKinds.BankStatement, (Names.PeriodEnd, "2027-03-31"), (Names.ClosingBalanceCents, "-5000"));
        ahead.Fields.ShouldBeEmpty();
    }

    [Fact]
    public async Task The_sample_reader_reads_a_statement_as_last_months_summary()
    {
        var file = new DocumentFile("sample-statement.pdf", "application/pdf", [1]);
        var reading = await new SampleDocumentReader(new FixedClock()).ReadAsync(file, Request("Other"), TestContext.Current.CancellationToken);

        reading.DocumentKind.ShouldBe(IntakeDocumentKinds.BankStatement);
        Value(reading, Names.Issuer).ShouldBe("Sample Bank");
        Value(reading, Names.PeriodStart).ShouldBe("2026-12-01");
        Value(reading, Names.PeriodEnd).ShouldBe("2026-12-31");
        Value(reading, Names.ClosingBalanceCents).ShouldBe("883125");
        reading.Note.ShouldBe(ClaudeDocumentReader.StatementNote);
        DocumentReadings.ToMessage(Request("Other"), reading, Now).Fields.Single(f => f.Name == Names.ClosingBalanceCents).Value.ShouldBe("883125");
    }

    [Fact]
    public void A_receipt_takes_the_receipt_readers_answer()
    {
        var extraction = ClaudeDocumentReader.FromReceipt(new ReceiptReading("Sample Coffee Co", "2026-12-31", 1250, "usd", 0.85, null), 0.9);
        var reading = DocumentFields.Check(extraction, Today);

        reading.DocumentKind.ShouldBe(IntakeDocumentKinds.Receipt);
        reading.Fields.Select(f => (f.Name, f.Value, f.Confidence)).ShouldBe([
            (Names.Merchant, "Sample Coffee Co", 0.85), (Names.Date, "2026-12-31", 0.85), (Names.TotalCents, "1250", 0.85), (Names.Currency, "USD", 0.85),
        ]);
        reading.SuggestedDeadlines.ShouldBeEmpty();
    }

    [Fact]
    public void Other_keeps_a_title_and_dates_and_suggests_its_expiry()
    {
        var reading = Check(IntakeDocumentKinds.Other, (Names.Title, "Sample permit"), (Names.DocumentDate, "2026-11-01"), (Names.ExpiryDate, "2028-11-01"));
        reading.Fields.Count.ShouldBe(3);
        reading.SuggestedDeadlines.ShouldHaveSingleItem().Title.ShouldBe("Expires: Sample permit");
        reading.SuggestedDeadlines[0].Kind.ShouldBe(IntakeDeadlineKinds.Renewal);
    }

    [Fact]
    public void Every_kind_with_fields_has_a_schema_that_asks_for_each_of_them()
    {
        foreach (var kind in IntakeDocumentKinds.Classified)
        {
            var specs = For(kind);
            var schema = ClaudeDocumentReader.SchemaFor(specs);
            schema["required"].EnumerateArray().Select(e => e.GetString()).ShouldBe(specs.Select(s => s.Name).Append("note"));
            schema["additionalProperties"].GetBoolean().ShouldBeFalse();
            foreach (var spec in specs)
            {
                var value = schema["properties"].GetProperty(spec.Name).GetProperty("properties").GetProperty("value");
                value.GetProperty("type")[0].GetString().ShouldBe(spec.Type is FieldType.Cents or FieldType.DayOfMonth ? "integer" : "string");
            }
        }
        // A W-9's tax ID is asked for as its last four digits only.
        For(IntakeDocumentKinds.W9).Single(s => s.Type == FieldType.LastFour).Description.ShouldContain("LAST FOUR");
        For(IntakeDocumentKinds.GovernmentId).ShouldBeEmpty();
    }

    [Fact]
    public void The_replies_are_parsed_and_anything_else_is_not_understood()
    {
        var classified = ClaudeDocumentReader.ParseClassification("""{"kind":"contract","confidence":0.8,"note":null}""").ShouldNotBeNull();
        classified.Kind.ShouldBe(IntakeDocumentKinds.Contract);
        classified.KindConfidence.ShouldBe(0.8);
        classified.Fields.ShouldBeEmpty();
        ClaudeDocumentReader.ParseClassification("""{"kind":"Recipe","confidence":0.8,"note":null}""").ShouldBeNull();
        ClaudeDocumentReader.ParseClassification("not json").ShouldBeNull();

        var specs = For(IntakeDocumentKinds.Invoice);
        var parsed = ClaudeDocumentReader.ParseFields(
            """{"issuer":{"value":"Sample Vendor","confidence":0.9},"amountCents":{"value":125000,"confidence":0.7},"dueDate":{"value":null,"confidence":0},"extra":{"value":"x","confidence":1},"note":"Two totals"}""",
            specs).ShouldNotBeNull();
        parsed.Fields.Select(f => (f.Name, f.Value, f.Confidence)).ShouldBe([
            (Names.Issuer, "Sample Vendor", 0.9), (Names.AmountCents, "125000", 0.7), (Names.DueDate, (string?)null, 0.0),
        ]);
        parsed.Note.ShouldBe("Two totals");
        ClaudeDocumentReader.ParseFields("[1]", specs).ShouldBeNull();
    }

    private sealed class FixedClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Now;
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    }

    private static IntakeRequested Request(string? type) =>
        new(Guid.NewGuid(), "local", Guid.NewGuid(), Guid.NewGuid(), "x.pdf", "application/pdf", Now, "/link", Now.AddHours(1), type);

    [Theory]
    [InlineData("sample-contract.pdf", null, IntakeDocumentKinds.Contract)]
    [InlineData("Sample W-9.pdf", null, IntakeDocumentKinds.W9)]
    [InlineData("acme_w9.png", null, IntakeDocumentKinds.W9)]
    [InlineData("coi-2027.pdf", null, IntakeDocumentKinds.CertificateOfInsurance)]
    [InlineData("coinop-scan.pdf", null, IntakeDocumentKinds.Other)] // "coi" only as a whole word
    [InlineData("invoice-1042.pdf", null, IntakeDocumentKinds.Invoice)]
    [InlineData("statement-dec.pdf", null, IntakeDocumentKinds.BankStatement)]
    [InlineData("owner-passport.jpg", null, IntakeDocumentKinds.GovernmentId)]
    [InlineData("scan.pdf", "Agreement", IntakeDocumentKinds.Contract)]
    [InlineData("scan.pdf", "GoodStanding", IntakeDocumentKinds.Other)]
    public void The_sample_reader_takes_the_kind_from_the_name_or_the_type(string name, string? declared, string kind) =>
        SampleDocumentReader.KindOf(new DocumentFile(name, "application/pdf", [1]), declared).ShouldBe(kind);

    [Fact]
    public async Task The_sample_reader_reads_a_marker_and_gives_checked_fields_with_deadlines_ahead()
    {
        var reader = new SampleDocumentReader(new FixedClock());
        var file = new DocumentFile("scan.pdf", "application/pdf", Encoding.ASCII.GetBytes("%PDF-1.7\n% COINOP-KIND: Invoice\n%%EOF"));

        var invoice = await reader.ReadAsync(file, Request("Other"), TestContext.Current.CancellationToken);
        invoice.DocumentKind.ShouldBe(IntakeDocumentKinds.Invoice);
        invoice.SuggestedDeadlines.ShouldHaveSingleItem().DueOn.ShouldBe(Today.AddDays(25));

        var contract = await reader.ReadAsync(file with { FileName = "sample-contract.pdf" }, Request("Contract"), TestContext.Current.CancellationToken);
        Value(contract, Names.ClientName).ShouldBe("Sample Client");
        contract.SuggestedDeadlines.Count.ShouldBe(2);
        contract.SuggestedDeadlines.ShouldAllBe(d => d.DueOn >= Today);

        var w9 = await reader.ReadAsync(file with { FileName = "sample-w9.pdf" }, Request("W9"), TestContext.Current.CancellationToken);
        Value(w9, Names.TinLastFour).ShouldBe("1234");

        var id = await reader.ReadAsync(file with { FileName = "owner-passport.pdf" }, Request("Other"), TestContext.Current.CancellationToken);
        DocumentReadings.ToMessage(Request("Other"), id, Now).Outcome.ShouldBe(IntakeOutcomes.LooksLikePersonalId);

        var unreadable = await reader.ReadAsync(file with { FileName = "unreadable.pdf" }, Request("Other"), TestContext.Current.CancellationToken);
        unreadable.Fields.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_title_the_sample_reader_reads_from_the_file_is_masked_like_any_value_read()
    {
        // Made up: 000 is never an SSN's first group.
        var file = new DocumentFile("letter.pdf", "application/pdf",
            Encoding.ASCII.GetBytes("%PDF-1.7\n% COINOP-TITLE: Sample letter SSN 000-45-6789 acct 0001234567\n%%EOF"));

        var reading = await new SampleDocumentReader(new FixedClock()).ReadAsync(file, Request("Other"), TestContext.Current.CancellationToken);

        reading.DocumentKind.ShouldBe(IntakeDocumentKinds.Other);
        Value(reading, Names.Title).ShouldBe("Sample letter SSN •••-••-6789 acct ••••••4567");
        DocumentReadings.ToMessage(Request("Other"), reading, Now).Fields.First().Value.ShouldBe("Sample letter SSN •••-••-6789 acct ••••••4567");
    }

    [Fact]
    public void The_schema_serialises_to_json_the_api_takes()
    {
        // Structured outputs need every object closed and every property required.
        var json = JsonSerializer.Serialize(ClaudeDocumentReader.SchemaFor(For(IntakeDocumentKinds.Contract)));
        using var doc = JsonDocument.Parse(json);
        foreach (var property in doc.RootElement.GetProperty("properties").EnumerateObject().Where(p => p.Name != "note"))
        {
            property.Value.GetProperty("additionalProperties").GetBoolean().ShouldBeFalse();
            property.Value.GetProperty("required").GetArrayLength().ShouldBe(2);
        }
    }
}
