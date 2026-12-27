using System.Text.Json.Serialization;
using CoinOp.Contracts.Documents;
using CoinOp.Documents.Mail;
using CoinOp.Documents.Receipts;
using CoinOp.SharedKernel.Files;
using CoinOp.SharedKernel.Tenancy;
using Marten;
using Marten.Metadata;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Net.Http.Headers;
using Wolverine;
using Wolverine.Attributes;
using Wolverine.Marten;

namespace CoinOp.Documents;

// Receipts (#17): upload a receipt photo or PDF, per entity. The file goes into IFileStore (this module owns every
// file); a Receipt document records where it is, and ReceiptReceived is published in the same transaction
// (Wolverine's outbox) for reading it later (#19).
public sealed partial class DocumentsModule
{
    private static void ConfigureReceipts(StoreOptions opts)
    {
        opts.Schema.For<Receipt>().Identity(x => x.Id).Index(x => x.EntityId).Index(x => x.MatchedTransactionId);
    }

    private static void MapReceiptRoutes(RouteGroupBuilder group)
    {
        var receipts = group.MapGroup("/receipts");

        receipts.MapGet("/", async Task<Results<Ok<List<ReceiptResponse>>, ProblemHttpResult>> (
            Guid entityId, ICurrentUser user, IVaultStore store, CancellationToken ct) =>
        {
            if (!user.CanAccess(new EntityId(entityId))) return NotYourPlayer();

            await using var session = store.QuerySession(user.TenantId.Value);
            var list = await session.Query<Receipt>().Where(r => r.EntityId == entityId).ToListAsync(ct);
            return TypedResults.Ok(list.OrderByDescending(r => r.UploadedAt).Select(ReceiptResponse.From).ToList());
        }).WithName("ListReceipts");

        receipts.MapPost("/", async Task<Results<Created<ReceiptResponse>, ValidationProblem, ProblemHttpResult>> (
            Guid entityId, IFormFile? file, ICurrentUser user, IFileStore files, IMessageBus bus, CancellationToken ct) =>
        {
            if (!user.CanAccess(new EntityId(entityId))) return NotYourPlayer();
            if (await CheckReceiptFile(file, ct) is not { } contentType)
                return TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["file"] = [ReceiptFileProblem(file)] });

            var tenant = user.TenantId.Value;
            var name = ReceiptFiles.CleanName(file!.FileName);
            StoredFile stored;
            await using (var content = file.OpenReadStream())
            {
                stored = await files.SaveAsync(user.TenantId, new EntityId(entityId), name, contentType, content, ct);
            }

            try
            {
                var receipt = await bus.InvokeForTenantAsync<ReceiptResponse>(
                    tenant, new RecordReceipt(entityId, stored.Key, name, contentType, stored.Length, ReceiptSource.Upload), ct);
                return TypedResults.Created($"/api/documents/receipts/{receipt.Id}", receipt);
            }
            catch
            {
                // Nothing points at the file, so it is not kept.
                await files.DeleteAsync(stored.Key, CancellationToken.None);
                throw;
            }
        })
        .DisableAntiforgery()
        // A little over the file limit, for the form around it.
        .WithMetadata(new RequestSizeLimitAttribute(ReceiptFiles.MaxBytes + 1024 * 1024))
        .WithName("UploadReceipt");

        receipts.MapGet("/{id:guid}/file", async Task<Results<FileStreamHttpResult, NotFound>> (
            Guid id, ICurrentUser user, IVaultStore store, IFileStore files, HttpResponse response, CancellationToken ct) =>
        {
            await using var session = store.QuerySession(user.TenantId.Value);
            var receipt = await session.LoadAsync<Receipt>(id, ct);
            if (receipt is null || !user.CanAccess(new EntityId(receipt.EntityId))) return TypedResults.NotFound();
            // The record is there but its file is not (lost or removed from storage): nothing to show.
            if (await OpenStored(files, receipt.FileKey, ct) is not { } content) return TypedResults.NotFound();

            // Shown in the browser (the type was checked on upload); never sniffed into anything else.
            var disposition = new ContentDispositionHeaderValue("inline");
            disposition.SetHttpFileName(receipt.FileName);
            response.Headers.ContentDisposition = disposition.ToString();
            response.Headers.XContentTypeOptions = "nosniff";
            var contentType = receipt.ContentType;
            if (contentType is MailReceipts.Html or MailReceipts.Text)
            {
                // An email body (#18): shown as written, but sandboxed: no scripts, forms or remote content
                // (so no tracking pixels), only its own inline styles and embedded images.
                response.Headers.ContentSecurityPolicy = "sandbox; default-src 'none'; style-src 'unsafe-inline'; img-src data:";
                contentType += "; charset=utf-8";
            }
            return TypedResults.Stream(content, contentType);
        }).WithName("GetReceiptFile");

        MapReadingRoutes(receipts);
    }

    /// <summary>The checked content type, or null when the file is missing, empty, too big or not an allowed type.</summary>
    private static async Task<string?> CheckReceiptFile(IFormFile? file, CancellationToken ct)
    {
        if (file is null || file.Length == 0 || file.Length > ReceiptFiles.MaxBytes) return null;
        var header = new byte[ReceiptFiles.HeaderBytes];
        await using var stream = file.OpenReadStream();
        var read = await stream.ReadAtLeastAsync(header, header.Length, throwOnEndOfStream: false, ct);
        return ReceiptFiles.Sniff(header.AsSpan(0, read));
    }

    private static string ReceiptFileProblem(IFormFile? file) => file switch
    {
        null or { Length: 0 } => "Choose a receipt photo or PDF.",
        { Length: > ReceiptFiles.MaxBytes } => "The file is too big (15 MB at most).",
        _ => "That file is not a JPEG, PNG, HEIC photo or a PDF.",
    };

    /// <summary>The stored file, or null when storage no longer has it.</summary>
    internal static async Task<Stream?> OpenStored(IFileStore files, string key, CancellationToken ct)
    {
        try
        {
            return await files.OpenReadAsync(key, ct);
        }
        catch (FileNotFoundException)
        {
            return null;
        }
    }

    private static ProblemHttpResult NotYourPlayer() =>
        TypedResults.Problem(statusCode: StatusCodes.Status403Forbidden, title: "That player is not on this account.");
}

