using CoinOp.Contracts.Intake;
using CoinOp.Intake.Worker.Documents;
using Microsoft.Extensions.Logging.Abstractions;

namespace CoinOp.Intake.Worker.Tests;

// Reading Inventory documents (#47): the worker's pure rules and its handler, with fakes. Never calls the Claude API.
public sealed class DocumentReadingTests
{
    private static readonly DateTimeOffset Now = new(2027, 1, 1, 12, 0, 0, TimeSpan.Zero);

    private static IntakeRequested Request(string? type = "W9", DateTimeOffset? expires = null, string? link = "/api/documents/vault/x/read-file?token=t") =>
        new(Guid.NewGuid(), "local", Guid.NewGuid(), Guid.NewGuid(), "sample.pdf", "application/pdf", Now, link, expires ?? Now.AddHours(1), type);

    private sealed class FakeFiles(Func<IntakeRequested, DocumentFile?> fetch) : IDocumentFileSource
    {
        public int Calls { get; private set; }
        public Task<DocumentFile?> FetchAsync(IntakeRequested request, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(fetch(request));
        }
    }

    private sealed class FakeReader(DocumentReading reading) : IDocumentReader
    {
        public int Calls { get; private set; }
        public Task<DocumentReading> ReadAsync(DocumentFile file, IntakeRequested request, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(reading);
        }
    }

    private sealed class FixedClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static readonly DocumentFile File = new("sample.pdf", "application/pdf", [1, 2, 3]);

    private static IntakeRequestedHandler Handler(IDocumentFileSource files, IDocumentReader reader) =>
        new(files, reader, new FixedClock(), NullLogger<IntakeRequestedHandler>.Instance);

    [Fact]
    public async Task Without_a_key_a_document_comes_back_unknown_with_no_fields()
    {
        var files = new FakeFiles(_ => File);
        var request = Request();

        var completed = await Handler(files, new NoKeyDocumentReader()).Answer(request, TestContext.Current.CancellationToken);

        files.Calls.ShouldBe(1);
        completed.RequestId.ShouldBe(request.RequestId);
        completed.DocumentId.ShouldBe(request.DocumentId);
        completed.TenantId.ShouldBe("local");
        completed.DocumentKind.ShouldBe(IntakeDocumentKinds.Unknown);
        completed.Fields.ShouldBeEmpty();
        completed.SuggestedDeadlines.ShouldBeEmpty();
        completed.Outcome.ShouldBe(IntakeOutcomes.NotRead);
        completed.Note.ShouldBe(NoKeyDocumentReader.Note);
        completed.CompletedAt.ShouldBe(Now);
    }

    [Fact]
    public async Task A_refused_or_run_out_link_is_reported_so_the_api_can_send_a_fresh_one()
    {
        var reader = new FakeReader(DocumentReading.Nothing("x"));
        var refused = await Handler(new FakeFiles(_ => null), reader).Answer(Request(), TestContext.Current.CancellationToken);
        refused.Outcome.ShouldBe(IntakeOutcomes.LinkExpired);

        // Already run out: not even fetched.
        var files = new FakeFiles(_ => File);
        var late = await Handler(files, reader).Answer(Request(expires: Now.AddSeconds(-1)), TestContext.Current.CancellationToken);
        late.Outcome.ShouldBe(IntakeOutcomes.LinkExpired);
        files.Calls.ShouldBe(0);
        reader.Calls.ShouldBe(0);
    }

    [Fact]
    public async Task A_fetch_refused_for_good_could_not_be_read()
    {
        var completed = await Handler(new FakeFiles(_ => throw new HttpRequestException("bad", null, System.Net.HttpStatusCode.BadRequest)), new NoKeyDocumentReader())
            .Answer(Request(), TestContext.Current.CancellationToken);

        completed.Outcome.ShouldBe(IntakeOutcomes.NotRead);
        completed.Note.ShouldBe("The document file could not be fetched. Use Read again.");
    }

