// One command starts everything: Postgres, RabbitMQ, Azurite, the API, the intake worker and the Angular app.
var builder = DistributedApplication.CreateBuilder(args);

// A preview (agent-pipeline's "Try it", or any second copy) sets COINOP_INSTANCE. It then gets
// containers of its own that are removed when it stops, with no named volumes, so it never
// touches your local data or clashes with your own `dotnet run`, and they are removed even when
// the preview is killed (see PreviewContainers). COINOP_WEB_PORT pins the web app's port so the
// preview knows where to open it.
var preview = !string.IsNullOrEmpty(builder.Configuration["COINOP_INSTANCE"]);
int? webPort = int.TryParse(builder.Configuration["COINOP_WEB_PORT"], out var port) ? port : null;

var postgres = builder.AddPostgres("postgres");
var messaging = builder.AddRabbitMQ("messaging").WithManagementPlugin();
var storage = builder.AddAzureStorage("storage");

if (preview)
{
    postgres.Labelled();
    messaging.Labelled();
    storage.RunAsEmulator(azurite => azurite.Labelled());
    PreviewContainers.Start();
}
else
{
    postgres.WithDataVolume("coinop-postgres").WithLifetime(ContainerLifetime.Persistent);
    messaging.WithDataVolume("coinop-rabbitmq").WithLifetime(ContainerLifetime.Persistent);
    storage.RunAsEmulator(azurite => azurite
        .WithDataVolume("coinop-azurite")
        .WithLifetime(ContainerLifetime.Persistent));
}

var database = postgres.AddDatabase("coinopdb");
var documents = storage.AddBlobs("documents");

var api = builder.AddDotnetProject("api", "../CoinOp.Api/CoinOp.Api.csproj")
    .WithReference(database).WaitFor(database)
    .WithReference(messaging).WaitFor(messaging)
    .WithReference(documents).WaitFor(documents)
    .WithHttpHealthCheck("/health");

// A preview loads the pre-generated Wolverine code (#53, docs/generated-code.md), as a deployment would: it fails to
// start if that code is stale, so run scripts/codegen.ps1 after adding or changing a handler. Your own run generates it.
if (preview) api.WithEnvironment("CoinOp__GeneratedCode", "Static");

// COINOP_SAMPLE_DATA=1 (set by the Playwright tests) makes the API skip appsettings.Local.json, so
// tests, screenshots and traces show the committed sample data, never the owner's real names.
if (builder.Configuration["COINOP_SAMPLE_DATA"] == "1")
{
    api.WithEnvironment("CoinOp__IgnoreLocalSettings", "true");
    // Made-up mail instead of Gmail (#18): connecting signs in nowhere, and the pickup runs only when asked.
    api.WithEnvironment("CoinOp__Gmail__Provider", "Sample");
    api.WithEnvironment("CoinOp__Gmail__PickupMinutes", "0");
}

// The worker reads receipts (#19) through short-lived links to the API, found by service discovery. The Claude API
// key comes from the worker's user secrets or ANTHROPIC_API_KEY (docs/receipt-reading.md); without one, receipts are
// left for manual entry. PDF-only statements (#21) are read there too, with the same key.
var intake = builder.AddDotnetProject("intake", "../CoinOp.Intake.Worker/CoinOp.Intake.Worker.csproj")
    .WithReference(messaging).WaitFor(messaging)
    .WithReference(api);
if (preview) intake.WithEnvironment("CoinOp__GeneratedCode", "Static");
// Previews and the Playwright tests read with made-up figures: never a call to the Claude API.
if (builder.Configuration["COINOP_SAMPLE_DATA"] == "1")
{
    intake.WithEnvironment("CoinOp__Receipts__Reader", "Sample");
    // ... and PDF statements (#21) with made-up rows.
    intake.WithEnvironment("CoinOp__Statements__Reader", "Sample");
    // ... and Inventory documents (#48) with made-up fields, the kind taken from the file name.
    intake.WithEnvironment("CoinOp__DocumentIntake__Reader", "Sample");
    // ... and retries (#52) a second or so apart, so a sample "outage" gives up quickly.
    intake.WithEnvironment("CoinOp__Intake__Retries__DelaysSeconds", "0.5,1,1");
}

builder.AddJavaScriptApp("web", "../../web/coinop-app", "start")
    .WithReference(api).WaitFor(api)
    .WithHttpEndpoint(port: webPort, env: "PORT")
    .WithExternalHttpEndpoints();

builder.Build().Run();