[JsonConverter(typeof(JsonStringEnumConverter<ReceiptSource>))]
public enum ReceiptSource
{
    Upload,
    /// <summary>Picked up from the connected mailbox (#18).</summary>
    Email,
}

[JsonConverter(typeof(JsonStringEnumConverter<ReceiptStatus>))]
public enum ReceiptStatus
{
    /// <summary>Stored, not read yet: waiting for the intake worker (#19).</summary>
    New,
    /// <summary>Read by the intake worker: the figures are suggestions waiting for the owner (#19).</summary>
    NeedsReview,
    /// <summary>Nothing could be read automatically (or reading is not set up): the owner types the figures in.</summary>
    NeedsManualEntry,
    /// <summary>The owner confirmed or corrected the figures.</summary>
    Confirmed,
}

/// <summary>A receipt file of one entity. The file itself is in IFileStore under <see cref="FileKey"/>.</summary>
public sealed class Receipt : ITenanted
{
    public Guid Id { get; set; }
    public string? TenantId { get; set; }
    public Guid EntityId { get; set; }
    public string FileKey { get; set; } = "";
    /// <summary>The name it was uploaded with, without any folders.</summary>
    public string FileName { get; set; } = "";
    /// <summary>From the file's content, not its name.</summary>
    public string ContentType { get; set; } = "";
    public long Length { get; set; }
    public ReceiptSource Source { get; set; }
    /// <summary>For <see cref="ReceiptSource.Email"/>: the mailbox's id of the message it came from.</summary>
    public string? SourceMessageId { get; set; }
    public ReceiptStatus Status { get; set; } = ReceiptStatus.New;
    public DateTimeOffset UploadedAt { get; set; }

