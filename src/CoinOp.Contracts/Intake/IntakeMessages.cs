namespace CoinOp.Contracts.Intake;

/// <summary>
/// Sent by the Documents module when a file needs AI extraction (#47: every Inventory upload that is not a personal ID).
/// The worker has no database and no access to the file store: it fetches the file through <paramref name="ReadLink"/>.
/// </summary>
/// <param name="ReadLink">
/// A short-lived link, relative to the API, that serves this one document's file without signing in. It names the tenant
/// and the document; the file is decrypted only when it is streamed through it. Null for the Phase 0 ping, which has no file.
/// </param>
/// <param name="ReadLinkExpiresAt">When <paramref name="ReadLink"/> runs out. After that the worker answers
/// <see cref="IntakeOutcomes.LinkExpired"/> and the API sends the document again with a fresh link.</param>
/// <param name="DeclaredType">The type the owner chose on upload (such as "W9" or "Contract"), a hint for the reader.</param>
public sealed record IntakeRequested(
    Guid RequestId,
    string TenantId,
    Guid EntityId,
    Guid DocumentId,
    string FileName,
    string ContentType,
    DateTimeOffset RequestedAt,
    string? ReadLink = null,
    DateTimeOffset? ReadLinkExpiresAt = null,
    string? DeclaredType = null);

/// <summary>
/// Sent back by the extracted intake worker. Every text (field values, <paramref name="Note"/>) is already masked: no digit
/// run longer than four survives (see <c>AccountNumbers</c>).
/// </summary>
/// <param name="Outcome">One of <see cref="IntakeOutcomes"/>.</param>
/// <param name="Note">Why nothing was read, in plain words, masked. Never what the document says.</param>
public sealed record IntakeCompleted(
    Guid RequestId,
    string TenantId,
    Guid EntityId,
    Guid DocumentId,
    string DocumentKind,
    IReadOnlyList<ExtractedField> Fields,
    IReadOnlyList<SuggestedDeadline> SuggestedDeadlines,
    DateTimeOffset CompletedAt,
    string Outcome = IntakeOutcomes.Read,
    string? Note = null);

public sealed record ExtractedField(string Name, string Value, double Confidence);

public sealed record SuggestedDeadline(string Title, DateOnly DueOn, string Reason);

/// <summary>How reading one document went (<see cref="IntakeCompleted.Outcome"/>).</summary>
public static class IntakeOutcomes
{
    /// <summary>Fields were read: the document waits for the owner's review.</summary>
    public const string Read = "Read";
    /// <summary>Nothing was read: no reader is set up, the file could not be fetched or read.</summary>
    public const string NotRead = "NotRead";
    /// <summary>The read link had run out or was refused: the API may send the document again with a fresh link.</summary>
    public const string LinkExpired = "LinkExpired";
    /// <summary>A personal ID document: never read (the API does not send them; the worker refuses them too).</summary>
    public const string Skipped = "Skipped";
}

/// <summary>The kinds of document the worker can name (<see cref="IntakeCompleted.DocumentKind"/>).</summary>
public static class IntakeDocumentKinds
{
    /// <summary>Not known (yet): no reader is set up, or nothing could be read.</summary>
    public const string Unknown = "Unknown";

    /// <summary>
    /// The Inventory types that are personal ID documents (driver's license, passport, state or other government ID). They are
    /// never sent to the Claude API: only their file and a typed-in expiry date are kept.
    /// </summary>
    public static readonly IReadOnlySet<string> PersonalIdTypes =
        new HashSet<string>(["Passport", "DriversLicense", "StateId", "GovernmentId"], StringComparer.OrdinalIgnoreCase);

    public static bool IsPersonalId(string? declaredType) => declaredType is not null && PersonalIdTypes.Contains(declaredType);
}

/// <summary>Queue names are part of the contract between the API host and the worker.</summary>
public static class IntakeQueues
{
    /// <summary>Documents to read (#47): IntakeRequested, from the API to the worker. Results come back on <see cref="Results"/>.</summary>
    public const string Requests = "coinop.intake.requests";
    public const string Results = "coinop.intake.results";
    /// <summary>Receipts to read (#19): ReceiptReceived, from the API to the worker. Results come back on <see cref="Results"/>.</summary>
    public const string Receipts = "coinop.intake.receipts";
    /// <summary>PDF statements to read (#21): StatementPdfReceived, from the API to the worker. Results come back on <see cref="Results"/>.</summary>
    public const string Statements = "coinop.intake.statements";
}
