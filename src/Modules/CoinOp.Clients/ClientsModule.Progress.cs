using CoinOp.SharedKernel.Tenancy;
using Marten;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;

namespace CoinOp.Clients;

// Worlds (#41): income received against expected, per contract and per client, and the renewal calendar. Read only; the
// rules are in ContractProgress. Every route names the entity: a player not on the account is 403, a client that is not
// that player's (or does not exist) is 404.
public sealed partial class ClientsModule
{
    private static void MapProgressRoutes(RouteGroupBuilder group)
    {
        group.MapGet("/progress", async Task<Results<Ok<List<ClientProgressResponse>>, NotFound, ProblemHttpResult>> (
            Guid entityId, Guid? clientId, ICurrentUser user, IClientsStore store, TimeProvider clock, CancellationToken ct) =>
        {
            if (!user.CanAccess(new EntityId(entityId))) return NotYourPlayer();
            await using var session = store.QuerySession(user.TenantId.Value);
            List<Client> clients;
            IReadOnlyList<Contract> contracts;
            IReadOnlyList<ExpectedPayment> payments;
            if (clientId is { } id)
            {
                if (await LoadClient(session, id, entityId, ct) is not { } client) return TypedResults.NotFound();
                clients = [client];
                contracts = await ContractsOf(session, client, ct);
                payments = await session.Query<ExpectedPayment>().Where(p => p.EntityId == entityId && p.ClientId == id).ToListAsync(ct);
            }
            else
            {
                clients = [.. await session.Query<Client>().Where(c => c.EntityId == entityId).ToListAsync(ct)];
                contracts = await session.Query<Contract>().Where(c => c.EntityId == entityId).ToListAsync(ct);
                payments = await session.Query<ExpectedPayment>().Where(p => p.EntityId == entityId).ToListAsync(ct);
            }
            var today = Today(clock);
            return TypedResults.Ok(clients.OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
                .Select(c => ContractProgress.ForClient(c, contracts, payments, today)).ToList());
        }).WithName("ListClientProgress");

        group.MapGet("/calendar", async Task<Results<Ok<RenewalCalendarResponse>, ProblemHttpResult>> (
            Guid entityId, ICurrentUser user, IClientsStore store, TimeProvider clock, CancellationToken ct) =>
        {
            if (!user.CanAccess(new EntityId(entityId))) return NotYourPlayer();
            await using var session = store.QuerySession(user.TenantId.Value);
            var today = Today(clock);
            var until = today.AddMonths(ContractProgress.CalendarMonths);
            var clients = await session.Query<Client>().Where(c => c.EntityId == entityId).ToListAsync(ct);
            var contracts = await session.Query<Contract>().Where(c => c.EntityId == entityId).ToListAsync(ct);
            var payments = await session.Query<ExpectedPayment>()
                .Where(p => p.EntityId == entityId && p.DueDate >= today && p.DueDate <= until).ToListAsync(ct);
            return TypedResults.Ok(ContractProgress.Calendar(clients, contracts, payments, today));
        }).WithName("GetRenewalCalendar");
    }
}
