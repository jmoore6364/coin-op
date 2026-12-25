namespace CoinOp.Contracts.Documents;

/// <summary>
/// Published by the Documents module when a receipt file arrives (#17: uploaded in the browser; #18: also
/// picked up from email). The file is already stored: <paramref name="FileKey"/> is its key in the Documents
/// module's file store, which owns every file. Reading the receipt (#19) starts from this event.
/// </summary>
/// <param name="Source">How it arrived: "Upload" (in the browser) or "Email" (picked up from the connected mailbox, #18).</param>
public sealed record ReceiptReceived(
    Guid ReceiptId,
    string TenantId,
    Guid EntityId,
    string FileKey,
    string FileName,
    string ContentType,
    long Length,
    string Source,
    DateTimeOffset ReceivedAt);
