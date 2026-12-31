using CoinOp.SharedKernel.Tenancy;
using JasperFx;
using JasperFx.Events.Projections;
using Marten;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;
using Wolverine;

namespace CoinOp.Clients;

// Worlds (#38): clients per entity and their contracts. Every route names the entity: a player not on the account is 403,
// a client or contract that is not that player's (or does not exist) is 404. The contract rules are in ContractRules.
public sealed partial class ClientsModule
{
    static partial void ConfigureStore(StoreOptions opts)
    {
        opts.Schema.For<Client>()
            .Identity(x => x.Id)
            .Index(x => x.EntityId)
            .UseOptimisticConcurrency(true);
        ConfigureContracts(opts);
        ConfigureExpectedPayments(opts);
        ConfigureMatching(opts);
        ConfigureRequirements(opts);
    }

    private static void ConfigureContracts(StoreOptions opts)
    {
        opts.Events.AddEventType<ContractDrafted>();
        opts.Events.AddEventType<ContractSigned>();
        opts.Events.AddEventType<RateChanged>();
        opts.Events.AddEventType<ContractRenewed>();
        opts.Events.AddEventType<ContractEnded>();
        opts.Projections.Snapshot<Contract>(SnapshotLifecycle.Inline);
        opts.Schema.For<Contract>()
            .Index(x => x.EntityId)
            .Index(x => x.ClientId);
    }

    static partial void MapRoutes(RouteGroupBuilder group)
    {
        MapClientRoutes(group);
        MapContractRoutes(group);
        MapExpectedPaymentRoutes(group);
        MapMatchingRoutes(group);
        MapProgressRoutes(group);
        MapRequirementRoutes(group);
    }

