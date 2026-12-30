using CoinOp.SharedKernel.Modules;
using CoinOp.SharedKernel.Persistence;
using Marten;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Wolverine.Marten;

namespace CoinOp.Documents;

/// <summary>Marker for this module's own Marten store (schema "documents").</summary>
public interface IVaultStore : IDocumentStore;

public sealed partial class DocumentsModule : IModule
{
    public string Name => "Documents";
    public string ArcadeName => "Inventory";
    public string Schema => "documents";
    public bool EventSourced => false;

    public void AddServices(IServiceCollection services, IConfiguration configuration)
    {
        services.AddMartenStore<IVaultStore>(opts =>
        {
            ModuleStore.ApplyDefaults(opts, configuration, Schema);
            Configure(opts);
        }).IntegrateWithWolverine();
        AddMailbox(services, configuration);
        AddReceiptReading(services);
        services.AddSingleton<StatementPdfReadLinks>();
        AddInventory(services, configuration);
        AddExpiryCheck(services, configuration);
    }

    public void MapEndpoints(IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/documents").WithTags("Documents");
        group.MapGet("/status", () => TypedResults.Ok(new ModuleInfo(Name, ArcadeName, Schema, EventSourced)))
            .WithName("GetDocumentsStatus");
        MapModuleEndpoints(group);
    }

    static partial void ConfigureStore(StoreOptions opts);
    static partial void MapRoutes(RouteGroupBuilder group);

    private static void Configure(StoreOptions opts) => ConfigureStore(opts);
    private static void MapModuleEndpoints(RouteGroupBuilder group) => MapRoutes(group);
}
