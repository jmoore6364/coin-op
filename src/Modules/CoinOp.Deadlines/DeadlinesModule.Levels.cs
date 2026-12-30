using CoinOp.SharedKernel.Tenancy;
using Marten;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;

namespace CoinOp.Deadlines;

// Levels (#31): deadlines per entity (filings, renewals, client requirements, tasks), each optionally repeating monthly,
// quarterly or yearly. Every route names the entity: a player not on the account is 403, a deadline not of that player is 404.
public sealed partial class DeadlinesModule
{
    static partial void ConfigureStore(StoreOptions opts)
    {
        // Completing the same deadline twice at once must not make two next occurrences: the second save gets 409.
        opts.Schema.For<Deadline>()
            .Identity(x => x.Id)
            .Index(x => x.EntityId)
            .UseOptimisticConcurrency(true);
        ConfigureSources(opts);
    }

    static partial void MapRoutes(RouteGroupBuilder group)
    {
        group.MapGet("/", async Task<Results<Ok<List<DeadlineResponse>>, ProblemHttpResult>> (
            Guid entityId, DeadlineStatus? status, ICurrentUser user, IDeadlinesStore store, TimeProvider clock, CancellationToken ct) =>
        {
            if (!user.CanAccess(new EntityId(entityId))) return NotYourPlayer();

            var wanted = status ?? DeadlineStatus.Open;
            var today = Today(clock);
            await using var session = store.QuerySession(user.TenantId.Value);
            // Status is filtered here, not in SQL: enums are stored as strings. One entity's list is small.
            var list = await session.Query<Deadline>().Where(d => d.EntityId == entityId).ToListAsync(ct);
            var matching = list.Where(d => d.Status == wanted);
            // Open: soonest first. Done or skipped: the latest first.
            var ordered = wanted == DeadlineStatus.Open
                ? matching.OrderBy(d => d.DueDate).ThenBy(d => d.Title, StringComparer.OrdinalIgnoreCase)
                : matching.OrderByDescending(d => d.DueDate).ThenBy(d => d.Title, StringComparer.OrdinalIgnoreCase);
            return TypedResults.Ok(ordered.Select(d => DeadlineResponse.From(d, today)).ToList());
        }).WithName("ListDeadlines");

        group.MapGet("/{id:guid}", async Task<Results<Ok<DeadlineResponse>, NotFound, ProblemHttpResult>> (
            Guid id, Guid entityId, ICurrentUser user, IDeadlinesStore store, TimeProvider clock, CancellationToken ct) =>
        {
            if (!user.CanAccess(new EntityId(entityId))) return NotYourPlayer();
            await using var session = store.QuerySession(user.TenantId.Value);
            return await Load(session, id, entityId, ct) is { } deadline
                ? TypedResults.Ok(DeadlineResponse.From(deadline, Today(clock)))
                : TypedResults.NotFound();
        }).WithName("GetDeadline");

        group.MapPost("/", async Task<Results<Created<DeadlineResponse>, ValidationProblem, ProblemHttpResult>> (
            Guid entityId, DeadlineDetails details, ICurrentUser user, IDeadlinesStore store, TimeProvider clock, CancellationToken ct) =>
        {
            if (!user.CanAccess(new EntityId(entityId))) return NotYourPlayer();
            var errors = DeadlineRules.Validate(details);
            if (errors.Count > 0) return TypedResults.ValidationProblem(errors);

            var now = clock.GetUtcNow();
            var deadline = new Deadline { Id = Guid.CreateVersion7(), EntityId = entityId, CreatedAt = now };
            deadline.Apply(details, now);

            await using var session = store.LightweightSession(user.TenantId.Value);
            session.Store(deadline);
            await session.SaveChangesAsync(ct);

            return TypedResults.Created($"/api/deadlines/{deadline.Id}?entityId={entityId}", DeadlineResponse.From(deadline, Today(clock)));
        }).WithName("CreateDeadline");

        group.MapPut("/{id:guid}", async Task<Results<Ok<DeadlineResponse>, ValidationProblem, NotFound, ProblemHttpResult>> (
            Guid id, Guid entityId, DeadlineDetails details, ICurrentUser user, IDeadlinesStore store, TimeProvider clock, CancellationToken ct) =>
        {
            if (!user.CanAccess(new EntityId(entityId))) return NotYourPlayer();
            var errors = DeadlineRules.Validate(details);
            if (errors.Count > 0) return TypedResults.ValidationProblem(errors);

            await using var session = store.LightweightSession(user.TenantId.Value);
            if (await Load(session, id, entityId, ct) is not { } deadline) return TypedResults.NotFound();
            if (deadline.Status != DeadlineStatus.Open)
                return TypedResults.Problem(statusCode: StatusCodes.Status409Conflict, title: "Only an open deadline can be edited.");

            deadline.Apply(details, clock.GetUtcNow());
            session.Store(deadline);
            if (await Save(session, ct) is { } conflict) return conflict;
            return TypedResults.Ok(DeadlineResponse.From(deadline, Today(clock)));
        }).WithName("UpdateDeadline");

        group.MapPost("/{id:guid}/complete", (Guid id, Guid entityId, ICurrentUser user, IDeadlinesStore store, TimeProvider clock, CancellationToken ct) =>
            Close(id, entityId, DeadlineStatus.Done, user, store, clock, ct)).WithName("CompleteDeadline");

        group.MapPost("/{id:guid}/skip", (Guid id, Guid entityId, ICurrentUser user, IDeadlinesStore store, TimeProvider clock, CancellationToken ct) =>
            Close(id, entityId, DeadlineStatus.Skipped, user, store, clock, ct)).WithName("SkipDeadline");

        group.MapDelete("/{id:guid}", async Task<Results<NoContent, NotFound, ProblemHttpResult>> (
            Guid id, Guid entityId, ICurrentUser user, IDeadlinesStore store, CancellationToken ct) =>
        {
            if (!user.CanAccess(new EntityId(entityId))) return NotYourPlayer();
            await using var session = store.LightweightSession(user.TenantId.Value);
            if (await Load(session, id, entityId, ct) is not { } deadline) return TypedResults.NotFound();
            session.Delete(deadline);
            if (await Save(session, ct) is { } conflict) return conflict;
            return TypedResults.NoContent();
        }).WithName("DeleteDeadline");

        MapLevelsRoutes(group);
        MapSourceRoutes(group);
    }

