using CoinOp.SharedKernel.Modules;
using CoinOp.SharedKernel.Persistence;
using Marten;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Wolverine.Marten;

namespace CoinOp.Payroll;

/// <summary>Marker for this module's own Marten store (schema "payroll").</summary>
public interface IPayrollStore : IDocumentStore;

public sealed partial class PayrollModule : IModule
{
    public string Name => "Payroll";
    public string ArcadeName => "Payroll";
    public string Schema => "payroll";
    public bool EventSourced => false;

    public void AddServices(IServiceCollection services, IConfiguration configuration)
    {
        services.AddMartenStore<IPayrollStore>(opts =>
        {
            ModuleStore.ApplyDefaults(opts, configuration, Schema);
            Configure(opts);
        }).IntegrateWithWolverine();
    }

    public void MapEndpoints(IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/payroll").WithTags("Payroll");
        group.MapGet("/status", () => TypedResults.Ok(new ModuleInfo(Name, ArcadeName, Schema, EventSourced)))
            .WithName("GetPayrollStatus");
        MapModuleEndpoints(group);
    }

    static partial void ConfigureStore(StoreOptions opts);
    static partial void MapRoutes(RouteGroupBuilder group);

    private static void Configure(StoreOptions opts) => ConfigureStore(opts);
    private static void MapModuleEndpoints(RouteGroupBuilder group) => MapRoutes(group);
}
