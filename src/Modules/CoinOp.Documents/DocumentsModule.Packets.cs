using System.Diagnostics;
using System.IO.Compression;
using CoinOp.Contracts.Documents;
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
using Wolverine;
using Wolverine.Attributes;
using Wolverine.Marten;

namespace CoinOp.Documents;

// Inventory (#28): vendor packets. A packet template is a name, an optional recipient label (free text: Clients is a later
// phase) and an ordered list of one entity's documents. "Get packet" puts the CURRENT version of each listed document into one
// ZIP, decrypted, named 01 - <title>.<ext> and so on. Deleted or missing documents are left out and expired ones go in, but the
// owner sees a warning list first (the check route). The whole packet can also go out as one expiring share link, the token
// approach of #26. Each send records Sent in each document's audit log and publishes PacketSent through the outbox, so every
// route that sends is a POST: a GET (a prefetch, a link preview, a crawler) never records a send that did not happen.
// Nothing is emailed: sending means a download or a link.
public sealed partial class DocumentsModule
{
    private static void ConfigurePackets(StoreOptions opts)
    {
        // Two edits of one template at once must not both win: the second gets 409.
        opts.Schema.For<VaultPacket>().Identity(x => x.Id).Index(x => x.EntityId).UseOptimisticConcurrency(true);
        opts.Schema.For<VaultPacketLink>().Identity(x => x.Id).Index(x => x.PacketId).UniqueIndex(x => x.TokenHash);
    }

