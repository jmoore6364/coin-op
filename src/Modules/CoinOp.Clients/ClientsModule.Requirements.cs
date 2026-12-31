using CoinOp.Contracts.Clients;
using CoinOp.SharedKernel.Tenancy;
using Marten;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Wolverine;
using Wolverine.Attributes;
using Wolverine.Marten;

namespace CoinOp.Clients;

// Worlds (#42): client requirements, and the dates that become Levels deadlines. A sweep (and Levels' "check now") publishes
// ContractRenewalDue once per end date of an active contract ending within ClientDeadlineRules.NoticeDays days, and
// ClientRequirementDue once per renew-by date. Clients does not know who listens: it never references Deadlines.
public sealed partial class ClientsModule
{
    private static void ConfigureRequirements(StoreOptions opts)
    {
        opts.Schema.For<ClientRequirement>()
            .Identity(x => x.Id)
            .Index(x => x.EntityId)
            .Index(x => x.ClientId)
            .UseOptimisticConcurrency(true);
        opts.Schema.For<ContractRenewalNotice>().Identity(x => x.Id);
    }

    private static void AddRequirementServices(IServiceCollection services, IConfiguration configuration)
    {
        services.AddScoped<ClientDeadlineSweep>();
        // Tests turn the timer off and run the sweep themselves.
        if (configuration.GetValue("CoinOp:Clients:DeadlineCheck", true))
            services.AddHostedService<ClientDeadlineCheckService>();
    }

    private static void MapRequirementRoutes(RouteGroupBuilder group)
    {
        group.MapGet("/{clientId:guid}/requirements", async Task<Results<Ok<List<ClientRequirementResponse>>, NotFound, ProblemHttpResult>> (
            Guid clientId, Guid entityId, ICurrentUser user, IClientsStore store, TimeProvider clock, CancellationToken ct) =>
        {
            if (!user.CanAccess(new EntityId(entityId))) return NotYourPlayer();
            await using var session = store.QuerySession(user.TenantId.Value);
            if (await LoadClient(session, clientId, entityId, ct) is null) return TypedResults.NotFound();
            var today = Today(clock);
            var list = await RequirementsOf(session, clientId, entityId, ct);
            return TypedResults.Ok(list.OrderBy(r => r.RenewBy).ThenBy(r => r.Name, StringComparer.OrdinalIgnoreCase)
                .Select(r => ClientRequirementResponse.From(r, today)).ToList());
        }).WithName("ListClientRequirements");

        group.MapPost("/{clientId:guid}/requirements", async Task<Results<Created<ClientRequirementResponse>, ValidationProblem, NotFound, ProblemHttpResult>> (
            Guid clientId, Guid entityId, RequirementDetails details, ICurrentUser user, IClientsStore store, TimeProvider clock, CancellationToken ct) =>
        {
            if (!user.CanAccess(new EntityId(entityId))) return NotYourPlayer();
            await using var session = store.LightweightSession(user.TenantId.Value);
            if (await LoadClient(session, clientId, entityId, ct) is null) return TypedResults.NotFound();
            var errors = ClientRequirementRules.Validate(details);
            if (errors.Count == 0 && (await RequirementsOf(session, clientId, entityId, ct)).Count >= ClientRequirementRules.MaxPerClient)
                errors["type"] = [$"Keep {ClientRequirementRules.MaxPerClient} requirements or fewer per client."];
            if (errors.Count > 0) return TypedResults.ValidationProblem(errors);

            var now = clock.GetUtcNow();
            var requirement = new ClientRequirement { Id = Guid.CreateVersion7(), EntityId = entityId, ClientId = clientId, CreatedAt = now };
            requirement.Apply(details, now);
            session.Insert(requirement);
            await session.SaveChangesAsync(ct);
            return TypedResults.Created($"/api/clients/requirements/{requirement.Id}?entityId={entityId}",
                ClientRequirementResponse.From(requirement, Today(clock)));
        }).WithName("AddClientRequirement");

        var requirements = group.MapGroup("/requirements");

        requirements.MapPut("/{id:guid}", async Task<Results<Ok<ClientRequirementResponse>, ValidationProblem, NotFound, ProblemHttpResult>> (
            Guid id, Guid entityId, RequirementDetails details, ICurrentUser user, IClientsStore store, TimeProvider clock, CancellationToken ct) =>
        {
            if (!user.CanAccess(new EntityId(entityId))) return NotYourPlayer();
            await using var session = store.LightweightSession(user.TenantId.Value);
            if (await LoadRequirement(session, id, entityId, ct) is not { } requirement) return TypedResults.NotFound();
            var errors = ClientRequirementRules.Validate(details);
            if (errors.Count > 0) return TypedResults.ValidationProblem(errors);

            requirement.Apply(details, clock.GetUtcNow());
            session.Store(requirement);
            if (await Save(session, ct) is { } conflict) return conflict;
            return TypedResults.Ok(ClientRequirementResponse.From(requirement, Today(clock)));
        }).WithName("UpdateClientRequirement");

        // Renewed: the next renew-by date (one period on, or the date given), which gets its own deadline when it comes near.
        requirements.MapPost("/{id:guid}/renew", async Task<Results<Ok<ClientRequirementResponse>, ValidationProblem, NotFound, ProblemHttpResult>> (
            Guid id, Guid entityId, RenewRequirementRequest request, ICurrentUser user, IClientsStore store, TimeProvider clock, CancellationToken ct) =>
        {
            if (!user.CanAccess(new EntityId(entityId))) return NotYourPlayer();
            await using var session = store.LightweightSession(user.TenantId.Value);
            if (await LoadRequirement(session, id, entityId, ct) is not { } requirement) return TypedResults.NotFound();
            var (next, errors) = ClientRequirementRules.ValidateRenew(requirement, request);
            if (errors.Count > 0) return TypedResults.ValidationProblem(errors);

            var today = Today(clock);
            requirement.Renew(next!.Value, request.DocumentId, today, clock.GetUtcNow());
            session.Store(requirement);
            if (await Save(session, ct) is { } conflict) return conflict;
            return TypedResults.Ok(ClientRequirementResponse.From(requirement, today));
        }).WithName("RenewClientRequirement");

        // A deadline already made from it stays on Levels: the owner closes or deletes it there.
        requirements.MapDelete("/{id:guid}", async Task<Results<NoContent, NotFound, ProblemHttpResult>> (
            Guid id, Guid entityId, ICurrentUser user, IClientsStore store, CancellationToken ct) =>
        {
            if (!user.CanAccess(new EntityId(entityId))) return NotYourPlayer();
            await using var session = store.LightweightSession(user.TenantId.Value);
            if (await LoadRequirement(session, id, entityId, ct) is not { } requirement) return TypedResults.NotFound();
            session.Delete(requirement);
            if (await Save(session, ct) is { } conflict) return conflict;
            return TypedResults.NoContent();
        }).WithName("DeleteClientRequirement");
    }