    private static void MapClientRoutes(RouteGroupBuilder group)
    {
        group.MapGet("/", async Task<Results<Ok<List<ClientResponse>>, ProblemHttpResult>> (
            Guid entityId, ICurrentUser user, IClientsStore store, CancellationToken ct) =>
        {
            if (!user.CanAccess(new EntityId(entityId))) return NotYourPlayer();
            await using var session = store.QuerySession(user.TenantId.Value);
            var clients = await session.Query<Client>().Where(c => c.EntityId == entityId).ToListAsync(ct);
            var contracts = await session.Query<Contract>().Where(c => c.EntityId == entityId).ToListAsync(ct);
            return TypedResults.Ok(clients.OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
                .Select(c => ClientResponse.From(c, contracts)).ToList());
        }).WithName("ListClients");

        group.MapGet("/{id:guid}", async Task<Results<Ok<ClientResponse>, NotFound, ProblemHttpResult>> (
            Guid id, Guid entityId, ICurrentUser user, IClientsStore store, CancellationToken ct) =>
        {
            if (!user.CanAccess(new EntityId(entityId))) return NotYourPlayer();
            await using var session = store.QuerySession(user.TenantId.Value);
            if (await LoadClient(session, id, entityId, ct) is not { } client) return TypedResults.NotFound();
            return TypedResults.Ok(ClientResponse.From(client, await ContractsOf(session, client, ct)));
        }).WithName("GetClient");

        group.MapPost("/", async Task<Results<Created<ClientResponse>, ValidationProblem, ProblemHttpResult>> (
            Guid entityId, ClientDetails details, ICurrentUser user, IClientsStore store, TimeProvider clock, CancellationToken ct) =>
        {
            if (!user.CanAccess(new EntityId(entityId))) return NotYourPlayer();
            await using var session = store.LightweightSession(user.TenantId.Value);
            await LockClientsOf(session, entityId, ct);
            var others = await session.Query<Client>().Where(c => c.EntityId == entityId).ToListAsync(ct);
            var errors = ClientRules.Validate(details, others);
            if (errors.Count > 0) return TypedResults.ValidationProblem(errors);

            var now = clock.GetUtcNow();
            var client = new Client { Id = Guid.CreateVersion7(), EntityId = entityId, CreatedAt = now };
            client.Apply(details, now);
            session.Insert(client);
            await session.SaveChangesAsync(ct);
            return TypedResults.Created($"/api/clients/{client.Id}?entityId={entityId}", ClientResponse.From(client, []));
        }).WithName("CreateClient");

        group.MapPut("/{id:guid}", async Task<Results<Ok<ClientResponse>, ValidationProblem, NotFound, ProblemHttpResult>> (
            Guid id, Guid entityId, ClientDetails details, ICurrentUser user, IClientsStore store, TimeProvider clock, CancellationToken ct) =>
        {
            if (!user.CanAccess(new EntityId(entityId))) return NotYourPlayer();
            await using var session = store.LightweightSession(user.TenantId.Value);
            await LockClientsOf(session, entityId, ct);
            if (await LoadClient(session, id, entityId, ct) is not { } client) return TypedResults.NotFound();
            var others = await session.Query<Client>().Where(c => c.EntityId == entityId && c.Id != id).ToListAsync(ct);
            var errors = ClientRules.Validate(details, others);
            if (errors.Count > 0) return TypedResults.ValidationProblem(errors);

            client.Apply(details, clock.GetUtcNow());
            session.Store(client);
            if (await Save(session, ct) is { } conflict) return conflict;
            return TypedResults.Ok(ClientResponse.From(client, await ContractsOf(session, client, ct)));
        }).WithName("UpdateClient");

        // A client with contracts keeps them: delete is only for one added by mistake.
        group.MapDelete("/{id:guid}", async Task<Results<NoContent, NotFound, ProblemHttpResult>> (
            Guid id, Guid entityId, ICurrentUser user, IClientsStore store, CancellationToken ct) =>
        {
            if (!user.CanAccess(new EntityId(entityId))) return NotYourPlayer();
            await using var session = store.LightweightSession(user.TenantId.Value);
            if (await LoadClient(session, id, entityId, ct) is not { } client) return TypedResults.NotFound();
            if ((await ContractsOf(session, client, ct)).Count > 0)
                return TypedResults.Problem(statusCode: StatusCodes.Status409Conflict,
                    title: "That client has contracts, so it can't be deleted. End its contracts instead.");
            session.Delete(client);
            // Its requirements (#42) go with it.
            session.DeleteWhere<ClientRequirement>(r => r.ClientId == client.Id && r.EntityId == entityId);
            if (await Save(session, ct) is { } conflict) return conflict;
            return TypedResults.NoContent();
        }).WithName("DeleteClient");
    }

