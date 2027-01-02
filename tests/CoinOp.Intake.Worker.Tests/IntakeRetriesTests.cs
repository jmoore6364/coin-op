using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using Anthropic;
using CoinOp.Contracts.Intake;
using CoinOp.Intake.Worker.Documents;
using CoinOp.Intake.Worker.Receipts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Wolverine;
using Wolverine.Tracking;

namespace CoinOp.Intake.Worker.Tests;

// Retries, the dead-letter queue and tracing (#52), through a real Wolverine host with in-memory queues and the worker's own
// failure policy. The reader is a fake, or the real Claude reader over a fake HTTP handler: never a call to the Claude API.
public sealed class IntakeRetriesTests
{
    private const string Delays = "0.01,0.01,0.01";
    private static readonly DateTimeOffset Now = new(2027, 1, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly DocumentFile File = new("sample.pdf", "application/pdf", "%PDF-1.4 made up"u8.ToArray());

    private static IntakeRequested Request() =>
        new(Guid.NewGuid(), "local", Guid.NewGuid(), Guid.NewGuid(), "sample.pdf", "application/pdf", Now,
            "/api/documents/vault/x/read-file?token=t", DateTimeOffset.UtcNow.AddHours(1), "W9");

    private static readonly DocumentReading Read = new(IntakeDocumentKinds.W9, [new ExtractedField("name", "Owner", 0.9)], [], null, 0.9);

    [Fact]
    public async Task A_reader_that_fails_for_now_is_tried_again_until_it_reads()
    {
        var reader = new FlakyReader(failures: 2, Read);
        using var host = await Start(new Files(_ => File), reader);

        var tracked = await Send(host, Request());

        reader.Calls.ShouldBe(3);
        tracked.MovedToErrorQueue.Envelopes().ShouldBeEmpty();
        tracked.Sent.MessagesOf<DocumentClassified>().Single().DocumentKind.ShouldBe(IntakeDocumentKinds.W9);
        tracked.Sent.MessagesOf<IntakeCompleted>().ShouldBeEmpty();
    }

    [Fact]
    public async Task A_reader_that_always_fails_is_dead_lettered_after_the_last_try_and_the_api_is_told_why()
    {
        var reader = new FlakyReader(failures: int.MaxValue, Read);
        using var host = await Start(new Files(_ => File), reader);
        var request = Request();

        var tracked = await Send(host, request, givesUp: true);

        // The first try and one retry per cooldown.
        reader.Calls.ShouldBe(4);
        tracked.MovedToErrorQueue.SingleMessage<IntakeRequested>().RequestId.ShouldBe(request.RequestId);
        var answer = tracked.Sent.MessagesOf<IntakeCompleted>().Single();
        answer.RequestId.ShouldBe(request.RequestId);
        answer.Outcome.ShouldBe(IntakeOutcomes.NotRead);
        answer.Note.ShouldBe(IntakeFailures.ClaudeUnavailable);
        answer.Fields.ShouldBeEmpty();
        tracked.Sent.MessagesOf<DocumentClassified>().ShouldBeEmpty();
    }

    [Fact]
    public async Task A_file_the_api_cannot_serve_for_now_is_tried_again_too()
    {
        var calls = 0;
        var files = new Files(_ => ++calls <= 1 ? throw new HttpRequestException("busy", null, HttpStatusCode.ServiceUnavailable) : File);
        using var host = await Start(files, new FlakyReader(0, Read));

        var tracked = await Send(host, Request());

        calls.ShouldBe(2);
        tracked.Sent.MessagesOf<DocumentClassified>().ShouldHaveSingleItem();
    }

    [Fact]
    public async Task A_permanent_failure_is_answered_at_once_without_a_retry()
    {
        // A file the API refuses for good, and a file the reader cannot read: no retry, no dead letter.
        var files = new Files(_ => throw new HttpRequestException("bad", null, HttpStatusCode.BadRequest));
        var reader = new FlakyReader(0, Read);
        using var host = await Start(files, reader);

        var tracked = await Send(host, Request());

        files.Calls.ShouldBe(1);
        reader.Calls.ShouldBe(0);
        tracked.MovedToErrorQueue.Envelopes().ShouldBeEmpty();
        tracked.Sent.MessagesOf<IntakeCompleted>().Single().Note.ShouldBe("The document file could not be fetched. Use Read again.");

        var unreadable = new FlakyReader(0, DocumentReading.Nothing("This file type cannot be read automatically."));
        using var second = await Start(new Files(_ => File), unreadable);
        var answered = await Send(second, Request());
        unreadable.Calls.ShouldBe(1);
        answered.MovedToErrorQueue.Envelopes().ShouldBeEmpty();
        answered.Sent.MessagesOf<IntakeCompleted>().Single().Outcome.ShouldBe(IntakeOutcomes.NotRead);
    }

    [Fact]
    public async Task A_bug_is_dead_lettered_at_once_and_the_api_is_told()
    {
        var reader = new BrokenReader();
        using var host = await Start(new Files(_ => File), reader);

        var tracked = await Send(host, Request(), givesUp: true);

        reader.Calls.ShouldBe(1);
        tracked.MovedToErrorQueue.SingleMessage<IntakeRequested>();
        tracked.Sent.MessagesOf<IntakeCompleted>().Single().Note.ShouldBe(IntakeFailures.WentWrong);
    }

    [Fact]
    public async Task A_personal_id_is_never_read_or_retried()
    {
        var reader = new FlakyReader(int.MaxValue, Read);
        var files = new Files(_ => File);
        using var host = await Start(files, reader);

        var tracked = await Send(host, Request() with { DeclaredType = "Passport" });

        files.Calls.ShouldBe(0);
        reader.Calls.ShouldBe(0);
        tracked.MovedToErrorQueue.Envelopes().ShouldBeEmpty();
        tracked.Sent.MessagesOf<IntakeCompleted>().Single().Outcome.ShouldBe(IntakeOutcomes.Skipped);
    }

    [Fact]
    public async Task The_sample_reader_acts_out_an_outage_once_per_document()
    {
        var reader = new SampleDocumentReader(TimeProvider.System);
        var request = Request();
        var outage = File with { FileName = "sample-outage-w9.pdf" };
        var ct = TestContext.Current.CancellationToken;

        (await Should.ThrowAsync<IntakeUnavailableException>(() => reader.ReadAsync(outage, request, ct))).Reason.ShouldBe(IntakeFailures.ClaudeUnavailable);
        // Every try of that first request fails...
        await Should.ThrowAsync<IntakeUnavailableException>(() => reader.ReadAsync(outage, request, ct));
        // ... and Read again (a new request) reads it.
        (await reader.ReadAsync(outage, request with { RequestId = Guid.NewGuid() }, ct)).DocumentKind.ShouldBe(IntakeDocumentKinds.W9);
    }

    [Fact]
    public async Task The_claude_api_answering_429_then_reading_is_tried_again_and_each_call_has_a_span_with_the_model_and_tokens_only()
    {
        var api = new FakeClaudeApi(
            Error(HttpStatusCode.TooManyRequests, "rate_limit_error"),
            Message("""{"kind":"W9","confidence":0.9,"note":null}""", 120, 8),
            Message("""{"name":{"value":"Owner","confidence":0.9},"note":null}""", 300, 40));
        var reader = ClaudeReader(api);
        using var spans = new Spans();
        using var host = await Start(new Files(_ => File), reader);

        // The upload's trace, as if it came from the API: the message carries it to the worker and back.
        using var upload = Spans.Source.StartActivity("upload")!;
        var tracked = await Send(host, Request());
        upload.Stop();

        api.Calls.ShouldBe(3);
        tracked.Sent.MessagesOf<DocumentClassified>().ShouldHaveSingleItem();
        var calls = spans.In(upload.TraceId).Where(a => a.Source.Name == IntakeTelemetry.SourceName).ToList();
        calls.Select(a => a.OperationName).ShouldBe(["claude classify", "claude classify", "claude read-document"]);
        calls[0].Status.ShouldBe(ActivityStatusCode.Error);
        calls[0].GetTagItem(IntakeTelemetry.ErrorTypeTag).ShouldBe("AnthropicRateLimitException");
        var read = calls[2];
        read.GetTagItem(IntakeTelemetry.ModelTag).ShouldBe("claude-opus-5-5");
        read.GetTagItem(IntakeTelemetry.InputTokensTag).ShouldBe(300L);
        read.GetTagItem(IntakeTelemetry.OutputTokensTag).ShouldBe(40L);
        // Nothing the document or the reply says, and no prompt: only these tags.
        read.TagObjects.Select(t => t.Key).Order().ShouldBe(new[]
        {
            "gen_ai.operation.name", IntakeTelemetry.ModelTag, IntakeTelemetry.ResponseModelTag, "gen_ai.system",
            IntakeTelemetry.InputTokensTag, IntakeTelemetry.OutputTokensTag, IntakeTelemetry.StepTag,
        }.Order());
        read.TagObjects.Select(t => t.Value?.ToString() ?? "").ShouldNotContain(v => v.Contains("Owner"));
    }

    [Fact]
    public async Task One_trace_runs_from_the_upload_through_the_message_and_the_claude_calls_to_the_answer()
    {
        var api = new FakeClaudeApi(
            Message("""{"kind":"W9","confidence":0.9,"note":null}""", 120, 8),
            Message("""{"name":{"value":"Owner","confidence":0.9},"note":null}""", 300, 40));
        using var spans = new Spans();
        using var host = await Start(new Files(_ => File), ClaudeReader(api));

        using var upload = Spans.Source.StartActivity("upload")!;
        var tracked = await Send(host, Request());
        upload.Stop();

        var trace = spans.In(upload.TraceId).ToList();
        // Wolverine's spans for receiving and handling the request, and the two Claude calls, all in the upload's trace.
        trace.ShouldContain(a => a.Source.Name == "Wolverine");
        trace.Count(a => a.Source.Name == IntakeTelemetry.SourceName).ShouldBe(2);
        // The answer carries the same trace back to the API.
        var answer = tracked.Sent.Envelopes().Single(e => e.Message is DocumentClassified);
        answer.ParentId.ShouldNotBeNull();
        ActivityContext.Parse(answer.ParentId!, null).TraceId.ShouldBe(upload.TraceId);
    }

    [Fact]
    public async Task A_statement_is_classified_then_its_summary_is_read_with_the_coins_note()
    {
        var api = new FakeClaudeApi(
            Message("""{"kind":"BankStatement","confidence":0.9,"note":null}""", 120, 8),
            Message("""{"issuer":{"value":"Sample Bank","confidence":0.9},"periodStart":{"value":"2026-11-01","confidence":0.9},"periodEnd":{"value":"2026-11-30","confidence":0.9},"closingBalanceCents":{"value":883125,"confidence":0.8},"note":null}""", 300, 40));

        var reading = await ClaudeReader(api).ReadAsync(File, Request(), TestContext.Current.CancellationToken);

        api.Calls.ShouldBe(2);
        reading.DocumentKind.ShouldBe(IntakeDocumentKinds.BankStatement);
        reading.Fields.Select(f => f.Name).ShouldBe(["issuer", "periodStart", "periodEnd", "closingBalanceCents"]);
        reading.Note.ShouldBe(ClaudeDocumentReader.StatementNote);
    }

    [Fact]
    public async Task The_claude_api_turning_a_request_down_is_not_tried_again()
    {
        var api = new FakeClaudeApi(Error(HttpStatusCode.BadRequest, "invalid_request_error"));

        var reading = await ClaudeReader(api).ReadAsync(File, Request(), TestContext.Current.CancellationToken);

        api.Calls.ShouldBe(1);
        reading.DocumentKind.ShouldBe(IntakeDocumentKinds.Unknown);
        reading.Note.ShouldBe("The Claude API turned the request down. Fill in the details by hand.");
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests, "rate_limit_error")]
    [InlineData(HttpStatusCode.InternalServerError, "api_error")]
    [InlineData((HttpStatusCode)529, "overloaded_error")]
    public async Task The_claude_api_busy_is_thrown_to_be_tried_again(HttpStatusCode status, string type)
    {
        var api = new FakeClaudeApi(Error(status, type));

        var e = await Should.ThrowAsync<IntakeUnavailableException>(() => ClaudeReader(api).ReadAsync(File, Request(), TestContext.Current.CancellationToken));

        e.Reason.ShouldBe(IntakeFailures.ClaudeUnavailable);
    }