    private static async Task<IReadOnlyList<ClientRequirement>> RequirementsOf(IQuerySession session, Guid clientId, Guid entityId, CancellationToken ct) =>
        await session.Query<ClientRequirement>().Where(r => r.ClientId == clientId && r.EntityId == entityId).ToListAsync(ct);

    private static async Task<ClientRequirement?> LoadRequirement(IQuerySession session, Guid id, Guid entityId, CancellationToken ct) =>
        await session.LoadAsync<ClientRequirement>(id, ct) is { } r && r.EntityId == entityId ? r : null;
}

/// <summary>Publish the Clients deadline notices of one account for <paramref name="Today"/>. Run for the account's tenant.</summary>
public sealed record CheckTenantClientDeadlines(DateOnly Today);

[MartenStore(typeof(IClientsStore))]
public static class CheckClientDeadlinesHandler
{
    [Transactional]
    public static async Task<OutgoingMessages> Handle(
        CheckTenantClientDeadlines command, IDocumentSession session, TimeProvider clock, CancellationToken ct)
    {
        var (renewals, requirements) = await Notices(session, command.Today, clock, ct);
        var messages = new OutgoingMessages();
        messages.AddRange(renewals);
        messages.AddRange(requirements);
        return messages;
    }

    /// <summary>
    /// Levels' "check now": the same check for today, answered with the notices it sent. They are published too, so every
    /// consumer still gets them.
    /// </summary>
    [Transactional]
    public static async Task<(ClientDeadlinesChecked, OutgoingMessages)> Handle(
        CheckClientDeadlines command, IDocumentSession session, TimeProvider clock, CancellationToken ct)
    {
        var (renewals, requirements) = await Notices(session, ClientsModule.Today(clock), clock, ct);
        var messages = new OutgoingMessages();
        messages.AddRange(renewals);
        messages.AddRange(requirements);
        return (new ClientDeadlinesChecked(renewals, requirements), messages);
    }

