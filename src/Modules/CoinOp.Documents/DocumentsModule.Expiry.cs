using CoinOp.Contracts.Documents;
using CoinOp.Documents.Vault;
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

namespace CoinOp.Documents;

// Inventory (#29): expiring items. A document is expiring from DocumentExpiryRules.NoticeDays days before its expiry date and
// expired after it (VaultExpiry); every document response says which, and the page flashes the expiring ones until they are
// refreshed: a new version with a later date, or the date edited here. A sweep publishes DocumentExpiring once per expiry date.
public sealed partial class DocumentsModule
{
    private static void AddExpiryCheck(IServiceCollection services, IConfiguration configuration)
    {
        services.AddScoped<ExpirySweep>();
        // Tests turn the timer off and run the sweep themselves.
        if (configuration.GetValue("CoinOp:Documents:ExpiryCheck", true))
            services.AddHostedService<ExpiryCheckService>();
    }

    private static void MapExpiryRoutes(RouteGroupBuilder group)
    {
        var vault = group.MapGroup("/vault");

        // A new expiry date without a new file (a license renewed in place), or none to clear it. Recorded in the audit log.
        vault.MapPut("/{id:guid}/expiry", async Task<Results<Ok<VaultDocumentResponse>, ValidationProblem, NotFound, ProblemHttpResult>> (
            Guid id, Guid entityId, SetVaultExpiryRequest? request, ICurrentUser user, IVaultStore store, TimeProvider clock, CancellationToken ct) =>
        {
            if (!user.CanAccess(new EntityId(entityId))) return NotYourPlayer();

            await using var session = store.LightweightSession(user.TenantId.Value);
            if (await LoadLive(session, id, entityId, ct) is not { } document) return TypedResults.NotFound();

            var errors = new Dictionary<string, string[]>();
            CheckExpiry(request?.ExpiresOn, errors);
            if (errors.Count > 0) return TypedResults.ValidationProblem(errors);

            var today = Today(clock);
            if (document.ExpiresOn == request?.ExpiresOn) return TypedResults.Ok(VaultDocumentResponse.From(document, today));

            document.ExpiresOn = request?.ExpiresOn;
            session.Store(document);
            session.Insert(AuditEntry(document, VaultAuditAction.ExpiryChanged, user.UserId, clock.GetUtcNow()));
            try
            {
                await session.SaveChangesAsync(ct);
            }
            catch (JasperFx.ConcurrencyException)
            {
                return TypedResults.Problem(statusCode: StatusCodes.Status409Conflict,
                    title: "The document changed at the same time. Reload it and try again.");
            }
            return TypedResults.Ok(VaultDocumentResponse.From(document, today));
        }).WithName("SetVaultDocumentExpiry");
    }
}

/// <summary>The new expiry date; null (or left out) means the document does not expire.</summary>
public sealed record SetVaultExpiryRequest(DateOnly? ExpiresOn);

/// <summary>Publish <see cref="DocumentExpiring"/> for one account's documents that run out soon. Run for the account's tenant.</summary>
public sealed record CheckTenantExpiries(DateOnly Today);

[MartenStore(typeof(IVaultStore))]
public static class CheckTenantExpiriesHandler
{
    [Transactional]
    public static async Task<OutgoingMessages> Handle(
        CheckTenantExpiries command, IDocumentSession session, TimeProvider clock, CancellationToken ct)
    {
        var messages = new OutgoingMessages();
        messages.AddRange(await Notices(session, command.Today, clock, ct));
        return messages;
    }

    /// <summary>
    /// Levels' "check now" (#33): the same check for today, answered with the notices it sent. They are published too, so
    /// every consumer of <see cref="DocumentExpiring"/> still gets them.
    /// </summary>
    [Transactional]
    public static async Task<(DocumentExpiriesChecked, OutgoingMessages)> Handle(
        CheckDocumentExpiries command, IDocumentSession session, TimeProvider clock, CancellationToken ct)
    {
        var notices = await Notices(session, DocumentsModule.Today(clock), clock, ct);
        var messages = new OutgoingMessages();
        messages.AddRange(notices);
        return (new DocumentExpiriesChecked(notices), messages);
    }

    /// <summary>The documents of the session's account that run out soon and have had no notice for that date; marks them noticed.</summary>
    private static async Task<List<DocumentExpiring>> Notices(IDocumentSession session, DateOnly today, TimeProvider clock, CancellationToken ct)
    {
        var until = today.AddDays(DocumentExpiryRules.NoticeDays);
        var soon = await session.Query<VaultDocument>()
            .Where(d => d.DeletedAt == null && d.ExpiresOn != null && d.ExpiresOn >= today && d.ExpiresOn <= until)
            .ToListAsync(ct);

        var now = clock.GetUtcNow();
        var notices = new List<DocumentExpiring>();
        foreach (var d in soon.Where(d => d.Versions.Count > 0 && VaultExpiry.NoticeDue(d.ExpiresOn, d.ExpiringNoticeSentFor, today)))
        {
            d.ExpiringNoticeSentFor = d.ExpiresOn;
            session.Store(d);
            notices.Add(new DocumentExpiring(d.Id, session.TenantId, d.EntityId, d.Title, d.Type.ToString(), d.ExpiresOn!.Value, now));
        }

        return notices;
    }
}

/// <summary>Finds every account with a document running out soon and runs <see cref="CheckTenantExpiries"/> for each.</summary>
public sealed class ExpirySweep(IVaultStore store, IMessageBus bus, TimeProvider clock)
{
    public async Task<int> RunAsync(CancellationToken ct)
    {
        var today = DateOnly.FromDateTime(clock.GetLocalNow().DateTime);
        var until = today.AddDays(DocumentExpiryRules.NoticeDays);

        await using var session = store.QuerySession();
        var tenants = (await session.Query<VaultDocument>()
                .Where(d => d.AnyTenant() && d.DeletedAt == null && d.ExpiresOn != null && d.ExpiresOn >= today && d.ExpiresOn <= until)
                .Select(d => d.TenantId!)
                .ToListAsync(ct))
            .Distinct()
            .ToList();

        foreach (var tenant in tenants)
        {
            await bus.InvokeForTenantAsync(tenant, new CheckTenantExpiries(today), ct);
        }

        return tenants.Count;
    }
}

/// <summary>Runs the expiry sweep shortly after start-up, then every few hours.</summary>
public sealed class ExpiryCheckService(IServiceScopeFactory scopes, ILogger<ExpiryCheckService> logger) : BackgroundService
{
    private static readonly TimeSpan FirstRun = TimeSpan.FromSeconds(45);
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
                    var accounts = await scope.ServiceProvider.GetRequiredService<ExpirySweep>().RunAsync(stoppingToken);
                    logger.LogInformation("Inventory expiry check done for {Accounts} account(s)", accounts);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogError(ex, "Inventory expiry check failed; will try again in {Every}", Every);
                }
            } while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }
}
