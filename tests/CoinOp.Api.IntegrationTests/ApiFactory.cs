using Microsoft.AspNetCore.Hosting;
using CoinOp.Documents.Mail;
using CoinOp.SharedKernel.Files;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Testcontainers.PostgreSql;
using Wolverine;

namespace CoinOp.Api.IntegrationTests;

/// <summary>Runs the real API host against a throwaway Postgres container. RabbitMQ is stubbed out, and files are kept in memory.</summary>
public sealed class ApiFactory : WebApplicationFactory<Program>, IAsyncLifetime
{
    private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder("postgres:17-alpine").Build();

    /// <summary>Stands in for blob storage: what the API stored, by key.</summary>
    public InMemoryFileStore Files { get; } = new();

    /// <summary>Stands in for Gmail (#18): never signs in anywhere.</summary>
    public FakeMailProvider Mail { get; } = new();

    /// <summary>The running host, for Wolverine message tracking.</summary>
    public IHost Host { get; private set; } = null!;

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
        // Tests run the renewal sweep themselves instead of on a timer.
        builder.UseSetting("CoinOp:Subscriptions:RenewalCheck", "false");
        // ... and the mail pickup too.
        builder.UseSetting("CoinOp:Gmail:PickupMinutes", "0");
        builder.ConfigureServices(services => services.DisableAllExternalWolverineTransports());
        builder.ConfigureTestServices(services =>
        {
            services.AddSingleton<IFileStore>(Files);
            services.AddScoped<IMailProvider>(_ => Mail);
            // Keys in memory: tests never write Data Protection keys into the user profile.
            services.AddDataProtection().UseEphemeralDataProtectionProvider();
        });
    }

    protected override IHost CreateHost(IHostBuilder builder)
    {
        Host = base.CreateHost(builder);
        return Host;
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
