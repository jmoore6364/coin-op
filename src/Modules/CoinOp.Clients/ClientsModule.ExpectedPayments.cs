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

// Worlds (#39): expected payments. They are made again after every contract change and by a daily sweep; the rules are in
// ExpectedPaymentSchedule. The routes list them per entity and let the user set the invoiced amount or waive one.
public sealed partial class ClientsModule
{
    internal static DateOnly Today(TimeProvider clock) => DateOnly.FromDateTime(clock.GetLocalNow().DateTime);

    private static void ConfigureExpectedPayments(StoreOptions opts)
    {
        opts.Schema.For<ExpectedPayment>()
            .Index(x => x.EntityId)
            .Index(x => x.ContractId);
    }

    private static void MapExpectedPaymentRoutes(RouteGroupBuilder group)
    {
        var payments = group.MapGroup("/expected-payments");

        payments.MapGet("/", async Task<Results<Ok<List<ExpectedPaymentResponse>>, NotFound, ProblemHttpResult>> (
            Guid entityId, Guid? contractId, ExpectedPaymentStatus? status, ICurrentUser user, IClientsStore store, TimeProvider clock,
            CancellationToken ct) =>
        {
            if (!user.CanAccess(new EntityId(entityId))) return NotYourPlayer();
            await using var session = store.QuerySession(user.TenantId.Value);
            var query = session.Query<ExpectedPayment>().Where(p => p.EntityId == entityId);
            if (contractId is { } id)
            {
                if (await session.LoadAsync<Contract>(id, ct) is not { } c || c.EntityId != entityId) return TypedResults.NotFound();
                query = query.Where(p => p.ContractId == id);
            }
            var today = Today(clock);
            // Status is filtered here, not in SQL: it is stored as a string, and Overdue is worked out from the due date.
            var list = (await PaymentResponses(session, await query.ToListAsync(ct), today, ct))
                .Where(p => status is null || p.Status == status)
                .OrderBy(p => p.DueDate).ThenBy(p => p.Label, StringComparer.OrdinalIgnoreCase).ToList();
            return TypedResults.Ok(list);
        }).WithName("ListExpectedPayments");

        payments.MapPost("/{id:guid}/invoice", (Guid id, Guid entityId, SetInvoiceRequest request, ICurrentUser user, IClientsStore store,
                TimeProvider clock, CancellationToken ct) =>
            ChangePayment(id, entityId, user, store, clock, ct, () => ExpectedPaymentSchedule.ValidateInvoice(request), (p, now) =>
            {
                p.InvoicedCents = request.AmountCents;
                p.InvoiceNumber = string.IsNullOrWhiteSpace(request.InvoiceNumber) ? null : request.InvoiceNumber.Trim();
                p.UpdatedAt = now;
            })).WithName("SetExpectedPaymentInvoice");

        payments.MapPost("/{id:guid}/waive", (Guid id, Guid entityId, ICurrentUser user, IClientsStore store, TimeProvider clock, CancellationToken ct) =>
            ChangePayment(id, entityId, user, store, clock, ct, () => [], (p, now) =>
            {
                p.Status = ExpectedPaymentStatus.Waived;
                p.WaivedAt = now;
                p.UpdatedAt = now;
            })).WithName("WaiveExpectedPayment");
    }

    /// <summary>
    /// Changes one expected payment under its contract's lock, so making them again at the same moment can't undo it: 404 when
    /// it is not this player's, 409 when it was received or waived, a validation problem for bad input.
    /// </summary>
    private static async Task<Results<Ok<ExpectedPaymentResponse>, ValidationProblem, NotFound, ProblemHttpResult>> ChangePayment(
        Guid id, Guid entityId, ICurrentUser user, IClientsStore store, TimeProvider clock, CancellationToken ct,
        Func<Dictionary<string, string[]>> validate, Action<ExpectedPayment, DateTimeOffset> change)
    {
        if (!user.CanAccess(new EntityId(entityId))) return NotYourPlayer();
        await using var session = store.LightweightSession(user.TenantId.Value);
        if (await session.LoadAsync<ExpectedPayment>(id, ct) is not { } found || found.EntityId != entityId) return TypedResults.NotFound();
        var errors = validate();
        if (errors.Count > 0) return TypedResults.ValidationProblem(errors);

        await LockPaymentsOf(session, found.ContractId, ct);
        // Read again under the lock: the sweep or a contract change may have just changed (or removed) it.
        if (await session.LoadAsync<ExpectedPayment>(id, ct) is not { } payment) return TypedResults.NotFound();
        if (ExpectedPaymentSchedule.CannotChange(payment) is { } why) return TypedResults.Problem(statusCode: StatusCodes.Status409Conflict, title: why);

        change(payment, clock.GetUtcNow());
        session.Store(payment);
        await session.SaveChangesAsync(ct);
        return TypedResults.Ok((await PaymentResponses(session, [payment], Today(clock), ct))[0]);
    }

    /// <summary>
    /// One contract's expected payments are made and changed one at a time: a transaction-scoped advisory lock per contract,
    /// released when the transaction commits.
    /// </summary>
    internal static async Task LockPaymentsOf(IDocumentSession session, Guid contractId, CancellationToken ct, bool begin = true)
    {
        if (begin) await session.BeginTransactionAsync(ct);
        await session.QueryAsync<int>("select 1 from (select pg_advisory_xact_lock(?)) as l", ct,
            BitConverter.ToInt64(contractId.ToByteArray(), 0) ^ 0x4578706563746564L);
    }

