namespace CoinOp.Contracts.Intake;

/// <summary>Sent by the Documents module when a file needs AI extraction.</summary>
public sealed record IntakeRequested(
    Guid RequestId,
    string TenantId,
    Guid EntityId,
    Guid DocumentId,
    string FileName,
    string ContentType,
    DateTimeOffset RequestedAt);

/// <summary>Sent back by the extracted intake worker.</summary>
public sealed record IntakeCompleted(
    Guid RequestId,
    string TenantId,
    Guid EntityId,
    Guid DocumentId,
    string DocumentKind,
    IReadOnlyList<ExtractedField> Fields,
    IReadOnlyList<SuggestedDeadline> SuggestedDeadlines,
    DateTimeOffset CompletedAt);

public sealed record ExtractedField(string Name, string Value, double Confidence);

public sealed record SuggestedDeadline(string Title, DateOnly DueOn, string Reason);

/// <summary>Queue names are part of the contract between the API host and the worker.</summary>
public static class IntakeQueues
{
    public const string Requests = "coinop.intake.requests";
    public const string Results = "coinop.intake.results";
    /// <summary>Receipts to read (#19): ReceiptReceived, from the API to the worker. Results come back on <see cref="Results"/>.</summary>
    public const string Receipts = "coinop.intake.receipts";
    /// <summary>PDF statements to read (#21): StatementPdfReceived, from the API to the worker. Results come back on <see cref="Results"/>.</summary>
    public const string Statements = "coinop.intake.statements";
}
