using System.Net;
using CoinOp.Contracts.Documents;
using CoinOp.Contracts.Intake;
using CoinOp.Contracts.Ledger;

namespace CoinOp.Intake.Worker.Tests;

// Retries (#52): the pure rules of which failures may pass on a later try, and what the API is told after the last one.
public sealed class IntakeFailuresTests
{
    private static readonly DateTimeOffset Now = new(2027, 1, 1, 12, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(null, true)]
    [InlineData(HttpStatusCode.RequestTimeout, true)]
    [InlineData(HttpStatusCode.TooManyRequests, true)]
    [InlineData(HttpStatusCode.InternalServerError, true)]
    [InlineData(HttpStatusCode.BadGateway, true)]
    [InlineData(HttpStatusCode.ServiceUnavailable, true)]
    [InlineData(HttpStatusCode.BadRequest, false)]
    [InlineData(HttpStatusCode.Unauthorized, false)]
    [InlineData(HttpStatusCode.UnsupportedMediaType, false)]
    public void A_fetch_may_pass_only_for_the_network_a_timeout_429_or_5xx(HttpStatusCode? status, bool transient)
    {
        var e = new HttpRequestException("made up", null, status);
        IntakeFailures.IsTransient(e).ShouldBe(transient);
        var failure = IntakeFailures.FetchFailure(e);
        (failure is not null).ShouldBe(transient);
        if (failure is null) return;
        failure.Reason.ShouldBe(IntakeFailures.FileUnavailable);
        failure.Cause.ShouldBe(status is { } s ? $"HTTP {(int)s}" : nameof(HttpRequestException));
        // Fixed wording: never the inner exception's message.
        failure.Message.ShouldNotContain("made up");
        failure.InnerException.ShouldBeNull();
    }

    [Fact]
    public void A_claude_call_that_timed_out_or_was_not_reached_may_pass_but_a_shutdown_or_a_bug_does_not()
    {
        var ct = TestContext.Current.CancellationToken;
        IntakeFailures.ClaudeFailure(new TaskCanceledException(), ct)!.Reason.ShouldBe(IntakeFailures.TookTooLong);
        IntakeFailures.ClaudeFailure(new HttpRequestException("down"), ct)!.Reason.ShouldBe(IntakeFailures.ClaudeUnavailable);
        IntakeFailures.ClaudeFailure(new InvalidOperationException("a bug"), ct).ShouldBeNull();
        IntakeFailures.ClaudeFailure(new HttpRequestException("bad", null, HttpStatusCode.BadRequest), ct).ShouldBeNull();

        using var stopping = new CancellationTokenSource();
        stopping.Cancel();
        IntakeFailures.ClaudeFailure(new TaskCanceledException(), stopping.Token).ShouldBeNull();
    }

    [Theory]
    [InlineData("2,10,30", new[] { 2.0, 10, 30 })]
    [InlineData(" 0.5, 1 ,1 ", new[] { 0.5, 1, 1 })]
    [InlineData("0", new[] { 0.0 })]
    [InlineData("", new[] { 2.0, 10, 30 })]
    [InlineData(null, new[] { 2.0, 10, 30 })]
    [InlineData("2,soon", new[] { 2.0, 10, 30 })]
    [InlineData("-1", new[] { 2.0, 10, 30 })]
    [InlineData("99999", new[] { 2.0, 10, 30 })]
    [InlineData("1,1,1,1,1,1,1,1,1,1,1", new[] { 2.0, 10, 30 })]
    public void The_cooldowns_are_a_comma_list_of_seconds_else_the_defaults(string? setting, double[] seconds)
    {
        IntakeFailures.Delays(setting).Select(d => d.TotalSeconds).ShouldBe(seconds);
    }

    [Fact]
    public void After_the_last_try_a_document_could_not_be_read_with_the_plain_reason()
    {
        var request = new IntakeRequested(Guid.NewGuid(), "local", Guid.NewGuid(), Guid.NewGuid(), "sample.pdf", "application/pdf", Now,
            "/api/documents/vault/x/read-file?token=t", Now.AddHours(1), "W9");

        var answer = IntakeFailures.GiveUp(request, IntakeFailures.ClaudeUnavailable, Now).ShouldBeOfType<IntakeCompleted>();

        answer.RequestId.ShouldBe(request.RequestId);
        answer.DocumentId.ShouldBe(request.DocumentId);
        answer.Outcome.ShouldBe(IntakeOutcomes.NotRead);
        answer.Note.ShouldBe(IntakeFailures.ClaudeUnavailable);
        answer.Fields.ShouldBeEmpty();
        answer.SuggestedDeadlines.ShouldBeEmpty();
        IntakeFailures.IdOf(request).ShouldBe(request.DocumentId);
    }

    [Fact]
    public void After_the_last_try_a_receipt_needs_manual_entry_and_a_statement_is_unreadable()
    {
        var receipt = new ReceiptReceived(Guid.NewGuid(), "local", Guid.NewGuid(), "receipts/x", "lunch.jpg", "image/jpeg", 2, "Upload", Now,
            "/api/receipts/x/file?token=t");
        var read = IntakeFailures.GiveUp(receipt, IntakeFailures.FileUnavailable, Now).ShouldBeOfType<ReceiptRead>();
        read.ReceiptId.ShouldBe(receipt.ReceiptId);
        read.Outcome.ShouldBe(ReceiptRead.NeedsManualEntry);
        read.Note.ShouldBe(IntakeFailures.FileUnavailable);

        var statement = new StatementPdfReceived(Guid.NewGuid(), "local", Guid.NewGuid(), Guid.NewGuid(), "Checking", "statement.pdf", 2, Now,
            "/api/statements/x/file?token=t");
        var rows = IntakeFailures.GiveUp(statement, IntakeFailures.ClaudeUnavailable, Now).ShouldBeOfType<StatementPdfRead>();
        rows.StatementId.ShouldBe(statement.StatementId);
        rows.Outcome.ShouldBe(StatementPdfRead.Unreadable);
        rows.Rows.ShouldBeEmpty();
    }

    [Fact]
    public void The_ping_and_anything_else_get_no_answer()
    {
        var ping = new IntakeRequested(Guid.NewGuid(), "local", Guid.NewGuid(), Guid.NewGuid(), "ping.txt", "text/plain", Now);
        IntakeFailures.GiveUp(ping, IntakeFailures.WentWrong, Now).ShouldBeNull();
        IntakeFailures.GiveUp("something else", IntakeFailures.WentWrong, Now).ShouldBeNull();
        IntakeFailures.GiveUp(null, IntakeFailures.WentWrong, Now).ShouldBeNull();
    }
}