    private static void AddExpectedPaymentServices(IServiceCollection services, IConfiguration configuration)
    {
        services.AddScoped<ExpectedPaymentSweep>();
        // Tests turn the timer off and run the sweep themselves.
        if (configuration.GetValue("CoinOp:Clients:ExpectedPaymentCheck", true))
            services.AddHostedService<ExpectedPaymentCheckService>();
    }
}

/// <summary>Make one contract's expected payments again (after it changed). Run for the account's tenant.</summary>
public sealed record GenerateExpectedPayments(Guid ContractId);

/// <summary>Make the expected payments of every active contract of one account. Run for the account's tenant.</summary>
public sealed record GenerateTenantExpectedPayments(DateOnly Today);

[MartenStore(typeof(IClientsStore))]
public static class GenerateExpectedPaymentsHandler
{
    [Transactional]
    public static async Task<OutgoingMessages> Handle(
        GenerateExpectedPayments command, IDocumentSession session, TimeProvider clock, CancellationToken ct)
    {
        var messages = new OutgoingMessages();
        await ClientsModule.LockPaymentsOf(session, command.ContractId, ct);
        if (await session.LoadAsync<Contract>(command.ContractId, ct) is { } contract)
            messages.AddRange(await Generate(session, contract, ClientsModule.Today(clock), clock.GetUtcNow(), ct));
        return messages;
    }

    [Transactional]
    public static async Task<OutgoingMessages> Handle(
        GenerateTenantExpectedPayments command, IDocumentSession session, TimeProvider clock, CancellationToken ct)
    {
        var messages = new OutgoingMessages();
        // Status is checked here, not in SQL: enums are stored as strings. Locks are taken in id order, so two runs can't deadlock.
        var active = (await session.Query<Contract>().ToListAsync(ct))
            .Where(c => c.Status == ContractStatus.Active).OrderBy(c => c.Id).Select(c => c.Id).ToList();
        var now = clock.GetUtcNow();
        if (active.Count > 0) await session.BeginTransactionAsync(ct);
        foreach (var id in active)
        {
            await ClientsModule.LockPaymentsOf(session, id, ct, begin: false);
            // Read again under the lock, in case it changed meanwhile.
            if (await session.LoadAsync<Contract>(id, ct) is { } contract)
                messages.AddRange(await Generate(session, contract, command.Today, now, ct));
        }
        return messages;
    }

    /// <summary>
    /// Saves the contract's expected payments as its schedule says, and returns a <see cref="PaymentExpected"/> for each new
    /// one, a <see cref="PaymentExpectationChanged"/> for each changed one and a <see cref="PaymentExpectationWithdrawn"/> for
    /// each removed one.
    /// </summary>
    private static async Task<List<object>> Generate(
        IDocumentSession session, Contract contract, DateOnly today, DateTimeOffset now, CancellationToken ct)
    {
        var saved = await session.Query<ExpectedPayment>().Where(p => p.ContractId == contract.Id).ToListAsync(ct);
        var changes = ExpectedPaymentSchedule.Reconcile(contract, saved, ExpectedPaymentSchedule.For(contract, today), now);
        foreach (var p in changes.Added) session.Insert(p);
        foreach (var p in changes.Changed) session.Store(p);
        foreach (var p in changes.Removed) session.Delete(p);
        return ExpectedPaymentSchedule.Messages(changes, session.TenantId);
    }
}

/// <summary>Finds every account with an active contract and runs <see cref="GenerateTenantExpectedPayments"/> for each.</summary>
public sealed class ExpectedPaymentSweep(IClientsStore store, IMessageBus bus, TimeProvider clock)
{
    public async Task<int> RunAsync(CancellationToken ct)
    {
        var today = ClientsModule.Today(clock);
        await using var session = store.QuerySession();
        // Enums are stored as strings, so active is asked as "signed and not ended" (the same thing) instead of by status.
        var tenants = (await session.Query<Contract>()
                .Where(c => c.AnyTenant() && c.SignedOn != null && c.EndedOn == null)
                .Select(c => c.TenantId!)
                .ToListAsync(ct))
            .Distinct()
            .ToList();

        foreach (var tenant in tenants)
        {
            await bus.InvokeForTenantAsync(tenant, new GenerateTenantExpectedPayments(today), ct);
        }

        return tenants.Count;
    }
}

/// <summary>Runs the expected payment sweep shortly after start-up, then once a day, so the rolling horizon moves on.</summary>
public sealed class ExpectedPaymentCheckService(IServiceScopeFactory scopes, ILogger<ExpectedPaymentCheckService> logger) : BackgroundService
{
    private static readonly TimeSpan FirstRun = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan Every = TimeSpan.FromHours(24);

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
                    var accounts = await scope.ServiceProvider.GetRequiredService<ExpectedPaymentSweep>().RunAsync(stoppingToken);
                    logger.LogInformation("Expected payments made for {Accounts} account(s)", accounts);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogError(ex, "Making expected payments failed; will try again in {Every}", Every);
                }
            } while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }
}