    private static void MapPacketRoutes(RouteGroupBuilder group)
    {
        var packets = group.MapGroup("/packets");

        packets.MapGet("/", async Task<Results<Ok<List<VaultPacketResponse>>, ProblemHttpResult>> (
            Guid entityId, ICurrentUser user, IVaultStore store, CancellationToken ct) =>
        {
            if (!user.CanAccess(new EntityId(entityId))) return NotYourPlayer();

            await using var session = store.QuerySession(user.TenantId.Value);
            var list = await session.Query<VaultPacket>().Where(p => p.EntityId == entityId).ToListAsync(ct);
            return TypedResults.Ok(list
                .OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
                .ThenBy(p => p.CreatedAt)
                .Select(VaultPacketResponse.From)
                .ToList());
        }).WithName("ListVaultPackets");

        packets.MapPost("/", async Task<Results<Created<VaultPacketResponse>, ValidationProblem, ProblemHttpResult>> (
            Guid entityId, SaveVaultPacketRequest request, ICurrentUser user, IVaultStore store, TimeProvider clock, CancellationToken ct) =>
        {
            if (!user.CanAccess(new EntityId(entityId))) return NotYourPlayer();

            await using var session = store.LightweightSession(user.TenantId.Value);
            if (await CheckPacketRequest(session, entityId, request, alreadyListed: [], ct) is { Count: > 0 } errors)
                return TypedResults.ValidationProblem(errors);

            var now = clock.GetUtcNow();
            var packet = new VaultPacket
            {
                Id = Guid.CreateVersion7(),
                EntityId = entityId,
                Name = request.Name!.Trim(),
                RecipientLabel = VaultPackets.CleanRecipient(request.RecipientLabel),
                DocumentIds = [.. request.DocumentIds!],
                CreatedAt = now,
                UpdatedAt = now,
            };
            session.Store(packet);
            await session.SaveChangesAsync(ct);
            return TypedResults.Created($"/api/documents/packets/{packet.Id}?entityId={entityId}", VaultPacketResponse.From(packet));
        }).WithName("CreateVaultPacket");

        packets.MapPut("/{id:guid}", async Task<Results<Ok<VaultPacketResponse>, ValidationProblem, NotFound, ProblemHttpResult>> (
            Guid id, Guid entityId, SaveVaultPacketRequest request, ICurrentUser user, IVaultStore store, TimeProvider clock, CancellationToken ct) =>
        {
            if (!user.CanAccess(new EntityId(entityId))) return NotYourPlayer();

            await using var session = store.LightweightSession(user.TenantId.Value);
            if (await LoadPacket(session, id, entityId, ct) is not { } packet) return TypedResults.NotFound();
            // A document deleted since it was listed may stay listed (it is left out, with a warning); new ones must be live.
            if (await CheckPacketRequest(session, entityId, request, alreadyListed: [.. packet.DocumentIds], ct) is { Count: > 0 } errors)
                return TypedResults.ValidationProblem(errors);

            packet.Name = request.Name!.Trim();
            packet.RecipientLabel = VaultPackets.CleanRecipient(request.RecipientLabel);
            packet.DocumentIds = [.. request.DocumentIds!];
            packet.UpdatedAt = clock.GetUtcNow();
            session.Store(packet);
            try
            {
                await session.SaveChangesAsync(ct);
            }
            catch (JasperFx.ConcurrencyException)
            {
                return TypedResults.Problem(statusCode: StatusCodes.Status409Conflict,
                    title: "The packet changed at the same time. Reload the page and try again.");
            }
            return TypedResults.Ok(VaultPacketResponse.From(packet));
        }).WithName("UpdateVaultPacket");

        // The template goes for good, and every share link made from it stops working. The documents stay as they are.
        packets.MapDelete("/{id:guid}", async Task<Results<NoContent, NotFound, ProblemHttpResult>> (
            Guid id, Guid entityId, ICurrentUser user, IVaultStore store, TimeProvider clock, CancellationToken ct) =>
        {
            if (!user.CanAccess(new EntityId(entityId))) return NotYourPlayer();

            await using var session = store.LightweightSession(user.TenantId.Value);
            if (await LoadPacket(session, id, entityId, ct) is not { } packet) return TypedResults.NotFound();

            var now = clock.GetUtcNow();
            foreach (var link in await session.Query<VaultPacketLink>().Where(l => l.PacketId == packet.Id && l.RevokedAt == null).ToListAsync(ct))
            {
                link.RevokedAt = now;
                session.Store(link);
            }
            session.Delete(packet);
            await session.SaveChangesAsync(ct);
            return TypedResults.NoContent();
        }).WithName("DeleteVaultPacket");

        // What "Get packet" would put in the ZIP right now, and the warnings to show first. Changes nothing.
        packets.MapGet("/{id:guid}/check", async Task<Results<Ok<VaultPacketCheckResponse>, NotFound, ProblemHttpResult>> (
            Guid id, Guid entityId, ICurrentUser user, IVaultStore store, TimeProvider clock, CancellationToken ct) =>
        {
            if (!user.CanAccess(new EntityId(entityId))) return NotYourPlayer();

            await using var session = store.QuerySession(user.TenantId.Value);
            if (await LoadPacket(session, id, entityId, ct) is not { } packet) return TypedResults.NotFound();

            var items = await PacketItemsOf(session, packet.DocumentIds, entityId, Today(clock), ct);
            return TypedResults.Ok(VaultPacketCheckResponse.From(packet, items));
        }).WithName("CheckVaultPacket");

        // One click: the packet as a ZIP of each listed document's current version, decrypted, in the packet's order. Left-out
        // documents are skipped; the check route says which. Each document gets Sent in its audit log, and PacketSent goes out.
        // A POST, not a GET: sending is a side effect, so it needs a deliberate request (the page fetches the ZIP and saves it).
        packets.MapPost("/{id:guid}/zip", async Task<Results<FileContentHttpResult, NotFound, ProblemHttpResult>> (
            Guid id, Guid entityId, ICurrentUser user, IVaultStore store, IFileStore files, VaultKeyRing keys, ILoggerFactory loggers,
            IMessageBus bus, TimeProvider clock, HttpResponse response, CancellationToken ct) =>
        {
            if (!user.CanAccess(new EntityId(entityId))) return NotYourPlayer();

            VaultPacket packet;
            List<VaultPacketItem> items;
            await using (var session = store.QuerySession(user.TenantId.Value))
            {
                if (await LoadPacket(session, id, entityId, ct) is not { } loaded) return TypedResults.NotFound();
                packet = loaded;
                items = await PacketItemsOf(session, packet.DocumentIds, entityId, Today(clock), ct);
            }

            var zip = await BuildPacketZip(files, keys, loggers, user.TenantId.Value, items, ct);
            if (zip.Problem is { } problem) return problem;
            if (zip.Sent.Count == 0) return NothingToSend();

            await bus.InvokeForTenantAsync<VaultPacketSentResponse>(user.TenantId.Value,
                new RecordPacketSent(packet.Id, entityId, packet.Name, packet.RecipientLabel, zip.Sent, user.UserId, PacketSent.Download, null), ct);

            response.Headers.XContentTypeOptions = "nosniff";
            response.Headers.CacheControl = "no-store";
            return TypedResults.File(zip.Bytes!, "application/zip", VaultPackets.ZipName(packet.Name));
        })
        .Produces(StatusCodes.Status200OK, typeof(Stream), "application/zip")
        .WithName("DownloadVaultPacket");

        // The packet as one share link: whoever has it can download the ZIP (the current versions of the documents that went in)
        // until it runs out or is revoked. Making it is the send: Sent and PacketSent are recorded now, opens are LinkOpened.
        packets.MapPost("/{id:guid}/links", async Task<Results<Created<VaultPacketLinkCreatedResponse>, ValidationProblem, NotFound, ProblemHttpResult>> (
            Guid id, Guid entityId, CreateVaultPacketLinkRequest? request, ICurrentUser user, IVaultStore store, IMessageBus bus,
            TimeProvider clock, CancellationToken ct) =>
        {
            if (!user.CanAccess(new EntityId(entityId))) return NotYourPlayer();

            await using var session = store.QuerySession(user.TenantId.Value);
            if (await LoadPacket(session, id, entityId, ct) is not { } packet) return TypedResults.NotFound();
            var (days, daysError) = VaultShareRules.Lifetime(request?.Days);
            if (daysError is not null) return TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["days"] = [daysError] });

            var items = await PacketItemsOf(session, packet.DocumentIds, entityId, Today(clock), ct);
            var included = items.Where(i => VaultPackets.IsIncluded(i.Status)).ToList();
            if (included.Count == 0) return NothingToSend();

            var now = clock.GetUtcNow();
            var token = VaultShareTokens.NewToken();
            var link = new VaultPacketLink
            {
                Id = Guid.CreateVersion7(),
                PacketId = packet.Id,
                EntityId = entityId,
                PacketName = packet.Name,
                DocumentIds = included.Select(i => i.DocumentId).ToList(),
                TokenHash = VaultShareTokens.Hash(token),
                CreatedAt = now,
                CreatedBy = user.UserId,
                ExpiresAt = now.AddDays(days),
            };
            var sent = included.Select(i => new PacketSentDocument(i.DocumentId, i.Document!.Current.Number)).ToList();
            await bus.InvokeForTenantAsync<VaultPacketSentResponse>(user.TenantId.Value,
                new RecordPacketSent(packet.Id, entityId, packet.Name, packet.RecipientLabel, sent, user.UserId, PacketSent.Link, link), ct);

            // The token goes back this once and is never stored, as for a document's link.
            return TypedResults.Created($"/api/documents/packets/{packet.Id}/links?entityId={entityId}",
                new VaultPacketLinkCreatedResponse(VaultPacketLinkResponse.From(link, now), SharedPacketUrl(token),
                    items.Select(i => VaultPackets.Warning(i.Position, i.Document?.Title, i.Status, i.Document?.ExpiresOn)).OfType<string>().ToList()));
        }).WithName("CreateVaultPacketLink");

        packets.MapGet("/{id:guid}/links", async Task<Results<Ok<List<VaultPacketLinkResponse>>, NotFound, ProblemHttpResult>> (
            Guid id, Guid entityId, ICurrentUser user, IVaultStore store, TimeProvider clock, CancellationToken ct) =>
        {
            if (!user.CanAccess(new EntityId(entityId))) return NotYourPlayer();

            await using var session = store.QuerySession(user.TenantId.Value);
            if (await LoadPacket(session, id, entityId, ct) is not { } packet) return TypedResults.NotFound();

            var now = clock.GetUtcNow();
            var links = await session.Query<VaultPacketLink>().Where(l => l.PacketId == packet.Id).ToListAsync(ct);
            return TypedResults.Ok(links.OrderByDescending(l => l.CreatedAt).Select(l => VaultPacketLinkResponse.From(l, now)).ToList());
        }).WithName("ListVaultPacketLinks");

        packets.MapDelete("/{id:guid}/links/{linkId:guid}", async Task<Results<NoContent, NotFound, ProblemHttpResult>> (
            Guid id, Guid linkId, Guid entityId, ICurrentUser user, IVaultStore store, TimeProvider clock, CancellationToken ct) =>
        {
            if (!user.CanAccess(new EntityId(entityId))) return NotYourPlayer();

            await using var session = store.LightweightSession(user.TenantId.Value);
            if (await LoadPacket(session, id, entityId, ct) is not { } packet) return TypedResults.NotFound();
            if (await session.LoadAsync<VaultPacketLink>(linkId, ct) is not { } link || link.PacketId != packet.Id) return TypedResults.NotFound();
            if (link.RevokedAt is not null) return TypedResults.NoContent();

            link.RevokedAt = clock.GetUtcNow();
            session.Store(link);
            await session.SaveChangesAsync(ct);
            return TypedResults.NoContent();
        }).WithName("RevokeVaultPacketLink");

        // The packet link itself: no sign-in, the token is the permission. Unknown, expired and revoked links, and links whose
        // documents are all gone, get the same bare 404.
        group.MapGet("/shared/packets/{token}", async Task<Results<FileContentHttpResult, NotFound>> (
            string token, IVaultStore store, IFileStore files, VaultKeyRing keys, ILoggerFactory loggers, TimeProvider clock,
            HttpResponse response, CancellationToken ct) =>
        {
            Activity.Current?.SetTag("url.path", SharedPacketUrl("{token}"));
            if (!VaultShareTokens.LooksLikeToken(token)) return TypedResults.NotFound();
            var hash = VaultShareTokens.Hash(token);
            var now = clock.GetUtcNow();

            VaultPacketLink? link;
            await using (var lookup = store.QuerySession())
            {
                link = (await lookup.Query<VaultPacketLink>().Where(l => l.AnyTenant() && l.TokenHash == hash).ToListAsync(ct)).SingleOrDefault();
            }
            if (link?.TenantId is not { } tenant || VaultShareRules.StateOf(link.ExpiresAt, link.RevokedAt, now) != VaultShareLinkState.Active)
                return TypedResults.NotFound();

            await using var session = store.LightweightSession(tenant);
            var items = await PacketItemsOf(session, link.DocumentIds, link.EntityId, Today(clock), ct);
            var zip = await BuildPacketZip(files, keys, loggers, tenant, items, ct);
            if (zip.Problem is not null || zip.Sent.Count == 0) return TypedResults.NotFound();

            var byId = items.Where(i => i.Document is not null).ToDictionary(i => i.DocumentId, i => i.Document!);
            foreach (var sent in zip.Sent)
                session.Insert(AuditEntry(byId[sent.DocumentId], VaultAuditAction.LinkOpened, LinkActor, now, sent.Version, link.Id, link.PacketId));
            link.Opens++;
            link.LastOpenedAt = now;
            session.Store(link);
            await session.SaveChangesAsync(ct);

            response.Headers.XContentTypeOptions = "nosniff";
            response.Headers.CacheControl = "no-store";
            response.Headers["X-Robots-Tag"] = "noindex, nofollow";
            response.Headers["Referrer-Policy"] = "no-referrer";
            return TypedResults.File(zip.Bytes!, "application/zip", VaultPackets.ZipName(link.PacketName));
        })
        .AllowAnonymous()
        .WithName("OpenVaultPacketLink");
    }

    /// <summary>Where a packet's share link downloads from, relative to the app.</summary>
    private static string SharedPacketUrl(string token) => $"/api/documents/shared/packets/{token}";

    internal static DateOnly Today(TimeProvider clock) => DateOnly.FromDateTime(clock.GetLocalNow().DateTime);

    private static ProblemHttpResult NothingToSend() => TypedResults.Problem(statusCode: StatusCodes.Status409Conflict,
        title: "None of this packet's documents can go out: they were all deleted. Edit the packet first.");

    /// <summary>The template when it is <paramref name="entityId"/>'s; otherwise null.</summary>
    private static async Task<VaultPacket?> LoadPacket(IQuerySession session, Guid id, Guid entityId, CancellationToken ct) =>
        await session.LoadAsync<VaultPacket>(id, ct) is { } packet && packet.EntityId == entityId ? packet : null;

    /// <summary>
    /// Problems with a create or edit, by field. Every listed document must be one of the entity's live documents, except
    /// those in <paramref name="alreadyListed"/> (kept from before; if deleted since, they are left out when the packet goes out).
    /// </summary>
    private static async Task<Dictionary<string, string[]>> CheckPacketRequest(IQuerySession session, Guid entityId,
        SaveVaultPacketRequest request, HashSet<Guid> alreadyListed, CancellationToken ct)
    {
        var errors = VaultPackets.CheckTemplate(request.Name, request.RecipientLabel, request.DocumentIds);
        if (errors.ContainsKey("documentIds")) return errors;

        var ids = request.DocumentIds!;
        var found = (await session.LoadManyAsync<VaultDocument>(ct, ids.Distinct())).ToDictionary(d => d.Id);
        for (var i = 0; i < ids.Count; i++)
        {
            if (alreadyListed.Contains(ids[i])) continue;
            var document = found.GetValueOrDefault(ids[i]);
            var status = VaultPackets.StatusOf(document, entityId, DateOnly.MinValue);
            if (status == VaultPacketItemStatus.IdDocument)
            {
                errors["documentIds"] = [$"Document {i + 1} is an ID document. ID documents can't go in a vendor packet."];
                break;
            }
            if (status != VaultPacketItemStatus.Ready)
            {
                errors["documentIds"] = [$"Document {i + 1} is not one of this player's documents."];
                break;
            }
        }
        return errors;
    }

    /// <summary>Each listed document, in order, with its state today.</summary>
    private static async Task<List<VaultPacketItem>> PacketItemsOf(IQuerySession session, IReadOnlyList<Guid> ids, Guid entityId,
        DateOnly today, CancellationToken ct)
    {
        var found = ids.Count == 0 ? [] : (await session.LoadManyAsync<VaultDocument>(ct, ids.Distinct())).ToDictionary(d => d.Id);
        return ids.Select((id, i) =>
        {
            var document = found.GetValueOrDefault(id);
            var status = VaultPackets.StatusOf(document, entityId, today);
            // Only the entity's own documents are ever described, even by title.
            return new VaultPacketItem(i + 1, id, status == VaultPacketItemStatus.Missing ? null : document, status);
        }).ToList();
    }

    private sealed record VaultPacketZip(byte[]? Bytes, List<PacketSentDocument> Sent, ProblemHttpResult? Problem);

    /// <summary>
    /// The ZIP of each included document's current version, decrypted, named by its place in the packet. A file gone from
    /// storage is left out like a deleted document; a file that cannot be decrypted stops the packet (Problem).
    /// </summary>
    private static async Task<VaultPacketZip> BuildPacketZip(IFileStore files, VaultKeyRing keys, ILoggerFactory loggers, string tenant,
        List<VaultPacketItem> items, CancellationToken ct)
    {
        var included = items.Where(i => VaultPackets.IsIncluded(i.Status)).ToList();
        var sent = new List<PacketSentDocument>();
        using var buffer = new MemoryStream();
        using (var archive = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var item in included)
            {
                var document = item.Document!;
                var current = document.Current;
                var read = await ReadVersion(files, keys, loggers, tenant, document, current, ct);
                switch (read.Outcome)
                {
                    case VaultReadOutcome.Missing:
                        continue;
                    case VaultReadOutcome.NoKey:
                        return new(null, [], TypedResults.Problem(statusCode: StatusCodes.Status500InternalServerError,
                            title: $"{document.Title} was encrypted with key {current.KeyId}, which is not configured. Add it to Documents:PreviousKeys (docs/inventory.md)."));
                    case VaultReadOutcome.Broken:
                        return new(null, [], TypedResults.Problem(statusCode: StatusCodes.Status500InternalServerError,
                            title: $"{document.Title} could not be decrypted: it was changed in storage or the key is wrong."));
                }

                var entry = archive.CreateEntry(
                    VaultPackets.EntryName(item.Position, items.Count, document.Title, current.FileName, current.ContentType), CompressionLevel.Optimal);
                entry.LastWriteTime = current.UploadedAt;
                await using (var target = await entry.OpenAsync(ct))
                {
                    await target.WriteAsync(read.Plain, ct);
                }
                sent.Add(new PacketSentDocument(document.Id, current.Number));
            }
        }
        return new(buffer.ToArray(), sent, null);
    }
}

