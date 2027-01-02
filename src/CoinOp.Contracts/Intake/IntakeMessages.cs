using CoinOp.Contracts.Documents;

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
/// Sent back by the extracted intake worker when a document was <b>not</b> read (#50): no reader set up, the file could not be
/// fetched or read, the link ran out, a personal ID, or a document that looks like one. It carries the outcome and a note,
/// never fields. A document that was read comes back as <see cref="DocumentClassified"/> and one <see cref="DeadlineSuggested"/>
/// per suggested deadline instead: one path for what was read. Only the Phase 0 ping still sends a field (its file name).
/// Every text (<paramref name="Note"/>) is already masked: no digit run longer than four survives (see <c>AccountNumbers</c>).
/// </summary>
/// <param name="Outcome">One of <see cref="IntakeOutcomes"/>.</param>
/// <param name="Note">Why nothing was read, or what to do next, in plain words, masked. Never what the document says.</param>
/// <param name="KindConfidence">How sure the reader is of <paramref name="DocumentKind"/>, 0 to 1 (#48).</param>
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
    string? Note = null,
    double KindConfidence = 0);

/// <summary>
/// One value read from a document (#48), masked. Dates are YYYY-MM-DD; a name ending in "Cents" holds a whole number of cents
/// (see <see cref="IntakeFields"/>). <paramref name="Confidence"/> is 0 to 1.
/// </summary>
public sealed record ExtractedField(string Name, string Value, double Confidence);

/// <summary>
/// A deadline the document suggests (#48), such as a contract's end date. Only suggested: nothing is created from it until the
/// owner picks it in the review queue (#50).
/// </summary>
/// <param name="Kind">The Levels kind it would be, one of <see cref="IntakeDeadlineKinds"/>.</param>
public sealed record SuggestedDeadline(string Title, DateOnly DueOn, string Reason, string Kind = IntakeDeadlineKinds.Task);

/// <summary>
/// Sent back by the intake worker when a document was read (#50): the kind it is, how sure the reader is, and the fields read,
/// each with its confidence. Every value is masked (only the last four digits of any number survive, see
/// <see cref="IntakeFields.MaskValue"/>). The suggested deadlines follow as <see cref="DeadlineSuggested"/>, one message each,
/// <paramref name="SuggestedDeadlineCount"/> in all; they may arrive before or after this one. Nothing becomes a record until
/// the owner confirms it in the review queue. Never sent for a document that looks like a personal ID.
/// </summary>
public sealed record DocumentClassified(
    Guid RequestId,
    string TenantId,
    Guid EntityId,
    Guid DocumentId,
    string DocumentKind,
    double KindConfidence,
    IReadOnlyList<ExtractedField> Fields,
    int SuggestedDeadlineCount,
    DateTimeOffset ClassifiedAt,
    string? Note = null);

/// <summary>
/// One deadline a read document suggests (#50), such as a contract's notice date, sent back by the intake worker after (or
/// alongside) <see cref="DocumentClassified"/>. <paramref name="Index"/> counts from 0 within the request, so a redelivery is
/// the same suggestion. Texts are masked. Only a suggestion: Levels gets a deadline only when the owner picks it.
/// </summary>
/// <param name="DocumentKind">The kind of the document it comes from, as in <see cref="DocumentClassified.DocumentKind"/>.</param>
/// <param name="Kind">The Levels kind it would be, one of <see cref="IntakeDeadlineKinds"/>.</param>
public sealed record DeadlineSuggested(
    Guid RequestId,
    string TenantId,
    Guid EntityId,
    Guid DocumentId,
    int Index,
    string DocumentKind,
    string Title,
    DateOnly DueOn,
    string Reason,
    string Kind,
    DateTimeOffset SuggestedAt);

/// <summary>The kinds of deadline a document suggests (#50), named as Levels names them.</summary>
public static class IntakeDeadlineKinds
{
    /// <summary>Something that runs out and wants renewing: a contract's end or notice date, a certificate's expiry.</summary>
    public const string Renewal = "Renewal";
    /// <summary>Something to do by a day: an invoice to pay, a W-9 to check.</summary>
    public const string Task = "Task";
}

/// <summary>The one rule for masking field values (#48), on both sides of the queue.</summary>
public static class IntakeFields
{
    /// <summary>
    /// The amount fields the worker reads (a whole number of cents, not an identifier). Only these keep a plain number as it
    /// is: any other name, even one ending in "Cents", is masked like text (#49), so a worker bug cannot store a whole number
    /// under a made-up amount name. The worker's tests check every cents field it reads is listed here.
    /// </summary>
    public static readonly IReadOnlySet<string> AmountNames =
        new HashSet<string>(["amountCents", "hourlyRateCents", "totalCents", "closingBalanceCents"], StringComparer.Ordinal);

    /// <summary>The most digits a plain amount may have: ten, as the worker allows at most ten million dollars.</summary>
    public const int MaxAmountDigits = 10;

    /// <summary>A field that holds an amount: a whole number of cents, not an identifier.</summary>
    public static bool IsAmount(string name) => AmountNames.Contains(name);

    /// <summary>
    /// The value as it may be stored and shown: an amount field that is a plain non-negative whole number stays as it is (a
    /// number of cents is not an account number, and masking it would spoil it); every other value is masked so only the
    /// last four digits of any number survive.
    /// </summary>
    public static string MaskValue(string name, string value) =>
        IsAmount(name) && value.Length is > 0 and <= MaxAmountDigits && value.All(char.IsAsciiDigit)
            ? value
            : AccountNumbers.Mask(value)!;
}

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
    /// <summary>
    /// The document looks like a driver's license, passport or other government ID (#48): reading stopped at that, nothing
    /// was extracted or kept, and the owner types its expiry date in by hand.
    /// </summary>
    public const string LooksLikePersonalId = "LooksLikePersonalId";
}

/// <summary>The kinds of document the worker can name (<see cref="IntakeCompleted.DocumentKind"/>).</summary>
public static class IntakeDocumentKinds
{
    /// <summary>Not known (yet): no reader is set up, or nothing could be read.</summary>
    public const string Unknown = "Unknown";

    // What the classifier can name (#48). Each has its own reader and fields, except the last three.
    public const string Contract = "Contract";
    public const string W9 = "W9";
    public const string CertificateOfInsurance = "CertificateOfInsurance";
    public const string Invoice = "Invoice";
    public const string Receipt = "Receipt";
    /// <summary>Classified only: its rows are read where statements are imported (Coins), not here.</summary>
    public const string BankStatement = "BankStatement";
    /// <summary>Classified only, and reading stops there: nothing is extracted from a government ID.</summary>
    public const string GovernmentId = "GovernmentId";
    /// <summary>Anything else: a title and any dates.</summary>
    public const string Other = "Other";

    /// <summary>Every kind the classifier may answer, in the order it is offered them.</summary>
    public static readonly IReadOnlyList<string> Classified =
        [Contract, W9, CertificateOfInsurance, Invoice, Receipt, BankStatement, GovernmentId, Other];

    /// <summary>Kinds that count as read with no fields: naming them is the whole answer.</summary>
    public static readonly IReadOnlySet<string> ClassifyOnly = new HashSet<string>([BankStatement], StringComparer.Ordinal);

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
