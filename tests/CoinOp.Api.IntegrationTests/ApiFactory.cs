using Microsoft.AspNetCore.Hosting;
using CoinOp.Clients;
using CoinOp.Deadlines;
using CoinOp.Documents;
using CoinOp.Documents.Mail;
using CoinOp.Ledger;
using CoinOp.Payroll;
using CoinOp.Subscriptions;
using Marten;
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

    /// <summary>The app's clock (TimeProvider): real time unless a test pins it.</summary>
    public TestClock Clock { get; } = new();

    /// <summary>The Inventory encryption key the tests run with (#25). Test-only: never a real key.</summary>
    public const string VaultTestKey = "AQIDBAUGBwgJCgsMDQ4PEBESExQVFhcYGRobHB0eHyA=";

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

        // Start the host and build every module's schema now, so no test's first request pays for it: on a slow
        // container start that first request could run past the HTTP client's timeout.
        _ = Server;
        foreach (var store in new IDocumentStore[]
                 {
                     Services.GetRequiredService<IDocumentStore>(),
                     Services.GetRequiredService<ILedgerStore>(),
                     Services.GetRequiredService<IVaultStore>(),
                     Services.GetRequiredService<ISubscriptionsStore>(),
                     Services.GetRequiredService<IClientsStore>(),
                     Services.GetRequiredService<IDeadlinesStore>(),
                     Services.GetRequiredService<IPayrollStore>(),
                 })
        {
            await store.Storage.ApplyAllConfiguredChangesToDatabaseAsync();
        }
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Development");
        // Tests use the committed sample data, never the owner's appsettings.Local.json.
        builder.UseSetting("CoinOp:IgnoreLocalSettings", "true");
        // Tests run the renewal, Inventory expiry and Levels reminder sweeps themselves instead of on a timer.
        builder.UseSetting("CoinOp:Subscriptions:RenewalCheck", "false");
        builder.UseSetting("CoinOp:Documents:ExpiryCheck", "false");
        builder.UseSetting("CoinOp:Deadlines:ReminderCheck", "false");
        // ... and the Worlds expected payment sweep (#39).
        builder.UseSetting("CoinOp:Clients:ExpectedPaymentCheck", "false");
        builder.UseSetting("CoinOp:Clients:DeadlineCheck", "false");
        // ... and the one-time republish of the deposits already in the ledger.
        builder.UseSetting("CoinOp:Ledger:TransactionBackfill", "false");
        // ... and the mail pickup too.
        builder.UseSetting("CoinOp:Gmail:PickupMinutes", "0");
        // A fixed Inventory key (#25), and no Development key folder in the user profile.
        builder.UseSetting("Documents:EncryptionKey", VaultTestKey);
        builder.UseSetting("Documents:KeyFolder", Path.Combine(Path.GetTempPath(), "coinop-tests-no-keys", Guid.NewGuid().ToString("N")));
        builder.ConfigureServices(services => services.DisableAllExternalWolverineTransports());
        builder.ConfigureTestServices(services =>
        {
            services.AddSingleton<IFileStore>(Files);
            services.AddSingleton<TimeProvider>(Clock);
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
