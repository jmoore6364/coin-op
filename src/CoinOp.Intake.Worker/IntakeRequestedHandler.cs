using CoinOp.Contracts.Intake;

namespace CoinOp.Intake.Worker;

public sealed class IntakeRequestedHandler(IDocumentExtractor extractor, ILogger<IntakeRequestedHandler> logger)
{
    /// <summary>The returned message is published to the results queue (Wolverine cascading message).</summary>
    public async Task<IntakeCompleted> Handle(IntakeRequested request, CancellationToken ct)
    {
        logger.LogInformation("Extracting {FileName} for document {DocumentId}", request.FileName, request.DocumentId);
        var extraction = await extractor.ExtractAsync(request, ct);

        return new IntakeCompleted(
            request.RequestId,
            request.TenantId,
            request.EntityId,
            request.DocumentId,
            extraction.DocumentKind,
            extraction.Fields,
            extraction.SuggestedDeadlines,
            DateTimeOffset.UtcNow);
    }
}

public interface IDocumentExtractor
{
    Task<Extraction> ExtractAsync(IntakeRequested request, CancellationToken ct);
}

public sealed record Extraction(string DocumentKind, IReadOnlyList<ExtractedField> Fields, IReadOnlyList<SuggestedDeadline> SuggestedDeadlines);

/// <summary>Phase 0 stand-in. Phase 4 replaces this with Claude-based extraction.</summary>
public sealed class StubDocumentExtractor : IDocumentExtractor
{
    public Task<Extraction> ExtractAsync(IntakeRequested request, CancellationToken ct) =>
        Task.FromResult(new Extraction(
            "ping",
            [new ExtractedField("fileName", request.FileName, 1.0)],
            []));
}
