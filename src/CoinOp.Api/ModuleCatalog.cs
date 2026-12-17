using CoinOp.Clients;
using CoinOp.Deadlines;
using CoinOp.Documents;
using CoinOp.Ledger;
using CoinOp.Payroll;
using CoinOp.SharedKernel.Modules;
using CoinOp.Subscriptions;

namespace CoinOp.Api;

public static class ModuleCatalog
{
    public static IReadOnlyList<IModule> All { get; } =
    [
        new LedgerModule(),
        new ClientsModule(),
        new SubscriptionsModule(),
        new DocumentsModule(),
        new DeadlinesModule(),
        new PayrollModule(),
    ];
}

public sealed record MeResponse(string TenantId, string DisplayName, IReadOnlyList<EntityResponse> Entities);

public sealed record EntityResponse(Guid Id, string Name, string Kind, string PlayerLabel);
