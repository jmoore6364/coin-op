using CoinOp.SharedKernel.Tenancy;
using Marten;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;

namespace CoinOp.Payroll;

// Payroll (#44): one entity's contract income (Payroll's own copy, from Clients' events) against its pay runs' cost, by month
// and for the year to date, with the income by contract. Read only; never across entities.
public sealed partial class PayrollModule
{
    private static void ConfigureIncomeStore(StoreOptions opts)
    {
        opts.Schema.For<ContractIncome>()
            .Identity(x => x.Id)
            .Index(x => x.EntityId);
    }

    private static void MapIncomeRoutes(RouteGroupBuilder group)
    {
        // The year given (this year when none is), through today.
        group.MapGet("/income", async Task<Results<Ok<IncomeVersusPayroll>, ProblemHttpResult>> (
            Guid entityId, int? year, ICurrentUser user, IPayrollStore store, TimeProvider clock, CancellationToken ct) =>
        {
            if (!user.CanAccess(new EntityId(entityId))) return NotYourEntity();
            await using var session = store.QuerySession(user.TenantId.Value);
            var income = await session.Query<ContractIncome>().Where(i => i.EntityId == entityId).ToListAsync(ct);
            var runs = await session.Query<PayRun>().Where(r => r.EntityId == entityId).ToListAsync(ct);
            var today = DateOnly.FromDateTime(clock.GetLocalNow().DateTime);
            var y = Math.Clamp(year ?? today.Year, 1, 9998);
            return TypedResults.Ok(IncomeVersusPayrollCalc.For(entityId, income, runs, y, today));
        }).WithName("GetIncomeVersusPayroll");
    }
}
