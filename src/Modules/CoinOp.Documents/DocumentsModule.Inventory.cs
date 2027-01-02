using System.Security.Cryptography;
using System.Text.Json.Serialization;
using CoinOp.Documents.Vault;
using CoinOp.SharedKernel.Files;
using CoinOp.SharedKernel.Tenancy;
using Marten;
using Marten.Metadata;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Wolverine;

namespace CoinOp.Documents;

// Inventory (#25): the document vault. A document of one entity has a type, a title and an optional expiry date; each upload
// of its file is a version, and the latest is the current one. Files are encrypted here (AES-GCM, VaultCipher) before they
// reach IFileStore, so storage only ever holds ciphertext; the key id is kept with each version so keys can rotate.
// Every route names the entity (missing = 400): a player not on the account is 403, a document not of that player is 404.
public sealed partial class DocumentsModule
{
    private const int MaxTitleLength = 120;
    private static readonly DateOnly EarliestExpiry = new(1900, 1, 1);
    private static readonly DateOnly LatestExpiry = new(2199, 12, 31);

    private static void AddInventory(IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton(sp => VaultKeyRing.FromConfiguration(
            configuration, sp.GetRequiredService<IHostEnvironment>(), sp.GetRequiredService<ILoggerFactory>().CreateLogger<VaultKeyRing>()));
        // AI intake (#47): the read links the intake worker fetches a document's file through.
        services.AddSingleton<VaultReadLinks>();
    }

    private static void ConfigureInventory(StoreOptions opts)
    {
        // Two uploads of a new version at once must not both become version n: the second gets 409.
        opts.Schema.For<VaultDocument>().Identity(x => x.Id).Index(x => x.EntityId).UseOptimisticConcurrency(true);
    }

