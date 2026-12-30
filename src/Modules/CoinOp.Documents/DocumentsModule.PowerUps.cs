using CoinOp.Documents.Vault;
using CoinOp.SharedKernel.Tenancy;
using Marten;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;

namespace CoinOp.Documents;

// Inventory (#27): power-ups. The owner pins the documents people keep asking for (the W-9, the certificate of insurance, good
// standing) to the top of an entity's Inventory, in an order they choose, for one-click download or share link. The links and
// downloads themselves are the ones of #25 and #26, so they land in the audit log as usual. Power-ups are per entity only.
public sealed partial class DocumentsModule
{
    private static void MapPowerUpRoutes(RouteGroupBuilder group)
    {
        var vault = group.MapGroup("/vault");

        vault.MapGet("/power-ups", async Task<Results<Ok<List<VaultDocumentResponse>>, ProblemHttpResult>> (
            Guid entityId, ICurrentUser user, IVaultStore store, TimeProvider clock, CancellationToken ct) =>
        {
            if (!user.CanAccess(new EntityId(entityId))) return NotYourPlayer();

            var today = Today(clock);
            await using var session = store.QuerySession(user.TenantId.Value);
            return TypedResults.Ok(InOrder(await PowerUpsOf(session, entityId, ct)).Select(d => VaultDocumentResponse.From(d, today)).ToList());
        }).WithName("ListVaultPowerUps");

        // Pins the document at a position (last when none is given), or moves it there when it is pinned already.
        // Gives the entity's power-ups in their new order.
        vault.MapPut("/{id:guid}/power-up", async Task<Results<Ok<List<VaultDocumentResponse>>, ValidationProblem, NotFound, ProblemHttpResult>> (
            Guid id, Guid entityId, PinVaultPowerUpRequest? request, ICurrentUser user, IVaultStore store, TimeProvider clock,
            CancellationToken ct) =>
        {
            if (!user.CanAccess(new EntityId(entityId))) return NotYourPlayer();

            await using var session = store.LightweightSession(user.TenantId.Value);
            if (await LoadLive(session, id, entityId, ct) is not { } document) return TypedResults.NotFound();
            if (request?.Position is < 0)
                return TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["position"] = ["The position starts at 0."] });
            // ID documents (#30) are never one click away.
            if (VaultIdDocuments.IsIdDocument(document.Type))
                return TypedResults.Problem(statusCode: StatusCodes.Status409Conflict, title: "ID documents can't be power-ups.");

            var pinned = await PowerUpsOf(session, entityId, ct);
            var order = InOrder(pinned).Select(d => d.Id).ToList();
            if (VaultPowerUps.IsFull(order, document.Id))
                return TypedResults.Problem(statusCode: StatusCodes.Status409Conflict,
                    title: $"There are already {VaultPowerUps.Max} power-ups. Unpin one first.");

            var saved = await SavePowerUps(session, pinned, document, VaultPowerUps.Pin(order, document.Id, request?.Position), Today(clock), ct);
            if (saved is null) return Clashed();
            return TypedResults.Ok(saved);
        }).WithName("PinVaultPowerUp");

        // Unpins the document; unpinning one that is not pinned changes nothing. Gives the power-ups left, in order.
        vault.MapDelete("/{id:guid}/power-up", async Task<Results<Ok<List<VaultDocumentResponse>>, NotFound, ProblemHttpResult>> (
            Guid id, Guid entityId, ICurrentUser user, IVaultStore store, TimeProvider clock, CancellationToken ct) =>
        {
            if (!user.CanAccess(new EntityId(entityId))) return NotYourPlayer();

            await using var session = store.LightweightSession(user.TenantId.Value);
            if (await LoadLive(session, id, entityId, ct) is not { } document) return TypedResults.NotFound();

            var pinned = await PowerUpsOf(session, entityId, ct);
            var order = InOrder(pinned).Select(d => d.Id).ToList();
            var saved = await SavePowerUps(session, pinned, document, VaultPowerUps.Unpin(order, document.Id), Today(clock), ct);
            if (saved is null) return Clashed();
            return TypedResults.Ok(saved);
        }).WithName("UnpinVaultPowerUp");
    }

    /// <summary>
    /// Writes the new positions, 0, 1, 2… in <paramref name="order"/>, and null for <paramref name="document"/> when it is left out.
    /// Every pinned document is stored again, so two changes to the same strip at once cannot both win: the second gets null (409).
    /// </summary>
    private static async Task<List<VaultDocumentResponse>?> SavePowerUps(
        IDocumentSession session, List<VaultDocument> pinned, VaultDocument document, List<Guid> order, DateOnly today, CancellationToken ct)
    {
        // The document as loaded by id, so its version is the one checked; the others from the query.
        var byId = pinned.Where(d => d.Id != document.Id).ToDictionary(d => d.Id);
        byId[document.Id] = document;
        document.PowerUpPosition = null;
        for (var i = 0; i < order.Count; i++) byId[order[i]].PowerUpPosition = i;
        foreach (var d in byId.Values) session.Store(d);

        try
        {
            await session.SaveChangesAsync(ct);
        }
        catch (JasperFx.ConcurrencyException)
        {
            return null;
        }
        return order.Select(x => VaultDocumentResponse.From(byId[x], today)).ToList();
    }

    private static ProblemHttpResult Clashed() => TypedResults.Problem(statusCode: StatusCodes.Status409Conflict,
        title: "The power-ups changed at the same time. Reload the page and try again.");

    /// <summary>The entity's pinned documents that are not deleted, in no order. ID documents (#30) never count as pinned.</summary>
    private static async Task<List<VaultDocument>> PowerUpsOf(IQuerySession session, Guid entityId, CancellationToken ct) =>
        (await session.Query<VaultDocument>()
            .Where(d => d.EntityId == entityId && d.DeletedAt == null && d.PowerUpPosition != null)
            .ToListAsync(ct))
        .Where(d => d.Versions.Count > 0 && !VaultIdDocuments.IsIdDocument(d.Type))
        .ToList();

    private static List<VaultDocument> InOrder(List<VaultDocument> pinned)
    {
        var byId = pinned.ToDictionary(d => d.Id);
        return VaultPowerUps.Order(pinned.Select(d => (d.Id, d.PowerUpPosition!.Value, d.CreatedAt))).Select(x => byId[x]).ToList();
    }
}

/// <summary>Where to put the power-up, from 0; left out, it goes last (or stays where it is when it is pinned already).</summary>
public sealed record PinVaultPowerUpRequest(int? Position);
