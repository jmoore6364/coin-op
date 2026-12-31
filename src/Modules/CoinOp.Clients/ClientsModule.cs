using CoinOp.SharedKernel.Modules;
using CoinOp.SharedKernel.Persistence;
using Marten;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Wolverine.Marten;

namespace CoinOp.Clients;

/// <summary>Marker for this module's own Marten store (schema "clients").</summary>
public interface IClientsStore : IDocumentStore;

public sealed partial class ClientsModule : IModule
{
    public string Name => "Clients";
    public string ArcadeName => "Worlds";
    public string Schema => "clients";
    public bool EventSourced => true;

    public void AddServices(IServiceCollection services, IConfiguration configuration)
    {
        services.AddMartenStore<IClientsStore>(opts =>
        {
            ModuleStore.ApplyDefaults(opts, configuration, Schema);
            Configure(opts);
        }).IntegrateWithWolverine();
        AddExpectedPaymentServices(services, configuration);
        AddRequirementServices(services, configuration);
    }

    public void MapEndpoints(IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/clients").WithTags("Clients");
        group.MapGet("/status", () => TypedResults.Ok(new ModuleInfo(Name, ArcadeName, Schema, EventSourced)))
            .WithName("GetClientsStatus");
        MapModuleEndpoints(group);
    }

    static partial void ConfigureStore(StoreOptions opts);
    static partial void MapRoutes(RouteGroupBuilder group);

    private static void Configure(StoreOptions opts) => ConfigureStore(opts);
    private static void MapModuleEndpoints(RouteGroupBuilder group) => MapRoutes(group);
}
