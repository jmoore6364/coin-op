using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using CoinOp.Contracts.Documents;
using CoinOp.Contracts.Intake;
using CoinOp.Documents.Vault;
using CoinOp.SharedKernel.Files;
using CoinOp.SharedKernel.Tenancy;
using Marten;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;
using Wolverine;
using Wolverine.Attributes;
using Wolverine.Marten;

namespace CoinOp.Documents;

// AI intake of Inventory documents (#47). Every upload that is not a personal ID goes to the intake worker through the outbox
// (IntakeRequested), with a short-lived read link to that one document's current version: the worker has no database and no
// access to the file store, and the file is decrypted only when it is streamed through the link. The document's intake status
// (Waiting, NeedsReview, ...) is shown on the Inventory list; Read again sends it once more with a fresh link.
// Personal ID documents (#30) are never sent: their status is Skipped.
public sealed partial class DocumentsModule
{
    private static void MapVaultIntakeRoutes(RouteGroupBuilder vault)
    {
        // For the intake worker: the token is the permission, so no sign-in. It names the tenant, the entity, the document and
        // the version. Nothing is logged in the audit: it is the app reading its own file.
        vault.MapGet("/{id:guid}/read-file", async Task<Results<FileContentHttpResult, ProblemHttpResult, NotFound>> (
            Guid id, string? token, VaultReadLinks links, IVaultStore store, IFileStore files, VaultKeyRing keys, ILoggerFactory loggers,
            HttpResponse response, CancellationToken ct) =>
        {
            if (links.Check(token) is not { } grant || grant.DocumentId != id)
                return TypedResults.Problem(statusCode: StatusCodes.Status403Forbidden, title: "That read link is not valid or has run out.");

            await using var session = store.QuerySession(grant.Tenant);
            if (await LoadLive(session, id, grant.EntityId, ct) is not { } document
                || VaultIdDocuments.IsIdDocument(document.Type)
                || document.Versions.FirstOrDefault(v => v.Number == grant.Version) is not { } stored)
                return TypedResults.NotFound();

            var read = await ReadVersion(files, keys, loggers, grant.Tenant, document, stored, ct);
            if (read.Outcome != VaultReadOutcome.Ok) return TypedResults.NotFound();

            response.Headers.XContentTypeOptions = "nosniff";
            response.Headers.CacheControl = "no-store";
            return TypedResults.File(read.Plain!, stored.ContentType);
        })
        .ExcludeFromDescription();

        vault.MapPost("/{id:guid}/read-again", async Task<Results<Accepted<VaultDocumentResponse>, NotFound, ProblemHttpResult>> (
            Guid id, Guid entityId, ICurrentUser user, IVaultStore store, IMessageBus bus, CancellationToken ct) =>
        {
            if (!user.CanAccess(new EntityId(entityId))) return NotYourPlayer();

            await using (var session = store.QuerySession(user.TenantId.Value))
            {
                if (await LoadLive(session, id, entityId, ct) is not { } document) return TypedResults.NotFound();
                if (VaultIdDocuments.IsIdDocument(document.Type))
                    return TypedResults.Problem(statusCode: StatusCodes.Status409Conflict,
                        title: "ID documents are never read automatically. Type the expiry date in yourself.");
            }

            var sent = await bus.InvokeForTenantAsync<VaultDocumentResponse>(user.TenantId.Value, new SendVaultDocumentToIntake(id, Retry: false), ct);
            return TypedResults.Accepted($"/api/documents/vault/{id}?entityId={entityId}", sent);
        }).WithName("ReadVaultDocumentAgain");
    }
}

/// <summary>Where an Inventory document is in AI intake (#47).</summary>
[JsonConverter(typeof(JsonStringEnumConverter<VaultIntakeStatus>))]
public enum VaultIntakeStatus
{
    /// <summary>Sent to the intake worker; nothing back yet.</summary>
    Waiting,
    /// <summary>Read: the suggestions wait for the owner's review.</summary>
    NeedsReview,
    /// <summary>The owner confirmed what was read in the review queue (#50): the document is filed.</summary>
    Filed,
    /// <summary>The owner turned what was read down in the review queue (#50): nothing was filed.</summary>
    Rejected,
    /// <summary>Nothing could be read (no reader set up, the file could not be fetched or read).</summary>
    CouldNotRead,
    /// <summary>A personal ID document: never sent to be read.</summary>
    Skipped,
}

