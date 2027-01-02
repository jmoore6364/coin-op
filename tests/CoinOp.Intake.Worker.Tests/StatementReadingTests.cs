using CoinOp.Contracts.Ledger;
using CoinOp.Intake.Worker.Statements;
using Microsoft.Extensions.Logging.Abstractions;

namespace CoinOp.Intake.Worker.Tests;

// PDF-only statements (#21): the worker's pure rules and its handler, with a fake reader. Never calls the Claude API.
public sealed class StatementReadingTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 25, 18, 0, 0, TimeSpan.Zero);

    private static StatementPdfReceived Statement(string name = "statement.pdf", string kind = "Checking") =>
        new(Guid.NewGuid(), "local", Guid.NewGuid(), Guid.NewGuid(), kind, name, 10, Now, "/api/documents/statement-pdfs/x/read-file?token=t");

    [Fact]
    public void Read_rows_are_checked_and_masked()
    {
        var statement = Statement();
        var read = StatementReadings.ToMessage(statement, new StatementReading(StatementPdfRead.Read,
        [
            new("2026-11-03", "  Sample\nGrocery ", -4215),
            new("2026-11-09", "Transfer to 99990000123456", -25000),
            new("2026-11-15", "Sample Payroll", 180000),
        ], "Page 3 was faint; account 4111 1111 1111 1111"), Now);

        read.StatementId.ShouldBe(statement.StatementId);
        read.TenantId.ShouldBe("local");
        read.EntityId.ShouldBe(statement.EntityId);
        read.AccountId.ShouldBe(statement.AccountId);
        read.Outcome.ShouldBe(StatementPdfRead.Read);
        read.Rows.ShouldBe(
        [
            new StatementPdfRow(new DateOnly(2026, 11, 3), "Sample Grocery", -4215),
            new StatementPdfRow(new DateOnly(2026, 11, 9), "Transfer to ••••••••••3456", -25000),
            new StatementPdfRow(new DateOnly(2026, 11, 15), "Sample Payroll", 180000),
        ]);
        read.Note.ShouldBe("Page 3 was faint; account •••• •••• •••• 1111");
        read.Dropped.ShouldBe(0);
        read.ReadAt.ShouldBe(Now);
    }

    [Fact]
    public void Rows_that_cannot_be_right_are_left_out_and_counted()
    {
        var read = StatementReadings.ToMessage(Statement(), new StatementReading(StatementPdfRead.Read,
        [
            new("2026-11-03", "Kept", -100),
            new("2027-03-01", "In the future", -100),
            new("11/03", "No year", -100),
            new("2026-11-04", "No amount", null),
            new("2026-11-05", "Zero", 0),
            new("2026-11-06", "Too large", StatementReadings.MaxAmountCents + 1),
            new("2026-11-07", null, 500),
        ], null), Now);

        read.Outcome.ShouldBe(StatementPdfRead.Read);
        read.Rows.Select(r => r.Description).ShouldBe(["Kept", "(no description)"]);
        read.Dropped.ShouldBe(5);
        read.Note.ShouldBeNull();
    }

    [Fact]
    public void No_rows_is_unreadable()
    {
        var read = StatementReadings.ToMessage(Statement(), new StatementReading(StatementPdfRead.Read, [new(null, "x", null)], null), Now);

        read.Outcome.ShouldBe(StatementPdfRead.Unreadable);
        read.Rows.ShouldBeEmpty();
        read.Dropped.ShouldBe(1);
        read.Note.ShouldBe("No rows could be read from this PDF.");
    }

    [Fact]
    public void Not_set_up_stays_not_set_up()
    {
        var read = StatementReadings.ToMessage(Statement(), new StatementReading(StatementPdfRead.NotSetUp, [new("2026-11-03", "x", -1)], NoKeyStatementReader.Note), Now);

        read.Outcome.ShouldBe(StatementPdfRead.NotSetUp);
        read.Rows.ShouldBeEmpty();
        read.Note.ShouldBe(NoKeyStatementReader.Note);
    }

    [Fact]
    public void Parses_the_structured_reply()
    {
        var reading = ClaudeStatementReader.Parse("""
            {"rows":[{"date":"2026-11-03","description":"Sample Grocery","amountCents":-4215},{"date":"2026-11-15","description":"Deposit","amountCents":180000}],"note":null}
            """).ShouldNotBeNull();
        reading.Outcome.ShouldBe(StatementPdfRead.Read);
        reading.Rows.ShouldBe([new("2026-11-03", "Sample Grocery", -4215), new("2026-11-15", "Deposit", 180000)]);
        reading.Note.ShouldBeNull();

        var empty = ClaudeStatementReader.Parse("""{"rows":[],"note":"Scanned pages only"}""")!;
        empty.Rows.ShouldBeEmpty();
        empty.Note.ShouldBe("Scanned pages only");

        ClaudeStatementReader.Parse("not json").ShouldBeNull();
        ClaudeStatementReader.Parse("""{"note":null}""").ShouldBeNull();
    }

    [Fact]
    public async Task A_pdf_too_big_is_unreadable_without_calling_the_api()
    {
        // A made-up key: this path returns before any request is made.
        var reader = new ClaudeStatementReader(new Anthropic.AnthropicClient { ApiKey = "test-not-a-key" }, new StatementReadingOptions(),
            NullLogger<ClaudeStatementReader>.Instance);

        var reading = await reader.ReadAsync(new StatementFile("big.pdf", "Checking", new byte[ClaudeStatementReader.MaxPdfBytes + 1]),
            TestContext.Current.CancellationToken);

        reading.Outcome.ShouldBe(StatementPdfRead.Unreadable);
        reading.Note.ShouldBe("This PDF is too big to read automatically (10 MB at most).");
    }

    [Fact]
    public async Task The_handler_fetches_the_file_reads_it_and_sends_a_masked_result()
    {
        var files = new FakeFiles(new StatementFile("statement.pdf", "CreditCard", [7, 7]));
        var reader = new FakeReader(new StatementReading(StatementPdfRead.Read, [new("2026-12-02", "Card 4111111111111111 fee", -3500)], null));
        var handler = new StatementPdfReceivedHandler(files, reader, new FixedClock(Now), NullLogger<StatementPdfReceivedHandler>.Instance);
        var statement = Statement(kind: "CreditCard");

        var read = await handler.Handle(statement, TestContext.Current.CancellationToken);

        files.Asked.ShouldBe([statement.ReadLink]);
        reader.Read.Single().Content.ShouldBe(new byte[] { 7, 7 });
        reader.Read.Single().AccountKind.ShouldBe("CreditCard");
        read.Outcome.ShouldBe(StatementPdfRead.Read);
        read.Rows.Single().Description.ShouldBe("Card ••••••••••••1111 fee");
    }

    [Fact]
    public async Task A_link_that_ran_out_is_unreadable()
    {
        var reader = new FakeReader(StatementReading.Unreadable("never"));
        var handler = new StatementPdfReceivedHandler(new FakeFiles(null), reader, new FixedClock(Now), NullLogger<StatementPdfReceivedHandler>.Instance);

        var read = await handler.Handle(Statement(), TestContext.Current.CancellationToken);

        read.Outcome.ShouldBe(StatementPdfRead.Unreadable);
        read.Note.ShouldBe("The file link ran out before the statement was read. Use Read again.");
        reader.Read.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_timeout_is_tried_again_but_shutting_down_still_cancels()
    {
        var handler = new StatementPdfReceivedHandler(new TimingOutFiles(), new FakeReader(StatementReading.Unreadable("never")),
            new FixedClock(Now), NullLogger<StatementPdfReceivedHandler>.Instance);

        // #52: Wolverine tries it again, and tells the API only after the last try.
        var e = await Should.ThrowAsync<IntakeUnavailableException>(() => handler.Handle(Statement(), TestContext.Current.CancellationToken));
        e.Reason.ShouldBe(IntakeFailures.TookTooLong);

        using var stopping = new CancellationTokenSource();
        await stopping.CancelAsync();
        await Should.ThrowAsync<TaskCanceledException>(() => handler.Handle(Statement(), stopping.Token));
    }

    [Fact]
    public async Task Without_an_api_key_pdf_reading_is_not_set_up()
    {
        var handler = new StatementPdfReceivedHandler(new FakeFiles(new StatementFile("a.pdf", "Checking", [1])), new NoKeyStatementReader(),
            new FixedClock(Now), NullLogger<StatementPdfReceivedHandler>.Instance);

        var read = await handler.Handle(Statement(), TestContext.Current.CancellationToken);

        read.Outcome.ShouldBe(StatementPdfRead.NotSetUp);
        read.Note.ShouldBe(NoKeyStatementReader.Note);
    }

    [Fact]
    public async Task The_sample_reader_makes_up_rows_from_last_month()
    {
        var reader = new SampleStatementReader(new FixedClock(Now));

        var rows = (await reader.ReadAsync(new StatementFile("sample.pdf", "Checking", [1]), TestContext.Current.CancellationToken)).Rows;
        rows.Count.ShouldBe(3);
        rows.ShouldAllBe(r => r.Date!.StartsWith("2026-11-"));

        (await reader.ReadAsync(new StatementFile("unreadable.pdf", "Checking", [1]), TestContext.Current.CancellationToken)).Outcome
            .ShouldBe(StatementPdfRead.Unreadable);
        (await reader.ReadAsync(new StatementFile("not-set-up.pdf", "Checking", [1]), TestContext.Current.CancellationToken)).Outcome
            .ShouldBe(StatementPdfRead.NotSetUp);
    }

    private sealed class FakeFiles(StatementFile? file) : IStatementFileSource
    {
        public List<string> Asked { get; } = [];

        public Task<StatementFile?> FetchAsync(StatementPdfReceived statement, CancellationToken ct)
        {
            Asked.Add(statement.ReadLink);
            return Task.FromResult(file);
        }
    }

    /// <summary>Times out like HttpClient does: a TaskCanceledException that is not the caller's token.</summary>
    private sealed class TimingOutFiles : IStatementFileSource
    {
        public Task<StatementFile?> FetchAsync(StatementPdfReceived statement, CancellationToken ct) =>
            Task.FromException<StatementFile?>(new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout.", new TimeoutException(), ct));
    }

    private sealed class FakeReader(StatementReading reading) : IStatementReader
    {
        public List<StatementFile> Read { get; } = [];

        public Task<StatementReading> ReadAsync(StatementFile file, CancellationToken ct)
        {
            Read.Add(file);
            return Task.FromResult(reading);
        }
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    }
}
