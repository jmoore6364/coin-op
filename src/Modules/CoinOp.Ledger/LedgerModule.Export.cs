using CoinOp.Ledger.Export;
using CoinOp.SharedKernel.Tenancy;
using Marten;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;

namespace CoinOp.Ledger;

// Coins (#22): the ledger export for the accountant. One entity, one month or date range, as plain CSV built
// from the transaction list and transfer projections. Money never mixes between entities: the export names
// one entity and holds only its rows, and a transfer gives only that entity's side.
public sealed partial class LedgerModule
{
    private static void MapExportRoutes(RouteGroupBuilder group)
    {
        group.MapGet("/export", async Task<Results<FileContentHttpResult, ValidationProblem, ProblemHttpResult>> (
            Guid entityId, string? month, DateOnly? from, DateOnly? to, ICurrentUser user, ILedgerStore store, CancellationToken ct) =>
        {
            if (Player(user, entityId) is not { } player) return NotYourPlayer();
            if (ExportPeriod(month, from, to) is not { } period)
                return TypedResults.ValidationProblem(ExportPeriodErrors(month, from, to));

            await using var session = store.QuerySession(user.TenantId.Value);
            var months = LedgerExport.Months(period.From, period.To);
            var transactions = await session.Query<LedgerTransaction>()
                .Where(t => t.EntityId == entityId && t.Period.IsOneOf(months))
                .ToListAsync(ct);
            var accountIds = transactions.Select(t => t.AccountId).Distinct().ToArray();
            var accounts = accountIds.Length == 0 ? [] : (await session.LoadManyAsync<Account>(ct, accountIds)).ToDictionary(a => a.Id);
            // The same rule as listing transfers: both sides must be on the user's account.
            var transfers = (await session.Query<Transfer>()
                .Where(t => t.BusinessEntityId == entityId || t.PersonalEntityId == entityId)
                .ToListAsync(ct)).Where(t => CanSee(user, t));

            var rows = LedgerExport.Rows(entityId, period.From, period.To, transactions, accounts, transfers);
            return TypedResults.File(LedgerExport.CsvBytes(rows), "text/csv; charset=utf-8",
                LedgerExport.FileName(player.Name, period.From, period.To));
        })
        .Produces<string>(StatusCodes.Status200OK, "text/csv")
        .WithName("ExportLedger");
    }

    /// <summary>A month (yyyy-MM), or a from and to day. Null when neither is given right.</summary>
    internal static (DateOnly From, DateOnly To)? ExportPeriod(string? month, DateOnly? from, DateOnly? to) =>
        ExportPeriodErrors(month, from, to).Count > 0 ? null
        : month is not null ? LedgerExport.MonthRange(month)
        : (from!.Value, to!.Value);

    internal static Dictionary<string, string[]> ExportPeriodErrors(string? month, DateOnly? from, DateOnly? to)
    {
        var errors = new Dictionary<string, string[]>();
        if (month is not null)
        {
            if (from is not null || to is not null) errors["month"] = ["Give a month or a from and to day, not both."];
            else if (!MonthPattern().IsMatch(month)) errors["month"] = ["Give the month as yyyy-MM."];
            return errors;
        }
        if (from is null) errors["from"] = ["Give a month, or the first day to export."];
        if (to is null) errors["to"] = ["Give a month, or the last day to export."];
        if (from is { } f && to is { } t)
        {
            if (t < f) errors["to"] = ["The last day comes before the first."];
            else if (t.DayNumber - f.DayNumber + 1 > LedgerExport.MaxDays) errors["to"] = ["Export two years or less at a time."];
        }
        return errors;
    }
}