/// <summary>The pure rules of document intake (#47).</summary>
public static class VaultIntake
{
    /// <summary>How many times a document is sent again on its own when its link ran out before the worker got to it.</summary>
    public const int MaxLinkRetries = 1;

    public const string LinkRanOut = "The file link ran out before the document was read. Use Read again.";

    /// <summary>
    /// Starts intake of the document's current version: a fresh request and read link, status Waiting. For a personal ID
    /// document, nothing is sent and the status is Skipped: the result is null.
    /// </summary>
    public static IntakeRequested? Start(VaultDocument document, string tenant, VaultReadLinks links, DateTimeOffset now)
    {
        document.IntakeNote = null;
        ClearReading(document);
        document.IntakeUpdatedAt = now;
        if (VaultIdDocuments.IsIdDocument(document.Type))
        {
            document.IntakeStatus = VaultIntakeStatus.Skipped;
            document.IntakeRequestId = null;
            return null;
        }

        var current = document.Current;
        var (link, expiresAt) = links.Create(tenant, document.EntityId, document.Id, current.Number);
        document.IntakeStatus = VaultIntakeStatus.Waiting;
        document.IntakeRequestId = Guid.CreateVersion7();
        return new IntakeRequested(document.IntakeRequestId.Value, tenant, document.EntityId, document.Id, current.FileName,
            current.ContentType, now, link, expiresAt, document.Type.ToString());
    }

    /// <summary>Whether <paramref name="completed"/> is the answer the document is waiting for (not an older or repeated one).</summary>
    public static bool IsAwaited(VaultDocument document, IntakeCompleted completed) =>
        IsAwaited(document, completed.RequestId, completed.EntityId);

    /// <summary>Whether an answer to <paramref name="requestId"/> is the one the document is waiting for (not an older or repeated one).</summary>
    public static bool IsAwaited(VaultDocument document, Guid requestId, Guid entityId) =>
        document.DeletedAt is null
        && document.EntityId == entityId
        && document.IntakeStatus == VaultIntakeStatus.Waiting
        && document.IntakeRequestId == requestId;

    /// <summary>The status after the worker's answer, or null when the document should be sent again with a fresh link.</summary>
    public static VaultIntakeStatus? StatusAfter(string outcome, int linkRetries) => outcome switch
    {
        IntakeOutcomes.Read => VaultIntakeStatus.NeedsReview,
        IntakeOutcomes.Skipped => VaultIntakeStatus.Skipped,
        // It looks like a personal ID (#48): nothing was read from it, and nothing is kept.
        IntakeOutcomes.LooksLikePersonalId => VaultIntakeStatus.Skipped,
        IntakeOutcomes.LinkExpired when linkRetries < MaxLinkRetries => null,
        _ => VaultIntakeStatus.CouldNotRead,
    };

    /// <summary>
    /// Moves the document on after an answer that read nothing (#50: what was read comes as <see cref="DocumentClassified"/>,
    /// see <see cref="RecordClassified"/>): its status and note. Nothing read is kept, whatever the message carried (a
    /// personal ID above all).
    /// </summary>
    public static void Record(VaultDocument document, IntakeCompleted message, VaultIntakeStatus status)
    {
        document.IntakeStatus = status;
        document.IntakeNote = NoteAfter(message.Outcome, message.Note);
        document.IntakeUpdatedAt = message.CompletedAt;
        ClearReading(document);
    }

