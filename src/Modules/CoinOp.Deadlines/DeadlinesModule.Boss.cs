using CoinOp.Contracts.Deadlines;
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

namespace CoinOp.Deadlines;

// Levels (#32): reminders 14 and 3 days out, the on-time streak and the Boss level. Reminders are in-app only: every
// deadline response says which window it is in, and a sweep publishes DeadlineReminder once per deadline per window.
// The streak and the Boss come from one entity's deadlines (DeadlineRules.Streak and DeadlineRules.Boss).
public sealed partial class DeadlinesModule
{
    private static void AddReminderCheck(IServiceCollection services, IConfiguration configuration)
    {
        services.AddScoped<ReminderSweep>();
        // Tests turn the timer off and run the sweep themselves.
        if (configuration.GetValue("CoinOp:Deadlines:ReminderCheck", true))
            services.AddHostedService<ReminderCheckService>();
    }

    private static void MapLevelsRoutes(RouteGroupBuilder group)
    {
        group.MapGet("/summary", async Task<Results<Ok<LevelsSummaryResponse>, ProblemHttpResult>> (
            Guid entityId, ICurrentUser user, IDeadlinesStore store, TimeProvider clock, CancellationToken ct) =>
        {
            if (!user.CanAccess(new EntityId(entityId))) return NotYourPlayer();

            var today = Today(clock);
            await using var session = store.QuerySession(user.TenantId.Value);
            var list = await session.Query<Deadline>().Where(d => d.EntityId == entityId).ToListAsync(ct);
            var boss = DeadlineRules.Boss(list, today) is { } b
                ? new BossLevelResponse(DeadlineResponse.From(b.Deadline, today), b.Marked, b.Deadline.DueDate.Year)
                : null;
            return TypedResults.Ok(new LevelsSummaryResponse(DeadlineRules.Streak(list, today), boss));
        }).WithName("GetLevelsSummary");

        // Marks an open deadline as the Boss of its due date's year; the entity's other Boss of that year is unmarked.
        group.MapPost("/{id:guid}/boss", async Task<Results<Ok<DeadlineResponse>, NotFound, ProblemHttpResult>> (
            Guid id, Guid entityId, ICurrentUser user, IDeadlinesStore store, TimeProvider clock, CancellationToken ct) =>
        {
            if (!user.CanAccess(new EntityId(entityId))) return NotYourPlayer();

            await using var session = store.LightweightSession(user.TenantId.Value);
            if (await Load(session, id, entityId, ct) is not { } deadline) return TypedResults.NotFound();
            if (deadline.Status != DeadlineStatus.Open)
                return TypedResults.Problem(statusCode: StatusCodes.Status409Conflict, title: "Only an open deadline can be the Boss.");

            var now = clock.GetUtcNow();
            var year = deadline.DueDate.Year;
            var marked = await session.Query<Deadline>().Where(d => d.EntityId == entityId && d.IsBoss).ToListAsync(ct);
            foreach (var other in marked.Where(d => d.Id != id && d.DueDate.Year == year))
            {
                other.IsBoss = false;
                other.BossMarkedAt = null;
                other.UpdatedAt = now;
                session.Store(other);
            }

            deadline.IsBoss = true;
            deadline.BossMarkedAt = now;
            deadline.UpdatedAt = now;
            session.Store(deadline);
            if (await Save(session, ct) is { } conflict) return conflict;
            return TypedResults.Ok(DeadlineResponse.From(deadline, Today(clock)));
        }).WithName("MarkBossDeadline");

        group.MapDelete("/{id:guid}/boss", async Task<Results<Ok<DeadlineResponse>, NotFound, ProblemHttpResult>> (
            Guid id, Guid entityId, ICurrentUser user, IDeadlinesStore store, TimeProvider clock, CancellationToken ct) =>
        {
            if (!user.CanAccess(new EntityId(entityId))) return NotYourPlayer();

            await using var session = store.LightweightSession(user.TenantId.Value);
            if (await Load(session, id, entityId, ct) is not { } deadline) return TypedResults.NotFound();
            if (deadline.IsBoss)
            {
                deadline.IsBoss = false;
                deadline.BossMarkedAt = null;
                deadline.UpdatedAt = clock.GetUtcNow();
                session.Store(deadline);
                if (await Save(session, ct) is { } conflict) return conflict;
            }
            return TypedResults.Ok(DeadlineResponse.From(deadline, Today(clock)));
        }).WithName("UnmarkBossDeadline");
    }
}

/// <summary>Publish <see cref="DeadlineReminder"/> for one account's deadlines that entered a reminder window. Run for the account's tenant.</summary>
public sealed record CheckTenantDeadlineReminders(DateOnly Today);

[MartenStore(typeof(IDeadlinesStore))]
public static class CheckTenantDeadlineRemindersHandler
{
    [Transactional]
    public static async Task<OutgoingMessages> Handle(
        CheckTenantDeadlineReminders command, IDocumentSession session, TimeProvider clock, CancellationToken ct)
    {
        var messages = new OutgoingMessages();
        var until = command.Today.AddDays(DeadlineReminderRules.FirstNoticeDays);
        var soon = await session.Query<Deadline>()
            .Where(d => d.DueDate >= command.Today && d.DueDate <= until)
            .ToListAsync(ct);

        var now = clock.GetUtcNow();
        // Status is checked here, not in SQL: enums are stored as strings.
        foreach (var d in soon.Where(d => DeadlineRules.ReminderDue(d.Status, d.DueDate, d.ReminderSentFor, d.ReminderSentWindow, command.Today)))
        {
            var window = DeadlineRules.ReminderWindow(d.DueDate, command.Today)!.Value;
            d.ReminderSentFor = d.DueDate;
            d.ReminderSentWindow = window;
            session.Store(d);
            messages.Add(new DeadlineReminder(d.Id, session.TenantId, d.EntityId, d.Title, d.Kind.ToString(), d.DueDate,
                window, DeadlineRules.DaysLeft(d.DueDate, command.Today), now));
        }

        return messages;
    }
}

/// <summary>Finds every account with a deadline coming up and runs <see cref="CheckTenantDeadlineReminders"/> for each.</summary>
public sealed class ReminderSweep(IDeadlinesStore store, IMessageBus bus, TimeProvider clock)
{
    public async Task<int> RunAsync(CancellationToken ct)
    {
        var today = DeadlinesModule.Today(clock);
        var until = today.AddDays(DeadlineReminderRules.FirstNoticeDays);

        await using var session = store.QuerySession();
        var tenants = (await session.Query<Deadline>()
                .Where(d => d.AnyTenant() && d.DueDate >= today && d.DueDate <= until)
                .Select(d => d.TenantId!)
                .ToListAsync(ct))
            .Distinct()
            .ToList();

        foreach (var tenant in tenants)
        {
            await bus.InvokeForTenantAsync(tenant, new CheckTenantDeadlineReminders(today), ct);
        }

        return tenants.Count;
    }
}

/// <summary>Runs the reminder sweep shortly after start-up, then every few hours.</summary>
public sealed class ReminderCheckService(IServiceScopeFactory scopes, ILogger<ReminderCheckService> logger) : BackgroundService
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
                    var accounts = await scope.ServiceProvider.GetRequiredService<ReminderSweep>().RunAsync(stoppingToken);
                    logger.LogInformation("Levels reminder check done for {Accounts} account(s)", accounts);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogError(ex, "Levels reminder check failed; will try again in {Every}", Every);
                }
            } while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }
}
