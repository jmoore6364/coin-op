using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace CoinOp.SharedKernel.Modules;

/// <summary>
/// A module of the modular monolith. Each module owns its own Postgres schema and
/// talks to other modules only through CoinOp.Contracts messages. The host loads
/// modules through this interface, so a module can later move to its own service.
/// </summary>
public interface IModule
{
    /// <summary>Plain name, e.g. "Ledger".</summary>
    string Name { get; }

    /// <summary>Coin-Op name shown in arcade mode, e.g. "Coins".</summary>
    string ArcadeName { get; }

    /// <summary>The module's own Postgres schema.</summary>
    string Schema { get; }

    bool EventSourced { get; }

    void AddServices(IServiceCollection services, IConfiguration configuration);

    void MapEndpoints(IEndpointRouteBuilder endpoints);
}

public sealed record ModuleInfo(string Name, string ArcadeName, string Schema, bool EventSourced);