    [Fact]
    public async Task A_fetch_that_may_pass_or_a_timeout_is_thrown_to_be_tried_again()
    {
        // #52: the network, 429 and 5xx are tried again by Wolverine; the owner is told only after the last try.
        var down = await Should.ThrowAsync<IntakeUnavailableException>(() => Handler(new FakeFiles(_ => throw new HttpRequestException("down")),
            new NoKeyDocumentReader()).Answer(Request(), TestContext.Current.CancellationToken));
        down.Reason.ShouldBe(IntakeFailures.FileUnavailable);

        var slow = await Should.ThrowAsync<IntakeUnavailableException>(() => Handler(new FakeFiles(_ => throw new TaskCanceledException()),
            new NoKeyDocumentReader()).Answer(Request(), TestContext.Current.CancellationToken));
        slow.Reason.ShouldBe(IntakeFailures.TookTooLong);

        using var stopping = new CancellationTokenSource();
        await stopping.CancelAsync();
        await Should.ThrowAsync<TaskCanceledException>(() => Handler(new FakeFiles(_ => throw new TaskCanceledException()),
            new NoKeyDocumentReader()).Answer(Request(), stopping.Token));
    }

    [Theory]
    [InlineData("Passport")]
    [InlineData("DriversLicense")]
    [InlineData("StateId")]
    [InlineData("GovernmentId")]
    public async Task A_personal_id_is_never_fetched_or_read(string type)
    {
        var files = new FakeFiles(_ => File);
        var reader = new FakeReader(new DocumentReading("Passport", [new ExtractedField("number", "X1234567", 1)], [], null));

        var completed = await Handler(files, reader).Answer(Request(type), TestContext.Current.CancellationToken);

        completed.Outcome.ShouldBe(IntakeOutcomes.Skipped);
        completed.Fields.ShouldBeEmpty();
        files.Calls.ShouldBe(0);
        reader.Calls.ShouldBe(0);
    }

    [Fact]
    public async Task The_phase_0_ping_still_answers_without_a_file()
    {
        var files = new FakeFiles(_ => File);
        var completed = await Handler(files, new NoKeyDocumentReader()).Answer(Request(link: null), TestContext.Current.CancellationToken);

        completed.DocumentKind.ShouldBe(IntakeRequestedHandler.PingKind);
        completed.Fields.ShouldHaveSingleItem().Name.ShouldBe("fileName");
        files.Calls.ShouldBe(0);
    }

    [Fact]
    public void Every_value_is_masked_and_empty_fields_are_dropped()
    {
        var request = Request();
        var reading = new DocumentReading(" W9 ",
            [new ExtractedField("tin", "12-3456789", 0.9), new ExtractedField("name", "  Acme\nLLC ", 7), new ExtractedField(" ", "x", 1),
             new ExtractedField("bank", "Routing 021000021 account 123456789012", double.NaN)],
            [new SuggestedDeadline("Renew 4111111111111111", new DateOnly(2027, 6, 30), "Ends on 2027-06-30")],
            "Card 4111 1111 1111 1111 seen");

        var completed = DocumentReadings.ToMessage(request, reading, Now);

        completed.Outcome.ShouldBe(IntakeOutcomes.Read);
        completed.DocumentKind.ShouldBe("W9");
        completed.Fields.Select(f => (f.Name, f.Value, f.Confidence)).ShouldBe([
            ("tin", "••-•••6789", 0.9),
            ("name", "Acme LLC", 1),
            ("bank", "Routing •••••0021 account ••••••••9012", 0),
        ]);
        completed.SuggestedDeadlines.ShouldHaveSingleItem().Title.ShouldBe("Renew ••••••••••••1111");
        completed.SuggestedDeadlines[0].Reason.ShouldBe("Ends on 2027-06-30");
        completed.Note.ShouldBe("Card •••• •••• •••• 1111 seen");
    }

