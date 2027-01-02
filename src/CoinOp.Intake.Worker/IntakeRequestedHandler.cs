using CoinOp.Contracts.Intake;
using CoinOp.Intake.Worker.Documents;

namespace CoinOp.Intake.Worker;

/// <summary>
/// Reads an Inventory document (#47): fetch the file through its short-lived read link (the worker has no database), read it,
/// mask every text and send <see cref="IntakeCompleted"/> back. A personal ID document is never read, and a run-out link is
/// reported so the API can send a fresh one. Logs ids and counts only, never what a document says or its file name.
/// </summary>
public sealed class IntakeRequestedHandler(
    IDocumentFileSource files, IDocumentReader reader, TimeProvider clock, ILogger<IntakeRequestedHandler> logger)
{
    public const string PingKind = "ping";

    /// <summary>The returned message is published to the results queue (Wolverine cascading message).</summary>
    public async Task<IntakeCompleted> Handle(IntakeRequested request, CancellationToken ct)
    {
        var now = clock.GetUtcNow();

        // Phase 0 smoke test of the microservice path: no file, just an answer.
        if (request.ReadLink is null)
        {
            logger.LogInformation("Intake ping {RequestId}", request.RequestId);
            return new IntakeCompleted(request.RequestId, request.TenantId, request.EntityId, request.DocumentId, PingKind,
                [new ExtractedField("fileName", request.FileName, 1.0)], [], now);
        }

        logger.LogInformation("Reading document {DocumentId} (request {RequestId})", request.DocumentId, request.RequestId);
        var completed = await Read(request, now, ct);
        logger.LogInformation("Document {DocumentId} read: {Outcome}, {Fields} fields, {Deadlines} deadlines",
            request.DocumentId, completed.Outcome, completed.Fields.Count, completed.SuggestedDeadlines.Count);
        return completed;
    }

    private async Task<IntakeCompleted> Read(IntakeRequested request, DateTimeOffset now, CancellationToken ct)
    {
        // The API never sends these; if one came anyway it is not fetched, let alone sent to the Claude API.
        if (IntakeDocumentKinds.IsPersonalId(request.DeclaredType))
            return DocumentReadings.NotRead(request, IntakeOutcomes.Skipped, "Personal ID documents are never read.", now);
        if (request.ReadLinkExpiresAt is { } expires && expires <= now)
            return DocumentReadings.NotRead(request, IntakeOutcomes.LinkExpired, "The file link ran out before the document was read.", now);

        try
        {
            var file = await files.FetchAsync(request, ct);
            if (file is null)
                return DocumentReadings.NotRead(request, IntakeOutcomes.LinkExpired, "The file link ran out before the document was read.", now);
            var reading = await reader.ReadAsync(file, request, ct);
            return DocumentReadings.ToMessage(request, reading, clock.GetUtcNow());
        }
        catch (HttpRequestException e)
        {
            logger.LogWarning("Could not fetch document {DocumentId}: {Status}", request.DocumentId, e.StatusCode);
            return DocumentReadings.NotRead(request, IntakeOutcomes.NotRead, "The document file could not be fetched. Use Read again.", now);
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            // A timeout (fetching the file or reading it), not the worker shutting down: that cancellation still goes up.
            logger.LogWarning("Reading document {DocumentId} timed out", request.DocumentId);
            return DocumentReadings.NotRead(request, IntakeOutcomes.NotRead, "Reading the document took too long. Use Read again.", now);
        }
    }
}
