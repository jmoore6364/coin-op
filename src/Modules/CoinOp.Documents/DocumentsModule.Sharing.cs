using System.Diagnostics;
using CoinOp.Documents.Vault;
using CoinOp.SharedKernel.Files;
using CoinOp.SharedKernel.Tenancy;
using Marten;
using Marten.Metadata;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;

namespace CoinOp.Documents;

// Inventory (#26): expiring share links and the audit log. The owner makes a link for a document (its current version, or one
// pinned version) that lasts a few days; whoever has the link can download the file until it runs out or is revoked. Only the
// token's hash is stored. Every upload, new version, download, link made, opened or revoked, send and delete goes into the
// document's audit log, which is append-only: entries are inserted, never changed or removed.
public sealed partial class DocumentsModule
{
    /// <summary>Who opened a file through a share link, in the audit log. No IP address or browser details are kept.</summary>
    public const string LinkActor = "link";

    private static void ConfigureSharing(StoreOptions opts)
    {
        opts.Schema.For<VaultShareLink>().Identity(x => x.Id).Index(x => x.DocumentId).UniqueIndex(x => x.TokenHash);
        opts.Schema.For<VaultAuditEntry>().Identity(x => x.Id).Index(x => x.DocumentId);
    }

    private static void MapSharingRoutes(RouteGroupBuilder group)
    {
        var vault = group.MapGroup("/vault");

        vault.MapPost("/{id:guid}/links", async Task<Results<Created<VaultShareLinkCreatedResponse>, ValidationProblem, NotFound, ProblemHttpResult>> (
            Guid id, Guid entityId, CreateVaultShareLinkRequest? request, ICurrentUser user, IVaultStore store, TimeProvider clock, CancellationToken ct) =>
        {
            if (!user.CanAccess(new EntityId(entityId))) return NotYourPlayer();

            await using var session = store.LightweightSession(user.TenantId.Value);
            if (await LoadLive(session, id, entityId, ct) is not { } document) return TypedResults.NotFound();

            // ID documents (#30) go out only on an explicit yes, and for a day at most.
            var isId = VaultIdDocuments.IsIdDocument(document.Type);
            if (isId && request?.ShareIdDocument != true)
                return TypedResults.Problem(statusCode: StatusCodes.Status409Conflict,
                    title: "This is an ID document. Confirm that you want to share it (shareIdDocument: true).");

            var errors = new Dictionary<string, string[]>();
            var (days, daysError) = isId ? VaultShareRules.IdLifetime(request?.Days) : VaultShareRules.Lifetime(request?.Days);
            if (daysError is not null) errors["days"] = [daysError];
            if (request?.Version is { } pinned && document.Versions.All(v => v.Number != pinned))
                errors["version"] = ["That is not a version of this document."];
            if (errors.Count > 0) return TypedResults.ValidationProblem(errors);

            var now = clock.GetUtcNow();
            var token = VaultShareTokens.NewToken();
            var link = new VaultShareLink
            {
                Id = Guid.CreateVersion7(),
                DocumentId = document.Id,
                EntityId = entityId,
                Version = request?.Version,
                TokenHash = VaultShareTokens.Hash(token),
                CreatedAt = now,
                CreatedBy = user.UserId,
                ExpiresAt = isId ? now.AddHours(VaultIdDocuments.MaxLinkHours) : now.AddDays(days),
            };
            session.Insert(link);
            session.Insert(AuditEntry(document, VaultAuditAction.LinkCreated, user.UserId, now, link.Version, link.Id));
            await session.SaveChangesAsync(ct);

            // The token goes back this once and is never stored: the owner copies the link now or makes a new one.
            return TypedResults.Created($"/api/documents/vault/{document.Id}/links?entityId={entityId}",
                new VaultShareLinkCreatedResponse(VaultShareLinkResponse.From(link, [], now), SharedFileUrl(token)));
        }).WithName("CreateVaultShareLink");

        vault.MapGet("/{id:guid}/links", async Task<Results<Ok<List<VaultShareLinkResponse>>, NotFound, ProblemHttpResult>> (
            Guid id, Guid entityId, ICurrentUser user, IVaultStore store, TimeProvider clock, CancellationToken ct) =>
        {
            if (!user.CanAccess(new EntityId(entityId))) return NotYourPlayer();

            await using var session = store.QuerySession(user.TenantId.Value);
            if (await LoadLive(session, id, entityId, ct) is not { } document) return TypedResults.NotFound();

            var links = await session.Query<VaultShareLink>().Where(l => l.DocumentId == document.Id).ToListAsync(ct);
            var opens = (await AuditOf(session, document.Id, ct)).Where(e => e.Action == VaultAuditAction.LinkOpened).ToList();
            var now = clock.GetUtcNow();
            return TypedResults.Ok(links
                .OrderByDescending(l => l.CreatedAt)
                .Select(l => VaultShareLinkResponse.From(l, opens, now))
                .ToList());
        }).WithName("ListVaultShareLinks");

        // Revoking is for good; revoking a link already revoked changes nothing.
        vault.MapDelete("/{id:guid}/links/{linkId:guid}", async Task<Results<NoContent, NotFound, ProblemHttpResult>> (
            Guid id, Guid linkId, Guid entityId, ICurrentUser user, IVaultStore store, TimeProvider clock, CancellationToken ct) =>
        {
            if (!user.CanAccess(new EntityId(entityId))) return NotYourPlayer();

            await using var session = store.LightweightSession(user.TenantId.Value);
            if (await LoadLive(session, id, entityId, ct) is not { } document) return TypedResults.NotFound();
            if (await session.LoadAsync<VaultShareLink>(linkId, ct) is not { } link || link.DocumentId != document.Id) return TypedResults.NotFound();
            if (link.RevokedAt is not null) return TypedResults.NoContent();

            var now = clock.GetUtcNow();
            link.RevokedAt = now;
            session.Store(link);
            session.Insert(AuditEntry(document, VaultAuditAction.LinkRevoked, user.UserId, now, link.Version, link.Id));
            await session.SaveChangesAsync(ct);
            return TypedResults.NoContent();
        }).WithName("RevokeVaultShareLink");

        vault.MapGet("/{id:guid}/audit", async Task<Results<Ok<List<VaultAuditEntryResponse>>, NotFound, ProblemHttpResult>> (
            Guid id, Guid entityId, ICurrentUser user, IVaultStore store, CancellationToken ct) =>
        {
            if (!user.CanAccess(new EntityId(entityId))) return NotYourPlayer();

            await using var session = store.QuerySession(user.TenantId.Value);
            if (await LoadLive(session, id, entityId, ct) is not { } document) return TypedResults.NotFound();

            return TypedResults.Ok((await AuditOf(session, document.Id, ct))
                .OrderByDescending(e => e.At)
                .ThenByDescending(e => e.Id)
                .Select(e => new VaultAuditEntryResponse(e.Id, e.Action, e.At, e.Actor, e.Version, e.LinkId, e.PacketId))
                .ToList());
        }).WithName("ListVaultAudit");

        // The link itself: no sign-in, the token is the permission. Unknown, expired and revoked links, and links to a document
        // that is gone, all get the same bare 404, so a link says nothing about why it does not work.
        group.MapGet("/shared/{token}", async Task<Results<FileContentHttpResult, NotFound>> (
            string token, IVaultStore store, IFileStore files, VaultKeyRing keys, ILoggerFactory loggers, TimeProvider clock,
            HttpResponse response, CancellationToken ct) =>
        {
            // The request's trace carries its path; keep the token out of it (the route, with {token}, stays).
            Activity.Current?.SetTag("url.path", SharedFileUrl("{token}"));
            if (!VaultShareTokens.LooksLikeToken(token)) return TypedResults.NotFound();
            var hash = VaultShareTokens.Hash(token);
            var now = clock.GetUtcNow();

            VaultShareLink? link;
            await using (var lookup = store.QuerySession())
            {
                link = (await lookup.Query<VaultShareLink>().Where(l => l.AnyTenant() && l.TokenHash == hash).ToListAsync(ct)).SingleOrDefault();
            }
            if (link?.TenantId is not { } tenant || VaultShareRules.StateOf(link.ExpiresAt, link.RevokedAt, now) != VaultShareLinkState.Active)
                return TypedResults.NotFound();

            await using var session = store.LightweightSession(tenant);
            if (await LoadLive(session, link.DocumentId, link.EntityId, ct) is not { } document) return TypedResults.NotFound();
            var stored = link.Version is { } n ? document.Versions.FirstOrDefault(v => v.Number == n) : document.Current;
            if (stored is null) return TypedResults.NotFound();

            var read = await ReadVersion(files, keys, loggers, tenant, document, stored, ct);
            if (read.Outcome != VaultReadOutcome.Ok) return TypedResults.NotFound();

            session.Insert(AuditEntry(document, VaultAuditAction.LinkOpened, LinkActor, now, stored.Number, link.Id));
            await session.SaveChangesAsync(ct);

            // Not for search engines, and the link is not passed on to any page the file links to.
            response.Headers["X-Robots-Tag"] = "noindex, nofollow";
            response.Headers["Referrer-Policy"] = "no-referrer";
            return VaultFileResult(response, read.Plain!, stored);
        })
        .AllowAnonymous()
        .WithName("OpenVaultShareLink");
    }