    [Fact]
    public void A_reading_with_no_fields_is_not_read_and_unknown()
    {
        var completed = DocumentReadings.ToMessage(Request(), new DocumentReading("Contract", [], [new SuggestedDeadline("x", new DateOnly(2027, 1, 2), "")], null), Now);

        completed.Outcome.ShouldBe(IntakeOutcomes.NotRead);
        completed.DocumentKind.ShouldBe(IntakeDocumentKinds.Unknown);
        completed.SuggestedDeadlines.ShouldBeEmpty();
        completed.Note.ShouldBe("Nothing could be read from this document.");
    }

    [Fact]
    public void A_document_that_looks_like_a_personal_id_keeps_nothing()
    {
        var reading = new DocumentReading(IntakeDocumentKinds.GovernmentId, [new ExtractedField("number", "X1234567", 1)],
            [new SuggestedDeadline("Expires", new DateOnly(2030, 1, 1), "")], "It is a passport", 0.97);

        var completed = DocumentReadings.ToMessage(Request("Other"), reading, Now);

        completed.Outcome.ShouldBe(IntakeOutcomes.LooksLikePersonalId);
        completed.DocumentKind.ShouldBe(IntakeDocumentKinds.GovernmentId);
        completed.Fields.ShouldBeEmpty();
        completed.SuggestedDeadlines.ShouldBeEmpty();
        completed.Note.ShouldBe(DocumentReadings.LooksLikePersonalIdNote);
        completed.KindConfidence.ShouldBe(0.97);
    }

    [Fact]
    public void A_statement_counts_as_read_on_its_kind_alone()
    {
        var completed = DocumentReadings.ToMessage(Request("Other"),
            new DocumentReading(IntakeDocumentKinds.BankStatement, [], [], ClaudeDocumentReader.StatementNote, 0.8), Now);

        completed.Outcome.ShouldBe(IntakeOutcomes.Read);
        completed.DocumentKind.ShouldBe(IntakeDocumentKinds.BankStatement);
        completed.Note.ShouldBe(ClaudeDocumentReader.StatementNote);
        completed.KindConfidence.ShouldBe(0.8);
    }

    [Fact]
    public void A_plain_amount_is_not_masked_but_anything_else_in_an_amount_field_is()
    {
        var completed = DocumentReadings.ToMessage(Request(),
            new DocumentReading("Invoice", [new ExtractedField("amountCents", "125000", 0.9), new ExtractedField("totalCents", "4111111111111111 x", 0.9),
                new ExtractedField("invoiceNumber", "12345678", 0.9)], [], null, 0.9), Now);

        completed.Fields.Select(f => f.Value).ShouldBe(["125000", "••••••••••••1111 x", "••••5678"]);
    }

    // #50: what goes back on the results queue. A read document is its classification plus one message per suggested
    // deadline; anything else is IntakeCompleted with no fields, so nothing read travels on it.

