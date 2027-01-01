using CoinOp.SharedKernel.Modules;
using CoinOp.SharedKernel.Persistence;
using Marten;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Wolverine.Marten;

namespace CoinOp.Ledger;

/// <summary>Marker for this module's own Marten store (schema "ledger").</summary>
public interface ILedgerStore : IDocumentStore;

public sealed partial class LedgerModule : IModule
{
    public string Name => "Ledger";
    public string ArcadeName => "Coins";
    public string Schema => "ledger";
    public bool EventSourced => true;

    public void AddServices(IServiceCollection services, IConfiguration configuration)
    {
        services.AddMartenStore<ILedgerStore>(opts =>
        {
            ModuleStore.ApplyDefaults(opts, configuration, Schema);
            Configure(opts);
        }).IntegrateWithWolverine();
        AddReceiptMatching(services, configuration);
        AddBackfill(services, configuration);
    }

    public void MapEndpoints(IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/ledger").WithTags("Ledger");
        group.MapGet("/status", () => TypedResults.Ok(new ModuleInfo(Name, ArcadeName, Schema, EventSourced)))
            .WithName("GetLedgerStatus");
        MapModuleEndpoints(group);
    }

    static partial void ConfigureStore(StoreOptions opts);
    static partial void MapRoutes(RouteGroupBuilder group);

    private static void Configure(StoreOptions opts) => ConfigureStore(opts);
    private static void MapModuleEndpoints(RouteGroupBuilder group) => MapRoutes(group);
}