/// <summary>One listed document of a packet, at its place (from 1). Document is null when it is not the entity's.</summary>
internal sealed record VaultPacketItem(int Position, Guid DocumentId, VaultDocument? Document, VaultPacketItemStatus Status);

/// <summary>A saved vendor packet of one entity (#28): which documents go out together, in which order.</summary>
public sealed class VaultPacket : ITenanted
{
    public Guid Id { get; set; }
    public string? TenantId { get; set; }
    public Guid EntityId { get; set; }
    public string Name { get; set; } = "";
    /// <summary>Who it is for, as free text (a client's name, say). Nothing links it to the Clients module.</summary>
    public string? RecipientLabel { get; set; }
    /// <summary>The documents, in the packet's order.</summary>
    public List<Guid> DocumentIds { get; set; } = [];
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>A share link of a whole packet (#28). As for a document's link, only the token's SHA-256 is stored.</summary>
public sealed class VaultPacketLink : ITenanted
{
    public Guid Id { get; set; }
    public string? TenantId { get; set; }
    public Guid PacketId { get; set; }
    public Guid EntityId { get; set; }
    /// <summary>The packet's name when the link was made: the ZIP's name.</summary>
    public string PacketName { get; set; } = "";
    /// <summary>The documents that went out, in order. Opening the link gives their current versions.</summary>
    public List<Guid> DocumentIds { get; set; } = [];
    public string TokenHash { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
    public string CreatedBy { get; set; } = "";
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset? RevokedAt { get; set; }
    public int Opens { get; set; }
    public DateTimeOffset? LastOpenedAt { get; set; }
}

/// <summary>Create or edit a packet. The recipient is optional; the documents are the entity's, in order, each once.</summary>
public sealed record SaveVaultPacketRequest(string? Name, string? RecipientLabel, List<Guid>? DocumentIds);

public sealed record VaultPacketResponse(
    Guid Id, Guid EntityId, string Name, string? RecipientLabel, List<Guid> DocumentIds, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt)
{
    public static VaultPacketResponse From(VaultPacket p) =>
        new(p.Id, p.EntityId, p.Name, p.RecipientLabel, [.. p.DocumentIds], p.CreatedAt, p.UpdatedAt);
}

/// <summary>One listed document as it would go out now. Title, type and the rest are null when it is missing.</summary>
/// <param name="EntryName">Its file's name in the ZIP, when it goes in.</param>
public sealed record VaultPacketItemResponse(
    int Position, Guid DocumentId, VaultPacketItemStatus Status, string? Title, VaultDocumentType? Type, int? Version,
    DateOnly? ExpiresOn, string? EntryName);

/// <summary>What the packet's ZIP would hold now, and what to tell the owner before it goes out.</summary>
public sealed record VaultPacketCheckResponse(
    Guid PacketId, List<VaultPacketItemResponse> Items, List<string> Warnings, int Included, string ZipName)
{
    internal static VaultPacketCheckResponse From(VaultPacket packet, List<VaultPacketItem> items) => new(
        packet.Id,
        items.Select(i => new VaultPacketItemResponse(i.Position, i.DocumentId, i.Status, i.Document?.Title, i.Document?.Type,
            i.Document?.Current.Number, i.Document?.ExpiresOn,
            VaultPackets.IsIncluded(i.Status)
                ? VaultPackets.EntryName(i.Position, items.Count, i.Document!.Title, i.Document.Current.FileName, i.Document.Current.ContentType)
                : null)).ToList(),
        items.Select(i => VaultPackets.Warning(i.Position, i.Document?.Title, i.Status, i.Document?.ExpiresOn)).OfType<string>().ToList(),
        items.Count(i => VaultPackets.IsIncluded(i.Status)),
        VaultPackets.ZipName(packet.Name));
}

/// <summary>Optional: the link lasts <see cref="VaultShareRules.DefaultDays"/> days unless another lifetime is given.</summary>
public sealed record CreateVaultPacketLinkRequest(int? Days);

/// <summary>The new link and its URL, shown this once, with the warnings that applied when it was made.</summary>
public sealed record VaultPacketLinkCreatedResponse(VaultPacketLinkResponse Link, string Url, List<string> Warnings);

public sealed record VaultPacketLinkResponse(
    Guid Id, int Documents, DateTimeOffset CreatedAt, string CreatedBy, DateTimeOffset ExpiresAt, DateTimeOffset? RevokedAt,
    VaultShareLinkState State, int Opens, DateTimeOffset? LastOpenedAt)
{
    public static VaultPacketLinkResponse From(VaultPacketLink l, DateTimeOffset now) => new(
        l.Id, l.DocumentIds.Count, l.CreatedAt, l.CreatedBy, l.ExpiresAt, l.RevokedAt, VaultShareRules.StateOf(l.ExpiresAt, l.RevokedAt, now),
        l.Opens, l.LastOpenedAt);
}

/// <summary>A document that went out in a packet, and the version it went out as.</summary>
public sealed record PacketSentDocument(Guid DocumentId, int Version);

/// <summary>
/// Record that a packet went out: Sent in each document's audit log, PacketSent through the outbox, and the packet's new
/// share link when it went out as one, all in one transaction. Run for the packet's tenant.
/// </summary>
public sealed record RecordPacketSent(
    Guid PacketId, Guid EntityId, string PacketName, string? RecipientLabel, List<PacketSentDocument> Documents, string Actor, string Via,
    VaultPacketLink? NewLink);

public sealed record VaultPacketSentResponse(Guid SendId, DateTimeOffset SentAt);

[MartenStore(typeof(IVaultStore))]
public static class RecordPacketSentHandler
{
    [Transactional]
    public static (VaultPacketSentResponse, OutgoingMessages) Handle(RecordPacketSent command, IDocumentSession session, TimeProvider clock)
    {
        var now = clock.GetUtcNow();
        if (command.NewLink is { } link) session.Insert(link);
        foreach (var d in command.Documents)
        {
            // Insert (never Store): the audit log is append-only.
            session.Insert(new VaultAuditEntry
            {
                Id = Guid.CreateVersion7(),
                DocumentId = d.DocumentId,
                EntityId = command.EntityId,
                Action = VaultAuditAction.Sent,
                At = now,
                Actor = command.Actor,
                Version = d.Version,
                LinkId = command.NewLink?.Id,
                PacketId = command.PacketId,
            });
        }

        var sent = new PacketSent(Guid.CreateVersion7(), session.TenantId, command.EntityId, command.PacketId, command.PacketName,
            command.RecipientLabel, command.Documents.Select(d => d.DocumentId).ToList(), command.Via, now);
        return (new VaultPacketSentResponse(sent.SendId, now), new OutgoingMessages { sent });
    }
}
