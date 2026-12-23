using CoinOp.Contracts.Subscriptions;
using Marten;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Wolverine;
using Wolverine.Attributes;
using Wolverine.Marten;

namespace CoinOp.Subscriptions;

/// <summary>Cancel one subscription, if it belongs to one of <paramref name="AllowedEntities"/>.</summary>
public sealed record CancelSubscription(Guid Id, Guid[] AllowedEntities);

/// <summary><see cref="Subscription"/> is null when it was not found or not the caller's.</summary>
public sealed record CancelSubscriptionResult(SubscriptionResponse? Subscription);

/// <summary>Publish <see cref="RenewalDue"/> for one account's subscriptions that bill soon.</summary>
public sealed record CheckTenantRenewals(DateOnly Today);

[MartenStore(typeof(ISubscriptionsStore))]
public static class CancelSubscriptionHandler
{
    [Transactional]
    public static async Task<(CancelSubscriptionResult, OutgoingMessages)> Handle(
        CancelSubscription command, IDocumentSession session, TimeProvider clock, CancellationToken ct)
    {
        var messages = new OutgoingMessages();
        var subscription = await session.LoadAsync<Subscription>(command.Id, ct);
        if (subscription is null || !command.AllowedEntities.Contains(subscription.EntityId))
            return (new CancelSubscriptionResult(null), messages);

        if (subscription.Cancel(clock.GetUtcNow()))
        {
            session.Store(subscription);
            messages.Add(new SubscriptionCancelled(
                subscription.Id, session.TenantId, subscription.EntityId, subscription.Vendor,
                subscription.MonthlyCostCents, subscription.Currency, subscription.CancelledAt!.Value));
        }

        var today = SubscriptionsModule.Today(clock);
        return (new CancelSubscriptionResult(SubscriptionResponse.From(subscription, today)), messages);
    }
}

[MartenStore(typeof(ISubscriptionsStore))]
public static class CheckTenantRenewalsHandler
{
    [Transactional]
    public static async Task<OutgoingMessages> Handle(
        CheckTenantRenewals command, IDocumentSession session, TimeProvider clock, CancellationToken ct)
    {
        var messages = new OutgoingMessages();
        var until = command.Today.AddDays(SubscriptionRules.RenewalNoticeDays);
        var billingSoon = await session.Query<Subscription>()
            .Where(s => s.NextBillDate >= command.Today && s.NextBillDate <= until)
            .ToListAsync(ct);

        var now = clock.GetUtcNow();
        foreach (var s in billingSoon.Where(s => s.Status == SubscriptionStatus.Active && s.RenewalNoticeSentFor != s.NextBillDate))
        {
            s.RenewalNoticeSentFor = s.NextBillDate;
            session.Store(s);
            messages.Add(new RenewalDue(
                s.Id, session.TenantId, s.EntityId, s.Vendor, s.PriceCents, s.Currency,
                s.NextBillDate, s.IsDrained(command.Today), now));
        }

        return messages;
    }
}

/// <summary>Finds every account with a bill coming up and runs <see cref="CheckTenantRenewals"/> for each.</summary>
public sealed class RenewalSweep(ISubscriptionsStore store, IMessageBus bus, TimeProvider clock)
{
    public async Task<int> RunAsync(CancellationToken ct)
    {
        var today = SubscriptionsModule.Today(clock);
        var until = today.AddDays(SubscriptionRules.RenewalNoticeDays);

        await using var session = store.QuerySession();
        var tenants = (await session.Query<Subscription>()
                .Where(s => s.AnyTenant() && s.NextBillDate >= today && s.NextBillDate <= until)
                .Select(s => s.TenantId!)
                .ToListAsync(ct))
            .Distinct()
            .ToList();

        foreach (var tenant in tenants)
        {
            await bus.InvokeForTenantAsync(tenant, new CheckTenantRenewals(today), ct);
        }

        return tenants.Count;
    }
}

/// <summary>Runs the renewal sweep shortly after start-up, then every few hours.</summary>
public sealed class RenewalCheckService(IServiceScopeFactory scopes, ILogger<RenewalCheckService> logger) : BackgroundService
{
    private static readonly TimeSpan FirstRun = TimeSpan.FromSeconds(30);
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
                    var accounts = await scope.ServiceProvider.GetRequiredService<RenewalSweep>().RunAsync(stoppingToken);
                    logger.LogInformation("Renewal check done for {Accounts} account(s)", accounts);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogError(ex, "Renewal check failed; will try again in {Every}", Every);
                }
            } while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }
}