    /// <summary>
    /// What was read (#48, #50): the kind and the fields, masked again here so no number longer than four digits is ever
    /// stored whatever the worker sent. The document now waits in the review queue. A classification as a government ID
    /// (which the worker never sends) keeps nothing and is Skipped, as if the worker had said it looks like one.
    /// </summary>
    public static void RecordClassified(VaultDocument document, DocumentClassified message)
    {
        ClearReading(document);
        document.IntakeUpdatedAt = message.ClassifiedAt;
        if (string.Equals(message.DocumentKind?.Trim(), IntakeDocumentKinds.GovernmentId, StringComparison.OrdinalIgnoreCase))
        {
            document.IntakeStatus = VaultIntakeStatus.Skipped;
            document.IntakeNote = LooksLikePersonalId;
            return;
        }

        document.IntakeStatus = VaultIntakeStatus.NeedsReview;
        document.IntakeNote = AccountNumbers.Mask(message.Note);
        document.IntakeKind = IntakeDocumentKinds.Classified.FirstOrDefault(k => string.Equals(k, message.DocumentKind?.Trim(), StringComparison.OrdinalIgnoreCase))
            ?? IntakeDocumentKinds.Other;
        document.IntakeKindConfidence = Confidence(message.KindConfidence);
        document.IntakeDeadlinesExpected = Math.Clamp(message.SuggestedDeadlineCount, 0, MaxDeadlines);
        document.IntakeFields = message.Fields
            .Where(f => !string.IsNullOrWhiteSpace(f.Name) && !string.IsNullOrWhiteSpace(f.Value))
            .Take(MaxFields)
            .Select(f => new VaultIntakeField(AccountNumbers.Mask(f.Name)!, IntakeFields.MaskValue(f.Name, f.Value), Confidence(f.Confidence)))
            .ToList();
    }

    /// <summary>The note for a document that looks like a personal ID, as the worker words it.</summary>
    public const string LooksLikePersonalId =
        "This looks like a personal ID, so nothing was read from it or kept. Enter its expiry date yourself.";

    public const int MaxFields = 50;
    public const int MaxDeadlines = 20;

    private static void ClearReading(VaultDocument document)
    {
        document.IntakeKind = null;
        document.IntakeKindConfidence = null;
        document.IntakeFields = [];
        document.IntakeDeadlinesExpected = 0;
    }

    internal static double Confidence(double value) => double.IsFinite(value) ? Math.Clamp(value, 0, 1) : 0;

    /// <summary>The note to keep with the status: masked, so no number longer than four digits is ever stored.</summary>
    public static string? NoteAfter(string outcome, string? note) =>
        outcome == IntakeOutcomes.LinkExpired ? LinkRanOut : AccountNumbers.Mask(note);
}

/// <summary>
/// Short-lived links the intake worker reads one Inventory document's version through (ASP.NET Data Protection, time limited),
/// like receipts' (#19). A link names the tenant, the entity, the document and the version, and runs out after <see cref="Lifetime"/>.
/// </summary>
public sealed class VaultReadLinks(IDataProtectionProvider protection)
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromHours(1);

    private readonly ITimeLimitedDataProtector _links =
        protection.CreateProtector("CoinOp.Documents.Vault.ReadLink").ToTimeLimitedDataProtector();

    /// <returns>The link, relative to the API, and when it runs out.</returns>
    public (string Url, DateTimeOffset ExpiresAt) Create(string tenant, Guid entityId, Guid documentId, int version, TimeSpan? lifetime = null)
    {
        // Data Protection checks the expiry against the machine's clock, so the expiry is set by that clock too (not the app's TimeProvider).
        var expiresAt = DateTimeOffset.UtcNow + (lifetime ?? Lifetime);
        var token = _links.Protect(JsonSerializer.Serialize(new VaultReadGrant(tenant, entityId, documentId, version)), expiresAt);
        return ($"/api/documents/vault/{documentId}/read-file?token={Uri.EscapeDataString(token)}", expiresAt);
    }

    /// <summary>What the token allows, or null when it was not made here, was changed or has run out.</summary>
    public VaultReadGrant? Check(string? token)
    {
        if (string.IsNullOrEmpty(token)) return null;
        try
        {
            return JsonSerializer.Deserialize<VaultReadGrant>(_links.Unprotect(token));
        }
        catch (Exception e) when (e is CryptographicException or JsonException or FormatException)
        {
            return null;
        }
    }
}

public sealed record VaultReadGrant(string Tenant, Guid EntityId, Guid DocumentId, int Version);

/// <summary>One value read from a document (#48), masked. Dates are YYYY-MM-DD; a name ending in "Cents" is a whole number of cents.</summary>
public sealed record VaultIntakeField(string Name, string Value, double Confidence);

/// <summary>
/// A deadline a document suggests (#48), such as a contract's end date, with its id for the review form (#50). Nothing is
/// created from it until the owner picks it when confirming the document.
/// </summary>
/// <param name="Kind">The Levels kind it would be: Renewal or Task.</param>
public sealed record VaultSuggestedDeadline(Guid Id, string Title, DateOnly DueOn, string Reason, string Kind);