    /// <summary>Where a share link downloads from, relative to the app.</summary>
    private static string SharedFileUrl(string token) => $"/api/documents/shared/{token}";

    /// <summary>A new audit log entry for the document. Insert it (never Store): the log is append-only.</summary>
    internal static VaultAuditEntry AuditEntry(VaultDocument document, VaultAuditAction action, string actor, DateTimeOffset at,
        int? version = null, Guid? linkId = null, Guid? packetId = null) => new()
    {
        Id = Guid.CreateVersion7(),
        DocumentId = document.Id,
        EntityId = document.EntityId,
        Action = action,
        At = at,
        Actor = actor,
        Version = version,
        LinkId = linkId,
        PacketId = packetId,
    };

    private static async Task<IReadOnlyList<VaultAuditEntry>> AuditOf(IQuerySession session, Guid documentId, CancellationToken ct) =>
        await session.Query<VaultAuditEntry>().Where(e => e.DocumentId == documentId).ToListAsync(ct);
}

/// <summary>A share link of one document (#26). The token itself is never stored, only its SHA-256.</summary>
public sealed class VaultShareLink : ITenanted
{
    public Guid Id { get; set; }
    public string? TenantId { get; set; }
    public Guid DocumentId { get; set; }
    public Guid EntityId { get; set; }
    /// <summary>The version it always gives, or null for whichever version is current when it is opened.</summary>
    public int? Version { get; set; }
    /// <summary><see cref="VaultShareTokens.Hash"/> of the token.</summary>
    public string TokenHash { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
    public string CreatedBy { get; set; } = "";
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset? RevokedAt { get; set; }
}

/// <summary>One line of a document's audit log (#26). Append-only.</summary>
public sealed class VaultAuditEntry : ITenanted
{
    public Guid Id { get; set; }
    public string? TenantId { get; set; }
    public Guid DocumentId { get; set; }
    public Guid EntityId { get; set; }
    public VaultAuditAction Action { get; set; }
    public DateTimeOffset At { get; set; }
    /// <summary>The user's id for the owner's actions, or <see cref="DocumentsModule.LinkActor"/> for a download through a link.</summary>
    public string Actor { get; set; } = "";
    /// <summary>The version it was about, when it was about one.</summary>
    public int? Version { get; set; }
    /// <summary>The share link, for link actions (a packet's link, #28, for a packet opened through one).</summary>
    public Guid? LinkId { get; set; }
    /// <summary>The packet template it went out in, for Sent (#28) and for opens through a packet link.</summary>
    public Guid? PacketId { get; set; }
}

/// <summary>
/// All optional: the current version, for <see cref="VaultShareRules.DefaultDays"/> days. An ID document's link (#30) needs
/// <paramref name="ShareIdDocument"/> true (else 409) and lasts <see cref="VaultIdDocuments.MaxLinkHours"/> hours, so 1 day at most.
/// </summary>
public sealed record CreateVaultShareLinkRequest(int? Version, int? Days, bool? ShareIdDocument = null);

/// <summary>The new link, with its URL: shown this once, as only the token's hash is kept.</summary>
public sealed record VaultShareLinkCreatedResponse(VaultShareLinkResponse Link, string Url);

public sealed record VaultShareLinkResponse(
    Guid Id,
    int? Version,
    DateTimeOffset CreatedAt,
    string CreatedBy,
    DateTimeOffset ExpiresAt,
    DateTimeOffset? RevokedAt,
    VaultShareLinkState State,
    int Opens,
    DateTimeOffset? LastOpenedAt)
{
    public static VaultShareLinkResponse From(VaultShareLink l, IReadOnlyList<VaultAuditEntry> opens, DateTimeOffset now)
    {
        var mine = opens.Where(o => o.LinkId == l.Id).ToList();
        return new(l.Id, l.Version, l.CreatedAt, l.CreatedBy, l.ExpiresAt, l.RevokedAt, VaultShareRules.StateOf(l.ExpiresAt, l.RevokedAt, now),
            mine.Count, mine.Count > 0 ? mine.Max(o => o.At) : null);
    }
}

public sealed record VaultAuditEntryResponse(Guid Id, VaultAuditAction Action, DateTimeOffset At, string Actor, int? Version, Guid? LinkId, Guid? PacketId);
