using System.Globalization;
using System.Net;
using Anthropic.Exceptions;
using CoinOp.Contracts.Documents;
using CoinOp.Contracts.Intake;
using CoinOp.Contracts.Ledger;
using CoinOp.Intake.Worker.Documents;
using CoinOp.Intake.Worker.Receipts;
using CoinOp.Intake.Worker.Statements;
using Wolverine;
using Wolverine.ErrorHandling;
using Wolverine.Runtime;

namespace CoinOp.Intake.Worker;

/// <summary>
/// A failure that may pass if the message is handled again a little later (#52): the Claude API answered 429 or 5xx or could
/// not be reached, or the file could not be fetched from the API for the same reasons, or a call timed out. Wolverine retries
/// the message with a cooldown (<see cref="IntakeFailurePolicies"/>); after the last try it goes to the dead-letter queue and
/// the API is told it could not be read, with <see cref="Reason"/>. The message is fixed wording and the type of what went
/// wrong only, never an exception message (it could carry request details) and never what a document says.
/// </summary>
public sealed class IntakeUnavailableException(string reason, string cause)
    : Exception($"Intake could not go on for now ({cause}).")
{
    /// <summary>What the owner is told if every try fails, in plain words.</summary>
    public string Reason { get; } = reason;

    /// <summary>The type of what went wrong (such as AnthropicRateLimitException or HTTP 503), for the logs.</summary>
    public string Cause { get; } = cause;
}

/// <summary>The pure rules of retries (#52): which failures pass on their own, and what is sent back after the last try.</summary>
public static class IntakeFailures
{
    public const string ClaudeUnavailable =
        "The Claude API was busy or could not be reached, even after several tries. Use Read again.";
    public const string FileUnavailable = "The file could not be fetched, even after several tries. Use Read again.";
    public const string TookTooLong = "Reading took too long, even after several tries. Use Read again.";
    public const string WentWrong = "Something went wrong while reading it. Use Read again.";

    /// <summary>
    /// Whether a failed fetch may pass on a later try: no answer at all (the network), a timeout (408), too many requests (429)
    /// or a server error (5xx). Any other status (a bad request, say) will not get better.
    /// </summary>
    public static bool IsTransient(HttpRequestException e) => e.StatusCode is null or HttpStatusCode.RequestTimeout
        or HttpStatusCode.TooManyRequests or >= HttpStatusCode.InternalServerError;

    /// <summary>
    /// Whether a Claude API failure may pass on a later try: rate limited (429), overloaded or another server error (5xx),
    /// a timeout, or the API not reached. A refusal, a bad request or a bad key will not get better.
    /// </summary>
    public static bool IsTransientClaude(Exception e) => e is AnthropicRateLimitException or Anthropic5xxException
        or AnthropicIOException or AnthropicRequestTimeoutException or HttpRequestException { StatusCode: null };

    /// <summary>
    /// The exception that makes Wolverine retry a Claude API call that failed for now; null when it will not pass. A
    /// cancellation while <paramref name="ct"/> is not cancelled is a timeout, which may pass too.
    /// </summary>
    public static IntakeUnavailableException? ClaudeFailure(Exception e, CancellationToken ct) =>
        e is OperationCanceledException && !ct.IsCancellationRequested ? Timeout()
        : IsTransientClaude(e) ? new IntakeUnavailableException(ClaudeUnavailable, e.GetType().Name)
        : null;

    /// <summary>The exception that makes Wolverine retry a file fetch that failed for now; null when it will not pass.</summary>
    public static IntakeUnavailableException? FetchFailure(HttpRequestException e) =>
        IsTransient(e)
            ? new IntakeUnavailableException(FileUnavailable, e.StatusCode is { } status ? $"HTTP {(int)status}" : e.GetType().Name)
            : null;

    /// <summary>The exception that makes Wolverine retry a fetch or read that timed out.</summary>
    public static IntakeUnavailableException Timeout() => new(TookTooLong, nameof(TimeoutException));

