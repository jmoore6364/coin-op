using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Testcontainers.PostgreSql;
using Wolverine;

namespace CoinOp.Api.IntegrationTests;

/// <summary>Runs the real API host against a throwaway Postgres container. RabbitMQ is stubbed out.</summary>
public sealed class ApiFactory : WebApplicationFactory<Program>, IAsyncLifetime
{
    private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder("postgres:17-alpine").Build();

    public async ValueTask InitializeAsync()
    {
        await _postgres.StartAsync();

        // Program reads these while building the host, so set them before the first request.
        Environment.SetEnvironmentVariable("ConnectionStrings__coinopdb", _postgres.GetConnectionString());
        Environment.SetEnvironmentVariable("ConnectionStrings__messaging", "amqp://guest:guest@localhost:5672");
        Environment.SetEnvironmentVariable("ConnectionStrings__documents", "UseDevelopmentStorage=true");
        Environment.SetEnvironmentVariable("Aspire__Azure__Storage__Blobs__DisableHealthChecks", "true");
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Development");
        // Tests use the committed sample data, never the owner's appsettings.Local.json.
        builder.UseSetting("CoinOp:IgnoreLocalSettings", "true");
        builder.ConfigureServices(services => services.DisableAllExternalWolverineTransports());
    }

    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync();
        await _postgres.DisposeAsync();
    }
}

[CollectionDefinition(Name)]
public sealed class ApiCollection : ICollectionFixture<ApiFactory>
{
    public const string Name = "api";
}
