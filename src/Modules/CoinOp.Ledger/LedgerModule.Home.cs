using System.Globalization;
using CoinOp.Ledger.Transactions;
using CoinOp.SharedKernel.Tenancy;
using Marten;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;

namespace CoinOp.Ledger;

// Home screen (#16): coins in, coins out and net for one player's month, read from the transaction list
// projection and the player's side of the transfer totals. Transfers count on their own side only.
// There is no endpoint for more than one entity.
public sealed partial class LedgerModule
{
    private static void MapHomeRoutes(RouteGroupBuilder group)
    {
        group.MapGet("/month-summary", async Task<Results<Ok<MonthSummaryResponse>, ValidationProblem, ProblemHttpResult>> (
            Guid entityId, string? month, ICurrentUser user, ILedgerStore store, TimeProvider clock, CancellationToken ct) =>
        {
            if (Player(user, entityId) is null) return NotYourPlayer();
            month ??= DateOnly.FromDateTime(clock.GetLocalNow().DateTime).ToString("yyyy-MM", CultureInfo.InvariantCulture);
            if (!MonthPattern().IsMatch(month)) return BadMonth();

            await using var session = store.QuerySession(user.TenantId.Value);
            var transactions = await session.Query<LedgerTransaction>()
                .Where(t => t.EntityId == entityId && t.Period == month)
                .ToListAsync(ct);
            var transfers = await session.LoadAsync<CategoryMonth>(CategoryMonth.Key(entityId, TransferAccountId, month), ct);
            var figures = MonthSummary.Of(transactions.Select(t => (t.AmountCents, (IReadOnlyList<CategoryLine>)t.Lines)), transfers?.Cents);
            var hasActivity = transactions.Count > 0 || (transfers?.Counts.Values.Any(c => c != 0) ?? false);
            return TypedResults.Ok(new MonthSummaryResponse(entityId, month, figures.InCents, figures.OutCents, figures.NetCents,
                figures.TransfersCents, hasActivity));
        }).WithName("GetMonthSummary");
    }
}

/// <summary>One entity's month: in is positive, out is zero or negative, net is in plus out.</summary>
/// <param name="TransfersCents">This entity's side of its transfers that month, already part of in and out.</param>
/// <param name="HasActivity">False when nothing was imported or transferred for the month.</param>
public sealed record MonthSummaryResponse(
    Guid EntityId,
    string Month,
    long InCents,
    long OutCents,
    long NetCents,
    long TransfersCents,
    bool HasActivity);