    /// <summary>The cooldowns between tries, from a comma list of seconds ("2,10,30"); the defaults when it is empty or bad.</summary>
    public static TimeSpan[] Delays(string? seconds)
    {
        var parsed = (seconds ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(s => double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && v >= 0 && v <= 3600 ? v : (double?)null)
            .ToList();
        if (parsed.Count == 0 || parsed.Any(v => v is null) || parsed.Count > 10)
            return IntakeRetryOptions.DefaultDelays;
        return [.. parsed.Select(v => TimeSpan.FromSeconds(v!.Value))];
    }

    /// <summary>
    /// What the API is told after the last try (#52), so the document, receipt or statement shows "Couldn't read" with
    /// <paramref name="reason"/> and can be read again, instead of waiting for ever. Null for the Phase 0 ping and for any
    /// other message: there is nothing to tell.
    /// </summary>
    public static object? GiveUp(object? message, string reason, DateTimeOffset now) => message switch
    {
        IntakeRequested { ReadLink: not null } request => DocumentReadings.NotRead(request, IntakeOutcomes.NotRead, reason, now),
        ReceiptReceived receipt => ReceiptReadings.ToMessage(receipt, ReceiptReading.Manual(reason), now),
        StatementPdfReceived statement => StatementReadings.ToMessage(statement, StatementReading.Unreadable(reason), now),
        _ => null,
    };

    /// <summary>The id to log for a message: ids only, never a file name or what it says.</summary>
    public static Guid? IdOf(object? message) => message switch
    {
        IntakeRequested request => request.DocumentId,
        ReceiptReceived receipt => receipt.ReceiptId,
        StatementPdfReceived statement => statement.StatementId,
        _ => null,
    };
}

/// <summary>Settings under CoinOp:Intake:Retries (#52).</summary>
public sealed class IntakeRetryOptions
{
    public const string Section = "CoinOp:Intake:Retries";

    public static readonly TimeSpan[] DefaultDelays = [TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30)];

    /// <summary>The cooldowns before each retry, in seconds: as many retries as there are numbers. Previews use shorter ones.</summary>
    public string DelaysSeconds { get; set; } = "2,10,30";
}

/// <summary>
/// The worker's failure policy (#52). A failure that may pass (<see cref="IntakeUnavailableException"/>) is retried with a
/// cooldown after each try; after the last one the message moves to the dead-letter queue (with RabbitMQ, Wolverine's
/// native <c>wolverine-dead-letter-queue</c>) and the API gets the not-read answer from <see cref="IntakeFailures.GiveUp"/>.
/// Anything else that escapes a handler (a bug) is not retried: it goes to the dead-letter queue at once, and the API is told
/// too. Permanent failures (a file type that cannot be read, a refusal, a personal ID) never get here: the handlers answer
/// them straight away. Logs carry the message type, its id, the try count and the failure type only.
/// </summary>
public static class IntakeFailurePolicies
{
    public static void Apply(WolverineOptions opts, IntakeRetryOptions options)
    {
        opts.Policies.OnException<IntakeUnavailableException>()
            .RetryWithCooldown(IntakeFailures.Delays(options.DelaysSeconds))
            .Then.MoveToErrorQueue()
            .And((runtime, lifecycle, e) => TellTheApi(runtime, lifecycle, e, ((IntakeUnavailableException)e).Reason), "Tell the API it could not be read");

        // A worker shutting down cancels what it is doing: that message is simply received again later.
        opts.Policies.OnException(e => e is not OperationCanceledException and not IntakeUnavailableException)
            .MoveToErrorQueue()
            .And((runtime, lifecycle, e) => TellTheApi(runtime, lifecycle, e, IntakeFailures.WentWrong), "Tell the API it could not be read");
    }

    private static async ValueTask TellTheApi(IWolverineRuntime runtime, IEnvelopeLifecycle lifecycle, Exception e, string reason)
    {
        var envelope = lifecycle.Envelope;
        var message = envelope?.Message;
        var logger = runtime.LoggerFactory.CreateLogger(typeof(IntakeFailurePolicies));
        logger.LogWarning("Gave up on {MessageType} {Id} after {Attempts} tries: {Cause}",
            message?.GetType().Name, IntakeFailures.IdOf(message), envelope?.Attempts,
            e is IntakeUnavailableException unavailable ? unavailable.Cause : e.GetType().Name);

        if (IntakeFailures.GiveUp(message, reason, runtime.Services.GetRequiredService<TimeProvider>().GetUtcNow()) is { } answer)
            await new MessageBus(runtime).PublishAsync(answer);
    }
}
