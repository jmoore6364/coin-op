using CoinOp.Contracts.Intake;
using CoinOp.SharedKernel.Tenancy;
using Marten;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Wolverine;

namespace CoinOp.Documents;

public sealed partial class DocumentsModule
{
    static partial void ConfigureStore(StoreOptions opts)
    {
        opts.Schema.For<IntakeResult>().Identity(x => x.Id);
        ConfigureReceipts(opts);
        ConfigureMailbox(opts);
        ConfigureStatementPdfs(opts);
        ConfigureInventory(opts);
        ConfigureSharing(opts);
        ConfigurePackets(opts);
        ConfigureReview(opts);
    }

    static partial void MapRoutes(RouteGroupBuilder group)
    {
        MapReceiptRoutes(group);
        MapMailboxRoutes(group);
        MapStatementPdfRoutes(group);
        MapInventoryRoutes(group);
        MapSharingRoutes(group);
        MapPowerUpRoutes(group);
        MapExpiryRoutes(group);
        MapPacketRoutes(group);
        MapReviewRoutes(group);

        // Phase 0 smoke test of the microservice path: API -> RabbitMQ -> intake worker -> RabbitMQ -> API.
        group.MapPost("/intake-ping", async Task<Results<Accepted<IntakePingAccepted>, ProblemHttpResult>> (
            Guid entityId, ICurrentUser user, IMessageBus bus) =>
        {
            if (!user.CanAccess(new EntityId(entityId)))
            {
                return TypedResults.Problem(statusCode: StatusCodes.Status403Forbidden, title: "That player is not on this account.");
            }

            var request = new IntakeRequested(
                RequestId: Guid.NewGuid(),
                TenantId: user.TenantId.Value,
                EntityId: entityId,
                DocumentId: Guid.NewGuid(),
                FileName: "ping.txt",
                ContentType: "text/plain",
                RequestedAt: DateTimeOffset.UtcNow);

            await bus.PublishAsync(request, new DeliveryOptions { TenantId = user.TenantId.Value });
            return TypedResults.Accepted("/api/documents/intake-results", new IntakePingAccepted(request.RequestId));
        }).WithName("PingIntake");

        group.MapGet("/intake-results", async (ICurrentUser user, IVaultStore store, CancellationToken ct) =>
        {
            await using var session = store.QuerySession(user.TenantId.Value);
            var results = await session.Query<IntakeResult>()
                .OrderByDescending(x => x.CompletedAt)
                .Take(20)
                .ToListAsync(ct);
            return TypedResults.Ok(results.Select(r => new IntakeResultResponse(
                r.Id, r.EntityId, r.DocumentId, r.DocumentKind, r.FieldCount, r.SuggestedDeadlineCount, r.CompletedAt)).ToList());
        }).WithName("ListIntakeResults");
    }
}

public sealed record IntakePingAccepted(Guid RequestId);

public sealed record IntakeResultResponse(
    Guid Id, Guid EntityId, Guid DocumentId, string DocumentKind, int FieldCount, int SuggestedDeadlineCount, DateTimeOffset CompletedAt);

/// <summary>What the intake worker sent back for one file.</summary>
public sealed class IntakeResult
{
    public Guid Id { get; set; }
    public Guid EntityId { get; set; }
    public Guid DocumentId { get; set; }
    public string DocumentKind { get; set; } = "";
    public int FieldCount { get; set; }
    public int SuggestedDeadlineCount { get; set; }
    public DateTimeOffset CompletedAt { get; set; }
}

/// <summary>
/// Handles results coming back from the extracted intake worker: for an Inventory document (#47) waiting on this very request,
/// moves its intake status on; anything else (the Phase 0 ping) is kept as a result for the intake worker test on Home. A link
/// that ran out is sent again once with a fresh link. Repeated or older answers change nothing. What was read never comes
/// this way (#50): it is <see cref="DocumentClassified"/>, so an IntakeCompleted saying "Read" leaves the document waiting.
/// </summary>
public static class IntakeCompletedHandler
{
    public static async Task Handle(IntakeCompleted message, IVaultStore store, IMessageBus bus, CancellationToken ct)
    {
        var sendAgain = false;
        await using (var session = store.LightweightSession(message.TenantId))
        {
            var document = await session.LoadAsync<VaultDocument>(message.DocumentId, ct);
            if (document is null)
            {
                // Not an Inventory document (the Phase 0 ping): the result is kept for the intake worker test on Home.
                session.Store(new IntakeResult
                {
                    Id = message.RequestId,
                    EntityId = message.EntityId,
                    DocumentId = message.DocumentId,
                    DocumentKind = message.DocumentKind,
                    FieldCount = message.Fields.Count,
                    SuggestedDeadlineCount = message.SuggestedDeadlines.Count,
                    CompletedAt = message.CompletedAt,
                });
            }
            else if (VaultIntake.IsAwaited(document, message) && message.Outcome != IntakeOutcomes.Read)
            {
                if (VaultIntake.StatusAfter(message.Outcome, document.IntakeLinkRetries) is { } status)
                {
                    VaultIntake.Record(document, message, status);
                    session.Store(document);
                }
                else
                {
                    sendAgain = true;
                }
            }
            await session.SaveChangesAsync(ct);
        }

        if (sendAgain)
            await bus.InvokeForTenantAsync<VaultDocumentResponse>(message.TenantId, new SendVaultDocumentToIntake(message.DocumentId, Retry: true), ct);
    }
}
