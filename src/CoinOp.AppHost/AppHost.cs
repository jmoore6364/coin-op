// One command starts everything: Postgres, RabbitMQ, Azurite, the API, the intake worker and the Angular app.
var builder = DistributedApplication.CreateBuilder(args);

var postgres = builder.AddPostgres("postgres")
    .WithDataVolume("coinop-postgres")
    .WithLifetime(ContainerLifetime.Persistent);
var database = postgres.AddDatabase("coinopdb");

var messaging = builder.AddRabbitMQ("messaging")
    .WithManagementPlugin()
    .WithDataVolume("coinop-rabbitmq")
    .WithLifetime(ContainerLifetime.Persistent);

var storage = builder.AddAzureStorage("storage")
    .RunAsEmulator(azurite => azurite
        .WithDataVolume("coinop-azurite")
        .WithLifetime(ContainerLifetime.Persistent));
var documents = storage.AddBlobs("documents");

var api = builder.AddDotnetProject("api", "../CoinOp.Api/CoinOp.Api.csproj")
    .WithReference(database).WaitFor(database)
    .WithReference(messaging).WaitFor(messaging)
    .WithReference(documents).WaitFor(documents)
    .WithHttpHealthCheck("/health");

builder.AddDotnetProject("intake", "../CoinOp.Intake.Worker/CoinOp.Intake.Worker.csproj")
    .WithReference(messaging).WaitFor(messaging);

builder.AddJavaScriptApp("web", "../../web/coinop-app", "start")
    .WithReference(api).WaitFor(api)
    .WithHttpEndpoint(env: "PORT")
    .WithExternalHttpEndpoints();

builder.Build().Run();