    // --- The host ---

    private static async Task<IHost> Start(IDocumentFileSource files, IDocumentReader reader) =>
        await Host.CreateDefaultBuilder()
            .ConfigureLogging(l => l.ClearProviders())
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery().IncludeType<IntakeRequestedHandler>().IncludeType(typeof(Results));
                opts.Services.AddSingleton(files);
                opts.Services.AddSingleton(reader);
                opts.Services.AddSingleton(TimeProvider.System);
                IntakeFailurePolicies.Apply(opts, new IntakeRetryOptions { DelaysSeconds = Delays });
                opts.PublishMessage<IntakeRequested>().ToLocalQueue("requests");
                // Stand-ins for the results queue (the API's side): they are only tracked.
                opts.PublishMessage<IntakeCompleted>().ToLocalQueue("results");
                opts.PublishMessage<DocumentClassified>().ToLocalQueue("results");
                opts.PublishMessage<DeadlineSuggested>().ToLocalQueue("results");
            })
            .StartAsync(TestContext.Current.CancellationToken);

    /// <summary>Sends the request and waits until it is handled and, when the worker gave up on it, until the answer is in.</summary>
    private static Task<ITrackedSession> Send(IHost host, IntakeRequested request, bool givesUp = false)
    {
        var session = host.TrackActivity().DoNotAssertOnExceptionsDetected().Timeout(TimeSpan.FromSeconds(30));
        // The answer after the last try is sent once the message is dead-lettered: wait for it too.
        if (givesUp) session = session.WaitForMessageToBeReceivedAt<IntakeCompleted>(host);
        return session.SendMessageAndWaitAsync(request);
    }

    private static ClaudeDocumentReader ClaudeReader(FakeClaudeApi api) =>
        new(new AnthropicClient { ApiKey = "test-not-a-key", HttpClient = new HttpClient(api), MaxRetries = 0, OpenTelemetry = false },
            new DocumentReadingOptions { Model = "claude-opus-5-5" }, new NoKeyReceiptReader(), TimeProvider.System,
            NullLogger<ClaudeDocumentReader>.Instance);

    // --- Fakes ---

    /// <summary>Takes the answers in, as the API would.</summary>
    public static class Results
    {
        public static void Handle(IntakeCompleted _) { }
        public static void Handle(DocumentClassified _) { }
        public static void Handle(DeadlineSuggested _) { }
    }

    private sealed class Files(Func<IntakeRequested, DocumentFile?> fetch) : IDocumentFileSource
    {
        public int Calls { get; private set; }
        public Task<DocumentFile?> FetchAsync(IntakeRequested request, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(fetch(request));
        }
    }

    /// <summary>Fails for now the first <paramref name="failures"/> times, then reads.</summary>
    private sealed class FlakyReader(int failures, DocumentReading reading) : IDocumentReader
    {
        private int _calls;
        public int Calls => _calls;
        public Task<DocumentReading> ReadAsync(DocumentFile file, IntakeRequested request, CancellationToken ct) =>
            Interlocked.Increment(ref _calls) <= failures
                ? throw new IntakeUnavailableException(IntakeFailures.ClaudeUnavailable, "Fake")
                : Task.FromResult(reading);
    }

    private sealed class BrokenReader : IDocumentReader
    {
        public int Calls { get; private set; }
        public Task<DocumentReading> ReadAsync(DocumentFile file, IntakeRequested request, CancellationToken ct)
        {
            Calls++;
            throw new InvalidOperationException("A made-up bug.");
        }
    }

    /// <summary>Answers each Claude API call with the next made-up response. Nothing leaves the test.</summary>
    private sealed class FakeClaudeApi(params Func<HttpResponseMessage>[] responses) : HttpMessageHandler
    {
        private int _calls;
        public int Calls => _calls;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var i = Interlocked.Increment(ref _calls) - 1;
            return Task.FromResult(i < responses.Length ? responses[i]() : Error(HttpStatusCode.InternalServerError, "api_error")());
        }
    }

    private static Func<HttpResponseMessage> Message(string json, long inputTokens, long outputTokens) => () => Json(HttpStatusCode.OK, new
    {
        id = "msg_made_up",
        type = "message",
        role = "assistant",
        model = "claude-opus-5-5",
        content = new[] { new { type = "text", text = json } },
        stop_reason = "end_turn",
        stop_sequence = (string?)null,
        usage = new { input_tokens = inputTokens, output_tokens = outputTokens },
    });

    private static Func<HttpResponseMessage> Error(HttpStatusCode status, string type) =>
        () => Json(status, new { type = "error", error = new { type, message = "Made up." } });

    private static HttpResponseMessage Json(HttpStatusCode status, object body) => new(status)
    {
        Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"),
    };

    /// <summary>Collects the spans of Wolverine and the Claude calls, as the Aspire dashboard's exporter would.</summary>
    private sealed class Spans : IDisposable
    {
        private const string UploadSource = "CoinOp.Intake.Worker.Tests.Upload";

        /// <summary>Stands in for the API's upload span.</summary>
        public static readonly ActivitySource Source = new(UploadSource);

        private readonly ConcurrentQueue<Activity> _stopped = new();
        private readonly ActivityListener _listener;

        public Spans()
        {
            _listener = new ActivityListener
            {
                ShouldListenTo = s => s.Name is "Wolverine" or IntakeTelemetry.SourceName or UploadSource,
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
                ActivityStopped = _stopped.Enqueue,
            };
            ActivitySource.AddActivityListener(_listener);
        }

        public IEnumerable<Activity> In(ActivityTraceId trace) => _stopped.Where(a => a.TraceId == trace);

        public void Dispose() => _listener.Dispose();
    }
}