    private static void MapContractRoutes(RouteGroupBuilder group)
    {
        group.MapGet("/{clientId:guid}/contracts", async Task<Results<Ok<List<ContractResponse>>, NotFound, ProblemHttpResult>> (
            Guid clientId, Guid entityId, ICurrentUser user, IClientsStore store, CancellationToken ct) =>
        {
            if (!user.CanAccess(new EntityId(entityId))) return NotYourPlayer();
            await using var session = store.QuerySession(user.TenantId.Value);
            if (await LoadClient(session, clientId, entityId, ct) is not { } client) return TypedResults.NotFound();
            // Status is sorted here, not in SQL: enums are stored as strings. Drafts and active ones first, then ended; newest start first.
            var list = await ContractsOf(session, client, ct);
            return TypedResults.Ok(list.OrderBy(c => c.Status == ContractStatus.Ended).ThenByDescending(c => c.StartDate)
                .ThenBy(c => c.Title, StringComparer.OrdinalIgnoreCase).Select(ContractResponse.From).ToList());
        }).WithName("ListClientContracts");

        group.MapPost("/{clientId:guid}/contracts", async Task<Results<Created<ContractResponse>, ValidationProblem, NotFound, ProblemHttpResult>> (
            Guid clientId, Guid entityId, DraftContractRequest request, ICurrentUser user, IClientsStore store, TimeProvider clock, CancellationToken ct) =>
        {
            if (!user.CanAccess(new EntityId(entityId))) return NotYourPlayer();
            await using var session = store.LightweightSession(user.TenantId.Value);
            if (await LoadClient(session, clientId, entityId, ct) is null) return TypedResults.NotFound();
            var errors = ContractRules.ValidateDraft(request);
            if (errors.Count > 0) return TypedResults.ValidationProblem(errors);

            var e = new ContractDrafted(Guid.CreateVersion7(), clientId, entityId, request.Title.Trim(), request.StartDate, request.EndDate,
                ContractRules.Clean(request.Terms), clock.GetUtcNow());
            session.Events.StartStream<Contract>(e.ContractId, e);
            await session.SaveChangesAsync(ct);
            var saved = await session.LoadAsync<Contract>(e.ContractId, ct);
            return TypedResults.Created($"/api/clients/contracts/{e.ContractId}?entityId={entityId}", ContractResponse.From(saved!));
        }).WithName("DraftContract");

        var contracts = group.MapGroup("/contracts");

        contracts.MapGet("/{id:guid}", async Task<Results<Ok<ContractResponse>, NotFound, ProblemHttpResult>> (
            Guid id, Guid entityId, ICurrentUser user, IClientsStore store, CancellationToken ct) =>
        {
            if (!user.CanAccess(new EntityId(entityId))) return NotYourPlayer();
            await using var session = store.QuerySession(user.TenantId.Value);
            return await session.LoadAsync<Contract>(id, ct) is { } c && c.EntityId == entityId
                ? TypedResults.Ok(ContractResponse.From(c))
                : TypedResults.NotFound();
        }).WithName("GetContract");

        contracts.MapPost("/{id:guid}/sign", (Guid id, Guid entityId, SignContractRequest request, ICurrentUser user, IClientsStore store, IMessageBus bus, ILogger<ClientsModule> log, TimeProvider clock, CancellationToken ct) =>
            Append(id, entityId, user, store, bus, log, ct, ContractRules.CannotSign, c => ContractRules.ValidateSign(c, request),
                _ => new ContractSigned(id, request.SignedOn, clock.GetUtcNow()))).WithName("SignContract");

        contracts.MapPost("/{id:guid}/rate", (Guid id, Guid entityId, ChangeRateRequest request, ICurrentUser user, IClientsStore store, IMessageBus bus, ILogger<ClientsModule> log, TimeProvider clock, CancellationToken ct) =>
            Append(id, entityId, user, store, bus, log, ct, ContractRules.CannotChangeRate, c => ContractRules.ValidateRateChange(c, request),
                _ => new RateChanged(id, request.EffectiveOn, ContractRules.Clean(request.Terms), clock.GetUtcNow()))).WithName("ChangeContractRate");

        contracts.MapPost("/{id:guid}/renew", (Guid id, Guid entityId, RenewContractRequest request, ICurrentUser user, IClientsStore store, IMessageBus bus, ILogger<ClientsModule> log, TimeProvider clock, CancellationToken ct) =>
            Append(id, entityId, user, store, bus, log, ct, ContractRules.CannotRenew, c => ContractRules.ValidateRenew(c, request),
                _ => new ContractRenewed(id, request.NewEndDate, request.Terms is null ? null : ContractRules.Clean(request.Terms), clock.GetUtcNow())))
            .WithName("RenewContract");

        contracts.MapPost("/{id:guid}/end", (Guid id, Guid entityId, EndContractRequest request, ICurrentUser user, IClientsStore store, IMessageBus bus, ILogger<ClientsModule> log, TimeProvider clock, CancellationToken ct) =>
            Append(id, entityId, user, store, bus, log, ct, ContractRules.CannotEnd, c => ContractRules.ValidateEnd(c, request),
                _ => new ContractEnded(id, request.EndedOn, request.Reason.Trim(), clock.GetUtcNow()))).WithName("EndContract");
    }