    // Read by the intake worker (#19), then confirmed or corrected by the owner. Text is masked: no digit run longer than four.
    public string? Merchant { get; set; }
    /// <summary>The purchase date printed on the receipt.</summary>
    public DateOnly? PurchaseDate { get; set; }
    public long? TotalCents { get; set; }
    public string? Currency { get; set; }
    /// <summary>From 0 to 1: how sure the reader was. Null when not read automatically.</summary>
    public double? Confidence { get; set; }
    /// <summary>Why it needs manual entry, or what the reader was unsure of.</summary>
    public string? ReadNote { get; set; }
    public DateTimeOffset? ReadAt { get; set; }
    public DateTimeOffset? ConfirmedAt { get; set; }

    // Matched to a ledger charge (#20). The ledger owns the match; this is what it told us.
    public Guid? MatchedTransactionId { get; set; }
    /// <summary>When the matched charge posted.</summary>
    public DateOnly? MatchedPostedOn { get; set; }
    /// <summary>The matched charge as the statement describes it, masked.</summary>
    public string? MatchedDescription { get; set; }
    public DateTimeOffset? MatchedAt { get; set; }
}

public sealed record ReceiptResponse(
    Guid Id,
    Guid EntityId,
    string FileName,
    string ContentType,
    long Length,
    ReceiptSource Source,
    ReceiptStatus Status,
    DateTimeOffset UploadedAt,
    string FileUrl,
    string? Merchant,
    DateOnly? PurchaseDate,
    long? TotalCents,
    string? Currency,
    double? Confidence,
    string? ReadNote,
    DateTimeOffset? ReadAt,
    DateTimeOffset? ConfirmedAt,
    Guid? MatchedTransactionId,
    DateOnly? MatchedPostedOn,
    string? MatchedDescription,
    DateTimeOffset? MatchedAt)
{
    public static ReceiptResponse From(Receipt r) =>
        new(r.Id, r.EntityId, r.FileName, r.ContentType, r.Length, r.Source, r.Status, r.UploadedAt, $"/api/documents/receipts/{r.Id}/file",
            r.Merchant, r.PurchaseDate, r.TotalCents, r.Currency, r.Confidence, r.ReadNote, r.ReadAt, r.ConfirmedAt,
            r.MatchedTransactionId, r.MatchedPostedOn, r.MatchedDescription, r.MatchedAt);
}

/// <summary>Record a stored file as a new receipt of <paramref name="EntityId"/>. Run for the file's tenant.</summary>
public sealed record RecordReceipt(Guid EntityId, string FileKey, string FileName, string ContentType, long Length, ReceiptSource Source);

[MartenStore(typeof(IVaultStore))]
public static class RecordReceiptHandler
{
    [Transactional]
    public static (ReceiptResponse, OutgoingMessages) Handle(RecordReceipt command, IDocumentSession session, TimeProvider clock, ReceiptReadLinks links)
    {
        var (receipt, received) = ReceiptBook.Record(session, command.EntityId, command.FileKey, command.FileName,
            command.ContentType, command.Length, command.Source, sourceMessageId: null, clock, links);
        return (ReceiptResponse.From(receipt), new OutgoingMessages { received });
    }
}

/// <summary>The one way a receipt is recorded, uploaded or picked up from mail.</summary>
internal static class ReceiptBook
{
    public static (Receipt, ReceiptReceived) Record(IDocumentSession session, Guid entityId, string fileKey, string fileName,
        string contentType, long length, ReceiptSource source, string? sourceMessageId, TimeProvider clock, ReceiptReadLinks links)
    {
        var receipt = new Receipt
        {
            Id = Guid.CreateVersion7(),
            EntityId = entityId,
            FileKey = fileKey,
            FileName = fileName,
            ContentType = contentType,
            Length = length,
            Source = source,
            SourceMessageId = sourceMessageId,
            Status = ReceiptStatus.New,
            UploadedAt = clock.GetUtcNow(),
        };
        session.Store(receipt);
        return (receipt, Received(receipt, session.TenantId, links));
    }

    /// <summary>The event that sends <paramref name="receipt"/> to the intake worker (#19), with a fresh read link.</summary>
    public static ReceiptReceived Received(Receipt receipt, string tenant, ReceiptReadLinks links) =>
        new(receipt.Id, tenant, receipt.EntityId, receipt.FileKey, receipt.FileName, receipt.ContentType, receipt.Length,
            receipt.Source.ToString(), receipt.UploadedAt, links.Create(tenant, receipt.Id));
}