    [Fact]
    public async Task A_read_document_goes_back_as_DocumentClassified_and_one_DeadlineSuggested_each()
    {
        var reading = new DocumentReading("Contract",
            [new ExtractedField("clientName", "Sample Client", 0.95), new ExtractedField("renewalTerms", "Account 123456789012 renews", 0.5)],
            [new SuggestedDeadline("Give notice: Sample", new DateOnly(2027, 11, 1), "Notice date", IntakeDeadlineKinds.Renewal),
             new SuggestedDeadline("Pay card 4111111111111111", new DateOnly(2027, 12, 1), "Due", "Whatever")],
            null, 0.9);
        var request = Request("Contract");

        var messages = await Handler(new FakeFiles(_ => File), new FakeReader(reading)).Handle(request, TestContext.Current.CancellationToken);

        messages.Count.ShouldBe(3);
        messages.OfType<IntakeCompleted>().ShouldBeEmpty();
        var classified = messages.OfType<DocumentClassified>().ShouldHaveSingleItem();
        classified.RequestId.ShouldBe(request.RequestId);
        classified.DocumentId.ShouldBe(request.DocumentId);
        classified.EntityId.ShouldBe(request.EntityId);
        classified.DocumentKind.ShouldBe("Contract");
        classified.KindConfidence.ShouldBe(0.9);
        classified.SuggestedDeadlineCount.ShouldBe(2);
        classified.Fields.Select(f => (f.Name, f.Value)).ShouldBe([("clientName", "Sample Client"), ("renewalTerms", "Account ••••••••9012 renews")]);

        var deadlines = messages.OfType<DeadlineSuggested>().ToList();
        deadlines.Select(d => d.Index).ShouldBe([0, 1]);
        deadlines.ShouldAllBe(d => d.RequestId == request.RequestId && d.DocumentId == request.DocumentId && d.DocumentKind == "Contract");
        deadlines[0].Kind.ShouldBe(IntakeDeadlineKinds.Renewal);
        deadlines[0].DueOn.ShouldBe(new DateOnly(2027, 11, 1));
        // Masked, and an unknown kind is a task.
        deadlines[1].Title.ShouldBe("Pay card ••••••••••••1111");
        deadlines[1].Kind.ShouldBe(IntakeDeadlineKinds.Task);
    }

    [Fact]
    public async Task A_document_not_read_goes_back_as_IntakeCompleted_only()
    {
        var messages = await Handler(new FakeFiles(_ => File), new NoKeyDocumentReader()).Handle(Request(), TestContext.Current.CancellationToken);

        var completed = messages.ShouldHaveSingleItem().ShouldBeOfType<IntakeCompleted>();
        completed.Outcome.ShouldBe(IntakeOutcomes.NotRead);
        completed.Fields.ShouldBeEmpty();
        completed.SuggestedDeadlines.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_document_that_looks_like_a_personal_id_is_never_classified_back()
    {
        var reading = new DocumentReading(IntakeDocumentKinds.GovernmentId, [new ExtractedField("number", "X1234567", 1)],
            [new SuggestedDeadline("Expires", new DateOnly(2030, 1, 1), "")], null, 0.97);

        var messages = await Handler(new FakeFiles(_ => File), new FakeReader(reading)).Handle(Request("Other"), TestContext.Current.CancellationToken);

        var completed = messages.ShouldHaveSingleItem().ShouldBeOfType<IntakeCompleted>();
        completed.Outcome.ShouldBe(IntakeOutcomes.LooksLikePersonalId);
        completed.Fields.ShouldBeEmpty();
        completed.SuggestedDeadlines.ShouldBeEmpty();
    }

    [Fact]
    public void Outgoing_never_puts_fields_on_IntakeCompleted_even_if_an_answer_had_some()
    {
        var odd = new IntakeCompleted(Guid.NewGuid(), "local", Guid.NewGuid(), Guid.NewGuid(), "Other",
            [new ExtractedField("title", "x", 1)], [new SuggestedDeadline("x", new DateOnly(2027, 2, 1), "")], Now, IntakeOutcomes.NotRead);

        var completed = DocumentReadings.Outgoing(odd).ShouldHaveSingleItem().ShouldBeOfType<IntakeCompleted>();
        completed.Fields.ShouldBeEmpty();
        completed.SuggestedDeadlines.ShouldBeEmpty();
    }

    [Fact]
    public async Task The_phase_0_ping_goes_back_as_IntakeCompleted()
    {
        var messages = await Handler(new FakeFiles(_ => File), new NoKeyDocumentReader()).Handle(Request(link: null), TestContext.Current.CancellationToken);

        messages.ShouldHaveSingleItem().ShouldBeOfType<IntakeCompleted>().DocumentKind.ShouldBe(IntakeRequestedHandler.PingKind);
    }
}