    private static void MapInventoryRoutes(RouteGroupBuilder group)
    {
        var vault = group.MapGroup("/vault");
        MapVaultIntakeRoutes(vault);

        vault.MapGet("/", async Task<Results<Ok<List<VaultDocumentResponse>>, ProblemHttpResult>> (
            Guid entityId, ICurrentUser user, IVaultStore store, TimeProvider clock, CancellationToken ct) =>
        {
            if (!user.CanAccess(new EntityId(entityId))) return NotYourPlayer();

            var today = Today(clock);
            await using var session = store.QuerySession(user.TenantId.Value);
            var list = await session.Query<VaultDocument>().Where(d => d.EntityId == entityId && d.DeletedAt == null).ToListAsync(ct);
            var suggestions = await SuggestionsOf(session, entityId, ct);
            return TypedResults.Ok(list
                .OrderBy(d => d.Title, StringComparer.OrdinalIgnoreCase)
                .ThenBy(d => d.CreatedAt)
                .Select(d => VaultDocumentResponse.From(d, today, suggestions))
                .ToList());
        }).WithName("ListVaultDocuments");

        vault.MapPost("/", async Task<Results<Created<VaultDocumentResponse>, ValidationProblem, ProblemHttpResult>> (
            Guid entityId, IFormFile? file, [FromForm] VaultDocumentType? type, [FromForm] string? title, [FromForm] DateOnly? expiresOn,
            [FromForm] string? holderLabel, ICurrentUser user, IFileStore files, VaultKeyRing keys, IMessageBus bus, TimeProvider clock, CancellationToken ct) =>
        {
            if (!user.CanAccess(new EntityId(entityId))) return NotYourPlayer();

            var errors = new Dictionary<string, string[]>();
            var contentType = await CheckVaultFile(file, errors, ct);
            if (type is not { } kind || !Enum.IsDefined(kind)) errors["type"] = ["Choose a document type."];
            if (title?.Trim().Length > MaxTitleLength) errors["title"] = [$"Keep the title to {MaxTitleLength} characters."];
            CheckExpiry(expiresOn, errors);
            // ID documents (#30): the number stays out of the title and the holder; only the file and the expiry date are kept.
            if (type is { } chosen && Enum.IsDefined(chosen))
                foreach (var (field, problem) in VaultIdDocuments.CheckLabels(chosen, title, holderLabel)) errors.TryAdd(field, problem);
            if (errors.Count > 0 || contentType is null) return TypedResults.ValidationProblem(errors);

            var tenant = user.TenantId.Value;
            var docType = type!.Value;
            var name = KeptFileName(docType, file!.FileName);
            var now = clock.GetUtcNow();
            var document = new VaultDocument
            {
                Id = Guid.CreateVersion7(),
                EntityId = entityId,
                Type = docType,
                Title = TitleFor(docType, title, file.FileName),
                HolderLabel = VaultIdDocuments.IsIdDocument(docType) ? VaultIdDocuments.CleanHolder(holderLabel) : null,
                ExpiresOn = expiresOn,
                CreatedAt = now,
            };
            var version = await StoreVersion(files, keys, user.TenantId, document, 1, file, name, contentType, now, ct);
            document.Versions.Add(version);

            try
            {
                // Saved and sent to AI intake (#47) in one transaction: IntakeRequested goes out through the outbox.
                var saved = await bus.InvokeForTenantAsync<VaultDocumentResponse>(tenant, new RecordVaultDocument(document, user.UserId), ct);
                return TypedResults.Created($"/api/documents/vault/{document.Id}?entityId={entityId}", saved);
            }
            catch
            {
                // Nothing points at the file, so it is not kept.
                await files.DeleteAsync(version.FileKey, CancellationToken.None);
                throw;
            }
        })
        .DisableAntiforgery()
        // A little over the file limit, for the form around it.
        .WithMetadata(new RequestSizeLimitAttribute(VaultFiles.MaxBytes + 1024 * 1024))
        .WithName("UploadVaultDocument");

        vault.MapGet("/{id:guid}", async Task<Results<Ok<VaultDocumentResponse>, NotFound, ProblemHttpResult>> (
            Guid id, Guid entityId, ICurrentUser user, IVaultStore store, TimeProvider clock, CancellationToken ct) =>
        {
            if (!user.CanAccess(new EntityId(entityId))) return NotYourPlayer();

            await using var session = store.QuerySession(user.TenantId.Value);
            return await LoadLive(session, id, entityId, ct) is { } document
                ? TypedResults.Ok(VaultDocumentResponse.From(document, Today(clock), await SuggestionsOf(session, document, ct)))
                : TypedResults.NotFound();
        }).WithName("GetVaultDocument");

        // A new file for the document: it becomes the current version. A new expiry date (a renewed certificate) may come with it.
        vault.MapPost("/{id:guid}/versions", async Task<Results<Ok<VaultDocumentResponse>, ValidationProblem, NotFound, ProblemHttpResult>> (
            Guid id, Guid entityId, IFormFile? file, [FromForm] DateOnly? expiresOn,
            ICurrentUser user, IVaultStore store, IFileStore files, VaultKeyRing keys, IMessageBus bus, TimeProvider clock, CancellationToken ct) =>
        {
            if (!user.CanAccess(new EntityId(entityId))) return NotYourPlayer();

            VaultDocument? document;
            await using (var session = store.QuerySession(user.TenantId.Value))
            {
                document = await LoadLive(session, id, entityId, ct);
            }
            if (document is null) return TypedResults.NotFound();

            var errors = new Dictionary<string, string[]>();
            var contentType = await CheckVaultFile(file, errors, ct);
            CheckExpiry(expiresOn, errors);
            if (errors.Count > 0 || contentType is null) return TypedResults.ValidationProblem(errors);

            var name = KeptFileName(document.Type, file!.FileName);
            var now = clock.GetUtcNow();
            var version = await StoreVersion(files, keys, user.TenantId, document, document.Current.Number + 1, file, name, contentType, now, ct);

            VaultVersionRecorded recorded;
            try
            {
                // Saved and sent to AI intake (#47) in one transaction, like a new document.
                recorded = await bus.InvokeForTenantAsync<VaultVersionRecorded>(user.TenantId.Value,
                    new RecordVaultVersion(document.Id, entityId, version, expiresOn, user.UserId), ct);
            }
            catch (JasperFx.ConcurrencyException)
            {
                recorded = new VaultVersionRecorded(null);
            }
            catch
            {
                await files.DeleteAsync(version.FileKey, CancellationToken.None);
                throw;
            }
            if (recorded.Document is not { } saved)
            {
                await files.DeleteAsync(version.FileKey, CancellationToken.None);
                return TypedResults.Problem(statusCode: StatusCodes.Status409Conflict,
                    title: "The document changed while this file was uploading. Reload it and upload again.");
            }
            return TypedResults.Ok(saved);
        })
        .DisableAntiforgery()
        .WithMetadata(new RequestSizeLimitAttribute(VaultFiles.MaxBytes + 1024 * 1024))
        .WithName("UploadVaultDocumentVersion");

        // The file, decrypted: the current version, or the one asked for. Always a download, never shown in the page.
        // Each download is recorded in the document's audit log as Viewed (#26).
        vault.MapGet("/{id:guid}/file", async Task<Results<FileContentHttpResult, NotFound, ProblemHttpResult>> (
            Guid id, Guid entityId, int? version, ICurrentUser user, IVaultStore store, IFileStore files, VaultKeyRing keys,
            ILoggerFactory loggers, TimeProvider clock, HttpResponse response, CancellationToken ct) =>
        {
            if (!user.CanAccess(new EntityId(entityId))) return NotYourPlayer();

            await using var session = store.LightweightSession(user.TenantId.Value);
            if (await LoadLive(session, id, entityId, ct) is not { } document) return TypedResults.NotFound();
            var stored = version is { } n ? document.Versions.FirstOrDefault(v => v.Number == n) : document.Current;
            if (stored is null) return TypedResults.NotFound();

            var read = await ReadVersion(files, keys, loggers, user.TenantId.Value, document, stored, ct);
            switch (read.Outcome)
            {
                // The record is there but its file is not (lost or removed from storage): nothing to give.
                case VaultReadOutcome.Missing:
                    return TypedResults.NotFound();
                case VaultReadOutcome.NoKey:
                    return TypedResults.Problem(statusCode: StatusCodes.Status500InternalServerError,
                        title: $"This file was encrypted with key {stored.KeyId}, which is not configured. Add it to Documents:PreviousKeys (docs/inventory.md).");
                case VaultReadOutcome.Broken:
                    return TypedResults.Problem(statusCode: StatusCodes.Status500InternalServerError,
                        title: "This file could not be decrypted: it was changed in storage or the key is wrong.");
            }

            session.Insert(AuditEntry(document, VaultAuditAction.Viewed, user.UserId, clock.GetUtcNow(), stored.Number));
            await session.SaveChangesAsync(ct);

            return VaultFileResult(response, read.Plain!, stored);
        }).WithName("DownloadVaultDocument");

        // Soft delete: the document leaves the list and its files can no longer be downloaded, but nothing is erased yet.
        vault.MapDelete("/{id:guid}", async Task<Results<NoContent, NotFound, ProblemHttpResult>> (
            Guid id, Guid entityId, ICurrentUser user, IVaultStore store, TimeProvider clock, CancellationToken ct) =>
        {
            if (!user.CanAccess(new EntityId(entityId))) return NotYourPlayer();

            await using var session = store.LightweightSession(user.TenantId.Value);
            if (await LoadLive(session, id, entityId, ct) is not { } document) return TypedResults.NotFound();
            document.DeletedAt = clock.GetUtcNow();
            // A deleted document is no power-up any more (#27); the others keep their order.
            document.PowerUpPosition = null;
            session.Store(document);
            session.Insert(AuditEntry(document, VaultAuditAction.Deleted, user.UserId, document.DeletedAt.Value));
            try
            {
                await session.SaveChangesAsync(ct);
            }
            catch (JasperFx.ConcurrencyException)
            {
                return TypedResults.Problem(statusCode: StatusCodes.Status409Conflict,
                    title: "The document changed while it was being deleted. Reload it and try again.");
            }
            return TypedResults.NoContent();
        }).WithName("DeleteVaultDocument");
    }

