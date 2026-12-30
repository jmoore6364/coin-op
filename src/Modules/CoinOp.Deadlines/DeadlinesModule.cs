using CoinOp.SharedKernel.Modules;
using CoinOp.SharedKernel.Persistence;
using Marten;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Wolverine.Marten;

namespace CoinOp.Deadlines;

/// <summary>Marker for this module's own Marten store (schema "deadlines").</summary>
public interface IDeadlinesStore : IDocumentStore;

public sealed partial class DeadlinesModule : IModule
{
    public string Name => "Deadlines";
    public string ArcadeName => "Levels";
    public string Schema => "deadlines";
    public bool EventSourced => false;

    public void AddServices(IServiceCollection services, IConfiguration configuration)
    {
        services.AddMartenStore<IDeadlinesStore>(opts =>
        {
            ModuleStore.ApplyDefaults(opts, configuration, Schema);
            Configure(opts);
        }).IntegrateWithWolverine();

        AddReminderCheck(services, configuration);
    }

    public void MapEndpoints(IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/deadlines").WithTags("Deadlines");
        group.MapGet("/status", () => TypedResults.Ok(new ModuleInfo(Name, ArcadeName, Schema, EventSourced)))
            .WithName("GetDeadlinesStatus");
        MapModuleEndpoints(group);
    }

    static partial void ConfigureStore(StoreOptions opts);
    static partial void MapRoutes(RouteGroupBuilder group);

    private static void Configure(StoreOptions opts) => ConfigureStore(opts);
    private static void MapModuleEndpoints(RouteGroupBuilder group) => MapRoutes(group);
}