/// <summary>Save a new document (its file already stored) and send it to intake, in one transaction. Run for its tenant.</summary>
public sealed record RecordVaultDocument(VaultDocument Document, string UserId);

/// <summary>Add a new version (its file already stored) to a document and send it to intake. Run for its tenant.</summary>
public sealed record RecordVaultVersion(Guid DocumentId, Guid EntityId, VaultFileVersion Version, DateOnly? ExpiresOn, string UserId);

/// <summary>The document with its new version, or null when another version got there first.</summary>
public sealed record VaultVersionRecorded(VaultDocumentResponse? Document);

/// <summary>Send a document to the intake worker again with a fresh read link. Retry: on its own, after a link ran out.</summary>
public sealed record SendVaultDocumentToIntake(Guid DocumentId, bool Retry);

[MartenStore(typeof(IVaultStore))]
public static class RecordVaultDocumentHandler
{
    [Transactional]
    public static (VaultDocumentResponse, OutgoingMessages) Handle(
        RecordVaultDocument command, IDocumentSession session, VaultReadLinks links, TimeProvider clock)
    {
        var document = command.Document;
        var now = clock.GetUtcNow();
        var messages = new OutgoingMessages();
        if (VaultIntake.Start(document, session.TenantId, links, now) is { } request) messages.Add(request);
        session.Store(document);
        session.Insert(DocumentsModule.AuditEntry(document, VaultAuditAction.Uploaded, command.UserId, document.CreatedAt, document.Current.Number));
        return (VaultDocumentResponse.From(document, DocumentsModule.Today(clock)), messages);
    }
}

[MartenStore(typeof(IVaultStore))]
public static class RecordVaultVersionHandler
{
    [Transactional]
    public static async Task<(VaultVersionRecorded, OutgoingMessages)> Handle(
        RecordVaultVersion command, IDocumentSession session, VaultReadLinks links, TimeProvider clock, CancellationToken ct)
    {
        var messages = new OutgoingMessages();
        var document = await session.LoadAsync<VaultDocument>(command.DocumentId, ct);
        if (document is not { DeletedAt: null } || document.EntityId != command.EntityId || document.Versions.Count == 0
            || document.Current.Number + 1 != command.Version.Number)
            return (new VaultVersionRecorded(null), messages);

        document.Versions.Add(command.Version);
        document.IntakeLinkRetries = 0;
        // What the last version suggested is no longer waiting for review (#50).
        session.DeleteWhere<VaultDeadlineSuggestion>(x => x.DocumentId == document.Id);
        if (command.ExpiresOn is not null) document.ExpiresOn = command.ExpiresOn;
        if (VaultIntake.Start(document, session.TenantId, links, clock.GetUtcNow()) is { } request) messages.Add(request);
        session.Store(document);
        session.Insert(DocumentsModule.AuditEntry(document, VaultAuditAction.NewVersion, command.UserId, command.Version.UploadedAt, command.Version.Number));
        return (new VaultVersionRecorded(VaultDocumentResponse.From(document, DocumentsModule.Today(clock))), messages);
    }
}

[MartenStore(typeof(IVaultStore))]
public static class SendVaultDocumentToIntakeHandler
{
    [Transactional]
    public static async Task<(VaultDocumentResponse, OutgoingMessages)> Handle(
        SendVaultDocumentToIntake command, IDocumentSession session, VaultReadLinks links, TimeProvider clock, CancellationToken ct)
    {
        var document = await session.LoadAsync<VaultDocument>(command.DocumentId, ct);
        if (document is not { DeletedAt: null } || document.Versions.Count == 0) throw new InvalidOperationException("Unknown document.");

        document.IntakeLinkRetries = command.Retry ? document.IntakeLinkRetries + 1 : 0;
        session.DeleteWhere<VaultDeadlineSuggestion>(x => x.DocumentId == document.Id);
        var messages = new OutgoingMessages();
        if (VaultIntake.Start(document, session.TenantId, links, clock.GetUtcNow()) is { } request) messages.Add(request);
        session.Store(document);
        return (VaultDocumentResponse.From(document, DocumentsModule.Today(clock)), messages);
    }
}
