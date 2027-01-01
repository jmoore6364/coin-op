using CoinOp.Contracts.Ledger;
using Marten;
using Marten.Metadata;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Wolverine;
using Wolverine.Attributes;
using Wolverine.Marten;

namespace CoinOp.Ledger;

// Worlds (#40) follow-up: TransactionRecorded is published for each transaction recorded from #40 on, so the deposits
// already in the ledger never reached Clients and older client payments could not be matched. Once per account (tenant),
// shortly after start-up, the ledger publishes TransactionRecorded again for every money-in transaction it holds, under the
// entity it is under now. A marker document keeps it to once; Clients' handler finds a deposit it already has and changes
// nothing, so a second run (or a redelivery) is harmless.
public sealed partial class LedgerModule
{
    private static void ConfigureBackfill(StoreOptions opts) =>
        opts.Schema.For<RecordedTransactionsBackfill>().Identity(x => x.Id);

    private static void AddBackfill(IServiceCollection services, IConfiguration configuration)
    {
        services.AddScoped<RecordedTransactionsBackfillSweep>();
        // Tests turn it off and run the sweep themselves.
        if (configuration.GetValue("CoinOp:Ledger:TransactionBackfill", true))
            services.AddHostedService<RecordedTransactionsBackfillService>();
    }
}

/// <summary>Publish <see cref="TransactionRecorded"/> for every deposit already in the ledger, once. Run for the account's tenant.</summary>
public sealed record BackfillRecordedTransactions;

/// <summary>How many deposits the backfill published; zero when it had run before.</summary>
public sealed record RecordedTransactionsBackfilled(int Published, bool AlreadyDone);

/// <summary>Marks that an account's deposits were published again (<see cref="BackfillRecordedTransactions"/>). One per tenant.</summary>
public sealed class RecordedTransactionsBackfill : ITenanted
{
    public const string Key = "transaction-recorded-v1";

    public string Id { get; set; } = Key;
    public string? TenantId { get; set; }
    public int Published { get; set; }
    public DateTimeOffset RanAt { get; set; }
}

[MartenStore(typeof(ILedgerStore))]
public static class BackfillRecordedTransactionsHandler
{
    /// <summary>
    /// Unless it ran before: a <see cref="TransactionRecorded"/> for each money-in transaction, under the entity it is under
    /// now, sent through the outbox with the marker in the same transaction.
    /// </summary>
    [Transactional]
    public static async Task<(RecordedTransactionsBackfilled, OutgoingMessages)> Handle(
        BackfillRecordedTransactions command, IDocumentSession session, TimeProvider clock, CancellationToken ct)
    {
        var messages = new OutgoingMessages();
        if (await session.LoadAsync<RecordedTransactionsBackfill>(RecordedTransactionsBackfill.Key, ct) is not null)
            return (new(0, true), messages);

        var deposits = await session.Query<LedgerTransaction>().Where(t => t.AmountCents > 0).ToListAsync(ct);
        foreach (var t in deposits.OrderBy(t => t.PostedOn).ThenBy(t => t.Id))
            messages.Add(new TransactionRecorded(session.TenantId, t.EntityId, t.AccountId, t.Id, t.PostedOn, t.AmountCents, t.Description, t.ImportedAt));
        // Inserted, not stored: two runs at once can't both publish.
        session.Insert(new RecordedTransactionsBackfill { Published = deposits.Count, RanAt = clock.GetUtcNow() });
        return (new(deposits.Count, false), messages);
    }
}

/// <summary>Runs <see cref="BackfillRecordedTransactions"/> for every account with a deposit in the ledger.</summary>
public sealed class RecordedTransactionsBackfillSweep(ILedgerStore store, IMessageBus bus)
{
    /// <returns>How many deposits were published, across the accounts.</returns>
    public async Task<int> RunAsync(CancellationToken ct)
    {
        await using var session = store.QuerySession();
        var done = (await session.Query<RecordedTransactionsBackfill>()
                .Where(b => b.AnyTenant() && b.Id == RecordedTransactionsBackfill.Key)
                .Select(b => b.TenantId!)
                .ToListAsync(ct))
            .ToHashSet();
        var tenants = (await session.Query<LedgerTransaction>()
                .Where(t => t.AnyTenant() && t.AmountCents > 0)
                .Select(t => t.TenantId!)
                .ToListAsync(ct))
            .Distinct()
            .Where(t => !done.Contains(t))
            .ToList();

        var published = 0;
        foreach (var tenant in tenants)
            published += (await bus.InvokeForTenantAsync<RecordedTransactionsBackfilled>(tenant, new BackfillRecordedTransactions(), ct)).Published;
        return published;
    }
}

/// <summary>Runs the backfill once, shortly after start-up.</summary>
public sealed class RecordedTransactionsBackfillService(IServiceScopeFactory scopes, ILogger<RecordedTransactionsBackfillService> logger) : BackgroundService
{
    private static readonly TimeSpan FirstRun = TimeSpan.FromSeconds(30);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(FirstRun, stoppingToken);
            await using var scope = scopes.CreateAsyncScope();
            var published = await scope.ServiceProvider.GetRequiredService<RecordedTransactionsBackfillSweep>().RunAsync(stoppingToken);
            if (published > 0) logger.LogInformation("Published {Deposits} deposit(s) already in the ledger for payment matching", published);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            // Nothing was marked done, so the next start-up tries again.
            logger.LogError(ex, "Publishing the deposits already in the ledger failed; it is tried again at the next start-up");
        }
    }
}
