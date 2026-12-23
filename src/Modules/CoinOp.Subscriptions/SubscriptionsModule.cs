using CoinOp.SharedKernel.Modules;
using CoinOp.SharedKernel.Persistence;
using Marten;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Wolverine.Marten;

namespace CoinOp.Subscriptions;

/// <summary>Marker for this module's own Marten store (schema "subscriptions").</summary>
public interface ISubscriptionsStore : IDocumentStore;

public sealed partial class SubscriptionsModule : IModule
{
    public string Name => "Subscriptions";
    public string ArcadeName => "Lives";
    public string Schema => "subscriptions";
    public bool EventSourced => false;

    public void AddServices(IServiceCollection services, IConfiguration configuration)
    {
        services.AddMartenStore<ISubscriptionsStore>(opts =>
        {
            ModuleStore.ApplyDefaults(opts, configuration, Schema);
            Configure(opts);
        }).IntegrateWithWolverine();

        services.AddScoped<RenewalSweep>();
        // Tests turn the timer off and run the sweep themselves.
        if (configuration.GetValue("CoinOp:Subscriptions:RenewalCheck", true))
            services.AddHostedService<RenewalCheckService>();
    }

    public void MapEndpoints(IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/subscriptions").WithTags("Subscriptions");
        group.MapGet("/status", () => TypedResults.Ok(new ModuleInfo(Name, ArcadeName, Schema, EventSourced)))
            .WithName("GetSubscriptionsStatus");
        MapModuleEndpoints(group);
    }

    static partial void ConfigureStore(StoreOptions opts);
    static partial void MapRoutes(RouteGroupBuilder group);

    private static void Configure(StoreOptions opts) => ConfigureStore(opts);
    private static void MapModuleEndpoints(RouteGroupBuilder group) => MapRoutes(group);
}
