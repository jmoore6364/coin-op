using System.Security.Cryptography;
using System.Text.Json;
using CoinOp.Contracts.Ledger;
using CoinOp.SharedKernel.Files;
using CoinOp.SharedKernel.Tenancy;
using Marten;
using Marten.Metadata;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;

namespace CoinOp.Documents;

// PDF-only statements (#21). The ledger takes the upload and asks this module to keep the PDF (it owns every file).
// The intake worker reads it through a short-lived link, like a receipt (#19). A statement can carry the full account
// number, so the file is only kept until the owner has approved or discarded the rows: then it is deleted.
public sealed partial class DocumentsModule
{
    private static void ConfigureStatementPdfs(StoreOptions opts)
    {
        opts.Schema.For<StatementPdf>().Identity(x => x.Id);
    }

    private static void MapStatementPdfRoutes(RouteGroupBuilder group)
    {
        // For the intake worker: the token is the permission, so no sign-in. It names the tenant and this one statement.
        group.MapGet("/statement-pdfs/{id:guid}/read-file", async Task<Results<FileStreamHttpResult, ProblemHttpResult, NotFound>> (
            Guid id, string? token, StatementPdfReadLinks links, IVaultStore store, IFileStore files, HttpResponse response, CancellationToken ct) =>
        {
            if (links.Check(token) is not { } grant || grant.StatementId != id)
                return TypedResults.Problem(statusCode: StatusCodes.Status403Forbidden, title: "That read link is not valid or has run out.");

            await using var session = store.QuerySession(grant.Tenant);
            if (await session.LoadAsync<StatementPdf>(id, ct) is not { } pdf) return TypedResults.NotFound();

            if (await OpenStored(files, pdf.FileKey, ct) is not { } content) return TypedResults.NotFound();

            response.Headers.XContentTypeOptions = "nosniff";
            response.Headers.CacheControl = "no-store";
            return TypedResults.Stream(content, StatementPdf.ContentType);
        })
        .ExcludeFromDescription();
    }
}

/// <summary>A statement PDF kept until its review is finished (#21). The id is the ledger's statement id.</summary>
public sealed class StatementPdf : ITenanted
{
    public const string ContentType = "application/pdf";

    public Guid Id { get; set; }
    public string? TenantId { get; set; }
    public Guid EntityId { get; set; }
    public string FileKey { get; set; } = "";
    public string FileName { get; set; } = "";
    public long Length { get; set; }
    public DateTimeOffset StoredAt { get; set; }
}

/// <summary>
/// Short-lived links the intake worker reads one statement PDF through (ASP.NET Data Protection, time limited).
/// A link names the tenant and the statement, and runs out after <see cref="Lifetime"/>.
/// </summary>
public sealed class StatementPdfReadLinks(IDataProtectionProvider protection)
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromHours(1);

    private readonly ITimeLimitedDataProtector _links =
        protection.CreateProtector("CoinOp.Documents.StatementPdfs.ReadLink").ToTimeLimitedDataProtector();

    public string Create(string tenant, Guid statementId, TimeSpan? lifetime = null)
    {
        var token = _links.Protect(JsonSerializer.Serialize(new StatementPdfReadGrant(tenant, statementId)), lifetime ?? Lifetime);
        return $"/api/documents/statement-pdfs/{statementId}/read-file?token={Uri.EscapeDataString(token)}";
    }

    /// <summary>What the token allows, or null when it was not made here, was changed or has run out.</summary>
    public StatementPdfReadGrant? Check(string? token)
    {
        if (string.IsNullOrEmpty(token)) return null;
        try
        {
            return JsonSerializer.Deserialize<StatementPdfReadGrant>(_links.Unprotect(token));
        }
        catch (Exception e) when (e is CryptographicException or JsonException or FormatException)
        {
            return null;
        }
    }
}

public sealed record StatementPdfReadGrant(string Tenant, Guid StatementId);

/// <summary>Keeps a statement PDF for the ledger and answers with a read link for the intake worker.</summary>
public static class StoreStatementPdfHandler
{
    public static async Task<StatementPdfStored> Handle(
        StoreStatementPdf command, IVaultStore store, IFileStore files, StatementPdfReadLinks links, TimeProvider clock, CancellationToken ct)
    {
        StoredFile stored;
        using (var content = new MemoryStream(command.Content, writable: false))
        {
            stored = await files.SaveAsync(new TenantId(command.TenantId), new EntityId(command.EntityId),
                command.FileName, StatementPdf.ContentType, content, ct);
        }

        try
        {
            await using var session = store.LightweightSession(command.TenantId);
            session.Store(new StatementPdf
            {
                Id = command.StatementId,
                EntityId = command.EntityId,
                FileKey = stored.Key,
                FileName = command.FileName,
                Length = stored.Length,
                StoredAt = clock.GetUtcNow(),
            });
            await session.SaveChangesAsync(ct);
        }
        catch
        {
            // Nothing points at the file, so it is not kept.
            await files.DeleteAsync(stored.Key, CancellationToken.None);
            throw;
        }

        return new StatementPdfStored(command.StatementId, stored.Key, stored.Length, links.Create(command.TenantId, command.StatementId));
    }
}

/// <summary>A fresh read link, to read a statement PDF again; none once the file is gone.</summary>
public static class CreateStatementPdfReadLinkHandler
{
    public static async Task<StatementPdfReadLink> Handle(CreateStatementPdfReadLink query, IVaultStore store, StatementPdfReadLinks links, CancellationToken ct)
    {
        await using var session = store.QuerySession(query.TenantId);
        var pdf = await session.LoadAsync<StatementPdf>(query.StatementId, ct);
        return new StatementPdfReadLink(query.StatementId, pdf is null ? null : links.Create(query.TenantId, query.StatementId));
    }
}

/// <summary>The review is finished: the statement PDF is deleted.</summary>
public static class StatementPdfFinishedHandler
{
    public static async Task Handle(StatementPdfFinished message, IVaultStore store, IFileStore files, CancellationToken ct)
    {
        await using var session = store.LightweightSession(message.TenantId);
        if (await session.LoadAsync<StatementPdf>(message.StatementId, ct) is not { } pdf) return;
        await files.DeleteAsync(pdf.FileKey, ct);
        session.Delete(pdf);
        await session.SaveChangesAsync(ct);
    }
}