    private enum VaultReadOutcome { Ok, Missing, NoKey, Broken }

    private readonly record struct VaultRead(VaultReadOutcome Outcome, byte[]? Plain);

    /// <summary>Reads one version's blob from the file store and decrypts it. Only the plaintext leaves on success.</summary>
    private static async Task<VaultRead> ReadVersion(IFileStore files, VaultKeyRing keys, ILoggerFactory loggers, string tenant,
        VaultDocument document, VaultFileVersion stored, CancellationToken ct)
    {
        if (await OpenStored(files, stored.FileKey, ct) is not { } content) return new(VaultReadOutcome.Missing, null);

        byte[] blob;
        await using (content)
        {
            using var copy = new MemoryStream();
            await content.CopyToAsync(copy, ct);
            blob = copy.ToArray();
        }

        if (keys.Find(stored.KeyId) is not { } key) return new(VaultReadOutcome.NoKey, null);
        try
        {
            return new(VaultReadOutcome.Ok, VaultCipher.Decrypt(blob, key, VaultCipher.AssociatedData(tenant, document.Id, stored.Number)));
        }
        catch (CryptographicException)
        {
            loggers.CreateLogger<DocumentsModule>().LogError(
                "Inventory document {DocumentId} version {Version} could not be decrypted with key {KeyId}.", document.Id, stored.Number, stored.KeyId);
            return new(VaultReadOutcome.Broken, null);
        }
    }

