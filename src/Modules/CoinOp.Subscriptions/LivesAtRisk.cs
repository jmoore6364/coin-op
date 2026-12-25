using CoinOp.Contracts.Subscriptions;
using CoinOp.SharedKernel.Tenancy;
using Marten;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;

namespace CoinOp.Subscriptions;

// Home screen (#16): the lives at risk for one player. A life is at risk when it is drained (unused for
// 60 days) or renews within the next 7 days. Cancelled subscriptions are never at risk.
public sealed partial class SubscriptionsModule
{
    private static void MapAtRiskRoutes(RouteGroupBuilder group)
    {
        group.MapGet("/at-risk", async Task<Results<Ok<LivesAtRiskResponse>, ProblemHttpResult>> (
            Guid entityId, ICurrentUser user, ISubscriptionsStore store, TimeProvider clock, CancellationToken ct) =>
        {
            if (!user.CanAccess(new EntityId(entityId))) return NotYourPlayer();
            await using var session = store.QuerySession(user.TenantId.Value);
            var list = await session.Query<Subscription>().Where(s => s.EntityId == entityId).ToListAsync(ct);
            var today = Today(clock);
            var lives = LivesAtRiskRules.Pick(list, today);
            return TypedResults.Ok(new LivesAtRiskResponse(entityId, today, SubscriptionRules.RenewalNoticeDays,
                lives.Count(l => l.Drained), lives.Count(l => l.RenewsInDays is not null), lives));
        }).WithName("GetLivesAtRisk");
    }
}

public static class LivesAtRiskRules
{
    /// <summary>
    /// Active subscriptions that are drained, or bill from today through <see cref="SubscriptionRules.RenewalNoticeDays"/>
    /// days ahead. Drained first, then the soonest bill. Status is filtered here: enums are stored as strings.
    /// </summary>
    public static List<AtRiskLife> Pick(IEnumerable<Subscription> subscriptions, DateOnly today)
    {
        var until = today.AddDays(SubscriptionRules.RenewalNoticeDays);
        return subscriptions
            .Where(s => s.Status == SubscriptionStatus.Active)
            .Select(s => (s, drained: s.IsDrained(today), renewing: s.NextBillDate >= today && s.NextBillDate <= until))
            .Where(x => x.drained || x.renewing)
            .OrderByDescending(x => x.drained)
            .ThenBy(x => x.s.NextBillDate)
            .ThenBy(x => x.s.Vendor, StringComparer.OrdinalIgnoreCase)
            .Select(x => new AtRiskLife(x.s.Id, x.s.Vendor, x.s.Plan, x.s.PriceCents, x.s.BillingCycle, x.s.NextBillDate,
                x.drained, x.renewing ? x.s.NextBillDate.DayNumber - today.DayNumber : null))
            .ToList();
    }
}

/// <param name="RenewsInDays">Days until it bills (0 = today) when it renews within the notice window; else null.</param>
public sealed record AtRiskLife(
    Guid Id,
    string Vendor,
    string? Plan,
    long PriceCents,
    BillingCycle BillingCycle,
    DateOnly NextBillDate,
    bool Drained,
    int? RenewsInDays);

/// <summary>One entity's lives at risk. A life can be both drained and renewing soon; it is listed once.</summary>
public sealed record LivesAtRiskResponse(
    Guid EntityId,
    DateOnly Today,
    int RenewalWindowDays,
    int DrainedCount,
    int RenewingCount,
    List<AtRiskLife> Lives);