    /// <summary>Done or skipped: closes an open deadline and, when it recurs, adds the next occurrence in the same save.</summary>
    private static async Task<Results<Ok<DeadlineClosedResponse>, NotFound, ProblemHttpResult>> Close(
        Guid id, Guid entityId, DeadlineStatus status, ICurrentUser user, IDeadlinesStore store, TimeProvider clock, CancellationToken ct)
    {
        if (!user.CanAccess(new EntityId(entityId))) return NotYourPlayer();

        await using var session = store.LightweightSession(user.TenantId.Value);
        if (await Load(session, id, entityId, ct) is not { } deadline) return TypedResults.NotFound();
        if (deadline.Status != DeadlineStatus.Open)
            return TypedResults.Problem(statusCode: StatusCodes.Status409Conflict,
                title: deadline.Status == DeadlineStatus.Done ? "That deadline is already done." : "That deadline was already skipped.");

        var today = Today(clock);
        var next = deadline.Close(status, today, clock.GetUtcNow());
        session.Store(deadline);
        if (next is not null) session.Insert(next);
        if (await Save(session, ct) is { } conflict) return conflict;

        return TypedResults.Ok(new DeadlineClosedResponse(
            DeadlineResponse.From(deadline, today), next is null ? null : DeadlineResponse.From(next, today)));
    }

    private static async Task<ProblemHttpResult?> Save(IDocumentSession session, CancellationToken ct)
    {
        try
        {
            await session.SaveChangesAsync(ct);
            return null;
        }
        catch (JasperFx.ConcurrencyException)
        {
            return TypedResults.Problem(statusCode: StatusCodes.Status409Conflict,
                title: "The deadline changed at the same time. Reload it and try again.");
        }
    }

    private static async Task<Deadline?> Load(IQuerySession session, Guid id, Guid entityId, CancellationToken ct) =>
        await session.LoadAsync<Deadline>(id, ct) is { } d && d.EntityId == entityId ? d : null;

    /// <summary>The owner's calendar day.</summary>
    internal static DateOnly Today(TimeProvider clock) => DateOnly.FromDateTime(clock.GetLocalNow().DateTime);

    private static ProblemHttpResult NotYourPlayer() =>
        TypedResults.Problem(statusCode: StatusCodes.Status403Forbidden, title: "That player is not on this account.");
}