    /// <summary>The decrypted file as a download: its stored type, never sniffed or cached.</summary>
    private static FileContentHttpResult VaultFileResult(HttpResponse response, byte[] plain, VaultFileVersion stored)
    {
        response.Headers.XContentTypeOptions = "nosniff";
        response.Headers.CacheControl = "no-store";
        // File() writes Content-Disposition: attachment with the name encoded safely (filename and filename*).
        return TypedResults.File(plain, stored.ContentType, stored.FileName);
    }

    /// <summary>The document when it is <paramref name="entityId"/>'s and not deleted; otherwise null.</summary>
    private static async Task<VaultDocument?> LoadLive(IQuerySession session, Guid id, Guid entityId, CancellationToken ct) =>
        await session.LoadAsync<VaultDocument>(id, ct) is { DeletedAt: null } document && document.EntityId == entityId && document.Versions.Count > 0
            ? document
            : null;

    /// <summary>The checked content type, or null with the reason added to <paramref name="errors"/>.</summary>
    private static async Task<string?> CheckVaultFile(IFormFile? file, Dictionary<string, string[]> errors, CancellationToken ct)
    {
        if (file is null || file.Length == 0)
        {
            errors["file"] = ["Choose a file."];
            return null;
        }
        if (file.Length > VaultFiles.MaxBytes)
        {
            errors["file"] = ["The file is too big (25 MB at most)."];
            return null;
        }
        var header = new byte[VaultFiles.HeaderBytes];
        await using var stream = file.OpenReadStream();
        var read = await stream.ReadAtLeastAsync(header, header.Length, throwOnEndOfStream: false, ct);
        var contentType = VaultFiles.Sniff(header.AsSpan(0, read), file.FileName);
        if (contentType is null) errors["file"] = ["That file is not a PDF, PNG or JPEG image, or a Word, Excel or PowerPoint document."];
        return contentType;
    }

    /// <summary>The file name to keep: cleaned, and for an ID document (#30) never one that looks like it holds the number.</summary>
    private static string KeptFileName(VaultDocumentType type, string? fileName)
    {
        var name = VaultFiles.CleanName(fileName);
        return VaultIdDocuments.IsIdDocument(type) ? VaultIdDocuments.SafeFileName(type, name) : name;
    }

    /// <summary>
    /// The title given, or else the file's name. For an ID document whose file name looks like it holds the number (#30), the
    /// type's name instead.
    /// </summary>
    private static string TitleFor(VaultDocumentType type, string? title, string? uploadedName)
    {
        var name = VaultFiles.CleanName(uploadedName);
        return VaultIdDocuments.IsIdDocument(type) && string.IsNullOrWhiteSpace(title) && VaultIdDocuments.LooksLikeIdNumber(Path.GetFileNameWithoutExtension(name))
            ? VaultIdDocuments.DefaultTitle(type)
            : VaultFiles.TitleOr(title, name);
    }

    private static void CheckExpiry(DateOnly? expiresOn, Dictionary<string, string[]> errors)
    {
        if (expiresOn is { } date && (date < EarliestExpiry || date > LatestExpiry))
            errors["expiresOn"] = ["That expiry date does not look right."];
    }

