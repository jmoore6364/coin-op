namespace CoinOp.Contracts.Ledger;

// PDF-only statements (#21). Some accounts export no CSV or OFX, only a PDF statement. The ledger takes the upload,
// the Documents module keeps the file (it owns every file) until the review is finished, and the intake worker reads
// the rows from it over RabbitMQ. Every row then waits for the owner's review: nothing enters the ledger until the
// owner approves it, and approved rows go through the same StatementImported path (and dedupe) as a CSV import.

/// <summary>
/// Sent by the ledger to the Documents module (in process, request/reply): keep this statement PDF until the review
/// is finished. Answered with <see cref="StatementPdfStored"/>.
/// </summary>
public sealed record StoreStatementPdf(string TenantId, Guid EntityId, Guid StatementId, string FileName, byte[] Content);

/// <summary>Where the PDF is kept, and a short-lived link the intake worker can read it through.</summary>
public sealed record StatementPdfStored(Guid StatementId, string FileKey, long Length, string ReadLink);

/// <summary>Asks the Documents module for a fresh read link, to read a statement PDF again. Answered with <see cref="StatementPdfReadLink"/>.</summary>
public sealed record CreateStatementPdfReadLink(string TenantId, Guid StatementId);

/// <summary>The fresh link, or null when the file is no longer kept.</summary>
public sealed record StatementPdfReadLink(Guid StatementId, string? ReadLink);

/// <summary>
/// Published by the ledger when a PDF statement's review is finished (approved or discarded): the Documents module
/// deletes the file. A statement can carry the full account number, so it is not kept longer than needed.
/// </summary>
public sealed record StatementPdfFinished(string TenantId, Guid StatementId);

/// <summary>
/// Sent from the API to the intake worker (queue <c>coinop.intake.statements</c>): read the rows of this PDF statement.
/// The worker fetches the file through <paramref name="ReadLink"/>, relative to the API, which runs out after a while.
/// </summary>
/// <param name="AccountKind">"Checking", "Savings" or "CreditCard": tells the reader which way charges go.</param>
public sealed record StatementPdfReceived(
    Guid StatementId,
    string TenantId,
    Guid EntityId,
    Guid AccountId,
    string AccountKind,
    string FileName,
    long Length,
    DateTimeOffset ReceivedAt,
    string ReadLink);

/// <summary>
/// Sent back by the intake worker after reading a PDF statement. Every description and the note are already masked:
/// no digit run longer than four survives. The rows are suggestions for the owner to review; nothing is booked from them.
/// </summary>
/// <param name="Outcome"><see cref="Read"/>, <see cref="Unreadable"/> or <see cref="NotSetUp"/> (no Claude API key).</param>
/// <param name="Rows">In statement order. Negative cents = money out.</param>
/// <param name="Note">What the reader was unsure of, or why nothing was read. Plain words, masked.</param>
/// <param name="Dropped">Rows the reader gave that could not be right (no date, no amount), left out.</param>
public sealed record StatementPdfRead(
    Guid StatementId,
    string TenantId,
    Guid EntityId,
    Guid AccountId,
    string Outcome,
    List<StatementPdfRow> Rows,
    string? Note,
    int Dropped,
    DateTimeOffset ReadAt)
{
    public const string Read = "Read";
    public const string Unreadable = "Unreadable";
    public const string NotSetUp = "NotSetUp";
}

/// <summary>One row read from a PDF statement. Negative cents = money out.</summary>
public sealed record StatementPdfRow(DateOnly PostedOn, string Description, long AmountCents);