    /// <summary>
    /// Appends one event to a contract's stream: 404 when it is not this player's, 409 when the rules refuse the transition
    /// or the contract changed at the same time, a validation problem for bad input. Then its expected payments are made again.
    /// </summary>
    private static async Task<Results<Ok<ContractResponse>, ValidationProblem, NotFound, ProblemHttpResult>> Append(
        Guid id, Guid entityId, ICurrentUser user, IClientsStore store, IMessageBus bus, ILogger log, CancellationToken ct,
        Func<Contract, string?> refuse, Func<Contract, Dictionary<string, string[]>> validate, Func<Contract, object> change)
    {
        if (!user.CanAccess(new EntityId(entityId))) return NotYourPlayer();
        await using var session = store.LightweightSession(user.TenantId.Value);
        var stream = await session.Events.FetchForWriting<Contract>(id, ct);
        if (stream.Aggregate is not { } contract || contract.EntityId != entityId) return TypedResults.NotFound();
        if (refuse(contract) is { } why) return TypedResults.Problem(statusCode: StatusCodes.Status409Conflict, title: why);
        var errors = validate(contract);
        if (errors.Count > 0) return TypedResults.ValidationProblem(errors);

        stream.AppendOne(change(contract));
        if (await Save(session, ct) is { } conflict) return conflict;
        await FollowWithExpectedPayments(user.TenantId.Value, id, bus, log, ct);
        return TypedResults.Ok(ContractResponse.From((await session.LoadAsync<Contract>(id, ct))!));
    }

    /// <summary>
    /// Its expected payments follow the change (#39), at once so the reply and the list agree. The change is saved already, so
    /// a failure here is not the user's: it is logged and the same command goes to the durable local queue, which tries again.
    /// </summary>
    private static async Task FollowWithExpectedPayments(string tenantId, Guid contractId, IMessageBus bus, ILogger log, CancellationToken ct)
    {
        var command = new GenerateExpectedPayments(contractId);
        try
        {
            await bus.InvokeForTenantAsync(tenantId, command, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogError(ex, "Making the expected payments of contract {ContractId} failed; queued to try again", contractId);
            try
            {
                await bus.PublishAsync(command, new DeliveryOptions { TenantId = tenantId });
            }
            catch (Exception again) when (again is not OperationCanceledException)
            {
                log.LogError(again, "Queueing the expected payments of contract {ContractId} failed; the daily sweep makes them", contractId);
            }
        }
    }

    private static async Task<ProblemHttpResult?> Save(IDocumentSession session, CancellationToken ct)
    {
        try
        {
            await session.SaveChangesAsync(ct);
            return null;
        }
        catch (ConcurrencyException)
        {
            return TypedResults.Problem(statusCode: StatusCodes.Status409Conflict, title: "It changed at the same time. Reload it and try again.");
        }
    }

    /// <summary>
    /// A payer name belongs to one client of the entity (matching in #40 relies on it), and the check reads the other
    /// clients. So a create or edit first takes a transaction-scoped Postgres advisory lock for the entity: two saves at
    /// the same moment run one after the other and the second sees the first's payer names. SaveChanges commits the
    /// transaction, which releases the lock.
    /// </summary>
    private static async Task LockClientsOf(IDocumentSession session, Guid entityId, CancellationToken ct)
    {
        await session.BeginTransactionAsync(ct);
        await session.QueryAsync<int>("select 1 from (select pg_advisory_xact_lock(?)) as l", ct, LockKey(entityId));
    }

    /// <summary>A lock key per entity: the entity id's first 8 bytes, mixed with a Clients-only constant.</summary>
    internal static long LockKey(Guid entityId) => BitConverter.ToInt64(entityId.ToByteArray(), 0) ^ 0x436C69656E7473L;

    private static async Task<Client?> LoadClient(IQuerySession session, Guid id, Guid entityId, CancellationToken ct) =>
        await session.LoadAsync<Client>(id, ct) is { } c && c.EntityId == entityId ? c : null;

    private static async Task<IReadOnlyList<Contract>> ContractsOf(IQuerySession session, Client client, CancellationToken ct) =>
        await session.Query<Contract>().Where(c => c.ClientId == client.Id && c.EntityId == client.EntityId).ToListAsync(ct);

    private static ProblemHttpResult NotYourPlayer() =>
        TypedResults.Problem(statusCode: StatusCodes.Status403Forbidden, title: "That player is not on this account.");
}