    /// <summary>Encrypts the upload and puts it in the file store. Only ciphertext leaves this method.</summary>
    private static async Task<VaultFileVersion> StoreVersion(IFileStore files, VaultKeyRing keys, TenantId tenant, VaultDocument document,
        int number, IFormFile file, string name, string contentType, DateTimeOffset now, CancellationToken ct)
    {
        byte[] plain;
        await using (var source = file.OpenReadStream())
        {
            using var copy = new MemoryStream((int)file.Length);
            await source.CopyToAsync(copy, ct);
            plain = copy.ToArray();
        }

        var key = keys.Current;
        var blob = VaultCipher.Encrypt(plain, key, VaultCipher.AssociatedData(tenant.Value, document.Id, number));
        // The stored name says nothing about the document; the real name is kept in the database only.
        StoredFile stored;
        using (var encrypted = new MemoryStream(blob, writable: false))
        {
            stored = await files.SaveAsync(tenant, new EntityId(document.EntityId), $"v{number}.bin", "application/octet-stream", encrypted, ct);
        }
        return new VaultFileVersion
        {
            Number = number,
            FileKey = stored.Key,
            FileName = name,
            ContentType = contentType,
            Length = plain.Length,
            KeyId = key.Id,
            UploadedAt = now,
        };
    }
}

[JsonConverter(typeof(JsonStringEnumConverter<VaultDocumentType>))]
public enum VaultDocumentType
{
    W9,
    CertificateOfInsurance,
    GoodStanding,
    Formation,
    Agreement,
    Contract,
    License,
    Passport,
    DriversLicense,
    /// <summary>A state ID card (#30).</summary>
    StateId,
    /// <summary>Any other government-issued ID (#30).</summary>
    GovernmentId,
    Other,
}

