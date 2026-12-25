namespace CoinOp.Contracts.Documents;

/// <summary>
/// Published by the Documents module when a receipt file arrives (#17: uploaded in the browser; #18: also
/// picked up from email). The file is already stored: <paramref name="FileKey"/> is its key in the Documents
/// module's file store, which owns every file. Reading the receipt (#19) starts from this event.
/// </summary>
/// <param name="Source">How it arrived: "Upload" (in the browser) or "Email" (picked up from the connected mailbox, #18).</param>
/// <param name="ReadLink">
/// A short-lived link, relative to the API, that serves this one file without signing in (#19). The intake worker
/// reads the receipt through it, since it has no access to the file store. It runs out after a while; a receipt can
/// be sent for reading again with a fresh link.
/// </param>
public sealed record ReceiptReceived(
    Guid ReceiptId,
    string TenantId,
    Guid EntityId,
    string FileKey,
    string FileName,
    string ContentType,
    long Length,
    string Source,
    DateTimeOffset ReceivedAt,
    string ReadLink);

/// <summary>
/// Sent back by the intake worker after reading a receipt (#19). Every text field is already masked: no digit run
/// longer than four survives (see <see cref="AccountNumbers"/>). The figures are suggestions for the owner to
/// confirm or correct; nothing is booked from them.
/// </summary>
/// <param name="Outcome">"Read" (figures found, needs review) or "NeedsManualEntry" (nothing usable; see <paramref name="Note"/>).</param>
/// <param name="Date">The purchase date printed on the receipt.</param>
/// <param name="TotalCents">The total paid, in cents of <paramref name="Currency"/>.</param>
/// <param name="Currency">ISO 4217 code, such as "USD".</param>
/// <param name="Confidence">From 0 to 1: how sure the reader is of the figures as a whole.</param>
/// <param name="Note">Why it needs manual entry, or what the reader was unsure of. Plain words, masked.</param>
public sealed record ReceiptRead(
    Guid ReceiptId,
    string TenantId,
    Guid EntityId,
    string Outcome,
    string? Merchant,
    DateOnly? Date,
    long? TotalCents,
    string? Currency,
    double Confidence,
    string? Note,
    DateTimeOffset ReadAt)
{
    public const string Read = "Read";
    public const string NeedsManualEntry = "NeedsManualEntry";
}