    /// <summary>The account's contract ends and requirements due soon that were not sent for that date yet; marks them sent.</summary>
    private static async Task<(List<ContractRenewalDue>, List<ClientRequirementDue>)> Notices(
        IDocumentSession session, DateOnly today, TimeProvider clock, CancellationToken ct)
    {
        var until = today.AddDays(ClientDeadlineRules.NoticeDays);
        var now = clock.GetUtcNow();

        // Status is checked in memory, not in SQL: enums are stored as strings.
        var ending = (await session.Query<Contract>().Where(c => c.EndDate != null && c.EndDate >= today && c.EndDate <= until).ToListAsync(ct))
            .Where(c => ClientRequirementRules.ContractNoticeDue(c.Status, c.EndDate, today))
            .OrderBy(c => c.EndDate).ThenBy(c => c.Id).ToList();
        var sent = ending.Count == 0
            ? []
            : (await session.LoadManyAsync<ContractRenewalNotice>(ct, ending.Select(c => ClientRequirementRules.ContractNoticeKey(c.Id, c.EndDate!.Value)).ToArray()))
                .Select(n => n.Id).ToHashSet();
        ending = ending.Where(c => !sent.Contains(ClientRequirementRules.ContractNoticeKey(c.Id, c.EndDate!.Value))).ToList();

        var due = (await session.Query<ClientRequirement>().Where(r => r.RenewBy <= until).ToListAsync(ct))
            .Where(r => ClientRequirementRules.RequirementNoticeDue(r.RenewBy, r.DueNoticeSentFor, today))
            .OrderBy(r => r.RenewBy).ThenBy(r => r.Id).ToList();

        var clientIds = ending.Select(c => c.ClientId).Concat(due.Select(r => r.ClientId)).Distinct().ToArray();
        var names = clientIds.Length == 0
            ? new Dictionary<Guid, string>()
            : (await session.LoadManyAsync<Client>(ct, clientIds)).ToDictionary(c => c.Id, c => c.Name);

        var renewals = new List<ContractRenewalDue>();
        foreach (var c in ending)
        {
            var endsOn = c.EndDate!.Value;
            session.Store(new ContractRenewalNotice { Id = ClientRequirementRules.ContractNoticeKey(c.Id, endsOn), ContractId = c.Id, EndsOn = endsOn, SentAt = now });
            renewals.Add(new ContractRenewalDue(session.TenantId, c.EntityId, c.ClientId, c.Id, names.GetValueOrDefault(c.ClientId, ""), c.Title, endsOn, now));
        }

        var requirements = new List<ClientRequirementDue>();
        foreach (var r in due)
        {
            // A requirement of a client deleted at the same moment is left alone.
            if (!names.TryGetValue(r.ClientId, out var clientName)) continue;
            r.DueNoticeSentFor = r.RenewBy;
            session.Store(r);
            requirements.Add(new ClientRequirementDue(session.TenantId, r.EntityId, r.ClientId, r.Id, clientName, r.Type.ToString(), r.Name,
                r.RenewBy, r.DocumentId, now));
        }

        return (renewals, requirements);
    }
}

/// <summary>Finds every account with a contract ending or a requirement due soon and runs <see cref="CheckTenantClientDeadlines"/> for each.</summary>
public sealed class ClientDeadlineSweep(IClientsStore store, IMessageBus bus, TimeProvider clock)
{
    public async Task<int> RunAsync(CancellationToken ct)
    {
        var today = ClientsModule.Today(clock);
        var until = today.AddDays(ClientDeadlineRules.NoticeDays);

        await using var session = store.QuerySession();
        // Enums are stored as strings, so active is asked as "signed and not ended" (the same thing) instead of by status.
        var fromContracts = await session.Query<Contract>()
            .Where(c => c.AnyTenant() && c.SignedOn != null && c.EndedOn == null && c.EndDate != null && c.EndDate >= today && c.EndDate <= until)
            .Select(c => c.TenantId!)
            .ToListAsync(ct);
        var fromRequirements = await session.Query<ClientRequirement>()
            .Where(r => r.AnyTenant() && r.RenewBy <= until)
            .Select(r => r.TenantId!)
            .ToListAsync(ct);
        var tenants = fromContracts.Concat(fromRequirements).Distinct().ToList();

        foreach (var tenant in tenants)
        {
            await bus.InvokeForTenantAsync(tenant, new CheckTenantClientDeadlines(today), ct);
        }

        return tenants.Count;
    }
}

/// <summary>Runs the Clients deadline sweep shortly after start-up, then every few hours.</summary>
public sealed class ClientDeadlineCheckService(IServiceScopeFactory scopes, ILogger<ClientDeadlineCheckService> logger) : BackgroundService
{
    private static readonly TimeSpan FirstRun = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan Every = TimeSpan.FromHours(6);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(FirstRun, stoppingToken);
            using var timer = new PeriodicTimer(Every);
            do
            {
                try
                {
                    await using var scope = scopes.CreateAsyncScope();
                    var accounts = await scope.ServiceProvider.GetRequiredService<ClientDeadlineSweep>().RunAsync(stoppingToken);
                    logger.LogInformation("Client renewals and requirements checked for {Accounts} account(s)", accounts);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogError(ex, "Checking client renewals and requirements failed; will try again in {Every}", Every);
                }
            } while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }
}