/// <summary>A document in one entity's Inventory. Its files are in IFileStore, encrypted, one per version.</summary>
public sealed class VaultDocument : ITenanted
{
    public Guid Id { get; set; }
    public string? TenantId { get; set; }
    public Guid EntityId { get; set; }
    public VaultDocumentType Type { get; set; }
    public string Title { get; set; } = "";
    /// <summary>Whose ID it is, for ID documents (#30): free text such as "Owner". Never the ID number, which is not kept anywhere.</summary>
    public string? HolderLabel { get; set; }
    /// <summary>When the document runs out (a certificate of insurance, a license, a passport), if it does.</summary>
    public DateOnly? ExpiresOn { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    /// <summary>Set when deleted: the document is then left out everywhere (soft delete).</summary>
    public DateTimeOffset? DeletedAt { get; set; }
    /// <summary>Oldest first; the last one is the current version.</summary>
    public List<VaultFileVersion> Versions { get; set; } = [];
    /// <summary>Where it is in the entity's power-ups (#27), from 0; null when it is not pinned.</summary>
    public int? PowerUpPosition { get; set; }
    /// <summary>The expiry date DocumentExpiring last went out for (#29), so it goes out once per date.</summary>
    public DateOnly? ExpiringNoticeSentFor { get; set; }
    /// <summary>Where it is in AI intake (#47); null for a document uploaded before intake.</summary>
    public VaultIntakeStatus? IntakeStatus { get; set; }
    /// <summary>The request the document is waiting on: an answer to any other request is ignored.</summary>
    public Guid? IntakeRequestId { get; set; }
    /// <summary>Why nothing was read, in plain words (masked). Never what the document says.</summary>
    public string? IntakeNote { get; set; }
    public DateTimeOffset? IntakeUpdatedAt { get; set; }
    /// <summary>How many times it was sent again on its own after a read link ran out (at most <see cref="VaultIntake.MaxLinkRetries"/>).</summary>
    public int IntakeLinkRetries { get; set; }
    /// <summary>The kind the intake worker named (#48), such as "Contract"; null until a document is read.</summary>
    public string? IntakeKind { get; set; }
    /// <summary>How sure the worker is of <see cref="IntakeKind"/>, 0 to 1.</summary>
    public double? IntakeKindConfidence { get; set; }
    /// <summary>What was read (#48), masked. Only for a document that was read; suggestions until the owner reviews them.</summary>
    public List<VaultIntakeField> IntakeFields { get; set; } = [];
    /// <summary>
    /// How many deadlines the worker said it suggests (#50). They arrive as their own messages and are kept as
    /// <see cref="VaultDeadlineSuggestion"/> documents, not here, so two arriving at once never overwrite each other.
    /// </summary>
    public int IntakeDeadlinesExpected { get; set; }
    /// <summary>The date on the document (signed, issued, started), set when the owner confirms it in the review queue (#50).</summary>
    public DateOnly? DocumentDate { get; set; }
    /// <summary>When the owner confirmed what was read (#50).</summary>
    public DateTimeOffset? FiledAt { get; set; }

    [JsonIgnore]
    public VaultFileVersion Current => Versions[^1];
}

/// <summary>One uploaded file of a document.</summary>
public sealed class VaultFileVersion
{
    /// <summary>1 for the first upload, then counting up.</summary>
    public int Number { get; set; }
    /// <summary>Where the encrypted file is in IFileStore.</summary>
    public string FileKey { get; set; } = "";
    /// <summary>The name it was uploaded with, without any folders.</summary>
    public string FileName { get; set; } = "";
    /// <summary>From the file's content, not the browser.</summary>
    public string ContentType { get; set; } = "";
    /// <summary>The file's own size, before encryption.</summary>
    public long Length { get; set; }
    /// <summary>The <see cref="VaultKey.Id"/> it was encrypted with.</summary>
    public string KeyId { get; set; } = "";
    public DateTimeOffset UploadedAt { get; set; }
}

public sealed record VaultDocumentResponse(
    Guid Id,
    Guid EntityId,
    VaultDocumentType Type,
    string Title,
    DateOnly? ExpiresOn,
    DateTimeOffset CreatedAt,
    int Version,
    string FileName,
    string ContentType,
    long Length,
    DateTimeOffset VersionUploadedAt,
    string FileUrl,
    List<VaultVersionResponse> Versions,
    int? PowerUpPosition,
    VaultExpiryState Expiry,
    int? DaysToExpiry,
    bool IsIdDocument,
    string? HolderLabel,
    VaultIntakeStatus? IntakeStatus,
    string? IntakeNote,
    string? IntakeKind,
    double? IntakeKindConfidence,
    List<VaultIntakeField> IntakeFields,
    List<VaultSuggestedDeadline> IntakeDeadlines,
    DateOnly? DocumentDate)
{
    /// <param name="today">For <see cref="Expiry"/> and <see cref="DaysToExpiry"/> (#29).</param>
    /// <param name="suggestions">
    /// Suggested deadlines kept for documents (#50); only those of this document's current request are shown, and only while it
    /// waits for review.
    /// </param>
    public static VaultDocumentResponse From(VaultDocument d, DateOnly today, IEnumerable<VaultDeadlineSuggestion>? suggestions = null)
    {
        var current = d.Current;
        return new(d.Id, d.EntityId, d.Type, d.Title, d.ExpiresOn, d.CreatedAt, current.Number, current.FileName, current.ContentType,
            current.Length, current.UploadedAt, UrlOf(d, null),
            d.Versions.OrderByDescending(v => v.Number)
                .Select(v => new VaultVersionResponse(v.Number, v.FileName, v.ContentType, v.Length, v.UploadedAt, UrlOf(d, v.Number)))
                .ToList(),
            // An ID document is never a power-up (#30), even one pinned before that rule.
            VaultIdDocuments.IsIdDocument(d.Type) ? null : d.PowerUpPosition,
            VaultExpiry.StateOf(d.ExpiresOn, today),
            VaultExpiry.DaysLeft(d.ExpiresOn, today),
            VaultIdDocuments.IsIdDocument(d.Type),
            d.HolderLabel,
            // An ID document is never read (#47), even one uploaded before intake.
            VaultIdDocuments.IsIdDocument(d.Type) ? VaultIntakeStatus.Skipped : d.IntakeStatus,
            d.IntakeNote,
            // Nothing read is ever shown for an ID document.
            VaultIdDocuments.IsIdDocument(d.Type) ? null : d.IntakeKind,
            VaultIdDocuments.IsIdDocument(d.Type) ? null : d.IntakeKindConfidence,
            VaultIdDocuments.IsIdDocument(d.Type) ? [] : d.IntakeFields,
            VaultIdDocuments.IsIdDocument(d.Type) ? [] : VaultReview.Pending(d, suggestions ?? []),
            d.DocumentDate);
    }

    private static string UrlOf(VaultDocument d, int? version) =>
        $"/api/documents/vault/{d.Id}/file?entityId={d.EntityId}" + (version is { } n ? $"&version={n}" : "");
}

/// <summary>One version of a document's file, newest first in <see cref="VaultDocumentResponse.Versions"/>.</summary>
public sealed record VaultVersionResponse(int Version, string FileName, string ContentType, long Length, DateTimeOffset UploadedAt, string FileUrl);
