using System.Text.Json.Serialization;
using CoinOp.Api;
using CoinOp.Api.Infrastructure;
using CoinOp.Contracts.Clients;
using CoinOp.Contracts.Documents;
using CoinOp.Contracts.Intake;
using CoinOp.Contracts.Ledger;
using CoinOp.SharedKernel.Files;
using CoinOp.SharedKernel.Modules;
using CoinOp.SharedKernel.Persistence;
using CoinOp.SharedKernel.Tenancy;
using JasperFx;
using JasperFx.CodeGeneration;
using JasperFx.Resources;
using Microsoft.AspNetCore.DataProtection;
using Marten;
using Scalar.AspNetCore;
using Wolverine;
using Wolverine.Marten;
using Wolverine.RabbitMQ;

var builder = WebApplication.CreateBuilder(args);
// Real names and entities live in appsettings.Local.json (gitignored); appsettings.json holds sample data.
if (!builder.Configuration.GetValue<bool>("CoinOp:IgnoreLocalSettings"))
    builder.Configuration.AddJsonFile("appsettings.Local.json", optional: true, reloadOnChange: true);

builder.AddServiceDefaults();

// The modular monolith: every module is loaded here and nowhere else.
var modules = ModuleCatalog.All;
builder.Services.AddSingleton(modules);

// Identity and files sit behind interfaces so SaaS can swap them without touching modules.
builder.Services.Configure<LocalUserOptions>(builder.Configuration.GetSection(LocalUserOptions.Section));
builder.Services.AddSingleton<ICurrentUser, LocalCurrentUser>();
builder.AddAzureBlobServiceClient("documents");
builder.Services.AddSingleton<IFileStore, BlobFileStore>();
builder.Services.AddSingleton(TimeProvider.System);
// Protects secrets kept at rest, such as the Gmail refresh token (#18). Keys stay in the user profile, outside the repo.
builder.Services.AddDataProtection().SetApplicationName("CoinOp");

// Main Marten store: holds Wolverine's durable inbox/outbox in its own schema.
builder.Services.AddMarten(opts =>
    {
        opts.Connection(builder.Configuration.GetConnectionString(ModuleStore.ConnectionName)
            ?? throw new InvalidOperationException("Connection string 'coinopdb' is missing."));
        opts.DatabaseSchemaName = "coinop";
        // Per-user display preferences (#35), such as arcade mode.
        opts.Schema.For<UserPreferences>();
    })
    .IntegrateWithWolverine(w => w.MessageStorageSchemaName = "wolverine")
    .UseLightweightSessions();

foreach (var module in modules)
{
    module.AddServices(builder.Services, builder.Configuration);
}

builder.Services.AddResourceSetupOnStartup();

// Wolverine handler code is pre-generated into Internal/Generated (#53, docs/generated-code.md) and
// loaded from this assembly outside Development, so a deployed API never compiles code at start-up. Development and the
// tests generate it at run time. CoinOp:GeneratedCode (Dynamic, Auto or Static) overrides that; previews use Static.
builder.Services.CritterStackDefaults(x =>
{
    x.Production.GeneratedCodeMode = TypeLoadMode.Static;
    x.Production.AssertAllPreGeneratedTypesExist = true;
    x.Production.SourceCodeWritingEnabled = false;
    if (Enum.TryParse<TypeLoadMode>(builder.Configuration["CoinOp:GeneratedCode"], ignoreCase: true, out var mode))
    {
        x.Development.GeneratedCodeMode = x.Production.GeneratedCodeMode = mode;
        x.Development.AssertAllPreGeneratedTypesExist = x.Production.AssertAllPreGeneratedTypesExist = mode == TypeLoadMode.Static;
    }
});

builder.UseWolverine(opts =>
{
    foreach (var module in modules)
    {
        opts.Discovery.IncludeAssembly(module.GetType().Assembly);
    }

    opts.Policies.UseDurableLocalQueues();
    opts.Policies.UseDurableOutboxOnAllSendingEndpoints();
    opts.Policies.UseDurableInboxOnAllListeners();

    // Charges linked to and unlinked from subscriptions (#15) are applied one at a time, in order.
    opts.PublishMessage<TransactionLinkedToSubscription>().ToLocalQueue("subscription-billing");
    opts.PublishMessage<TransactionUnlinkedFromSubscription>().ToLocalQueue("subscription-billing");
    opts.LocalQueue("subscription-billing").Sequential();
    // Receipts matched to and unmatched from charges (#20), the same way.
    opts.PublishMessage<ReceiptMatchedToTransaction>().ToLocalQueue("receipt-matches");
    opts.PublishMessage<ReceiptUnmatchedFromTransaction>().ToLocalQueue("receipt-matches");
    opts.LocalQueue("receipt-matches").Sequential();
    // The ledger's new and moved transactions, which Worlds keeps its own copy of to match deposits (#40), the same way.
    opts.PublishMessage<TransactionRecorded>().ToLocalQueue("client-deposits");
    opts.PublishMessage<TransactionMovedToEntity>().ToLocalQueue("client-deposits");
    opts.LocalQueue("client-deposits").Sequential();
    // Contract payments received and unmatched in Worlds, which Payroll keeps its own copy of to set against payroll (#44).
    opts.PublishMessage<PaymentReceived>().ToLocalQueue("payroll-income");
    opts.PublishMessage<PaymentUnmatched>().ToLocalQueue("payroll-income");
    opts.LocalQueue("payroll-income").Sequential();

    // The one extracted service: AI intake runs as its own process behind RabbitMQ.
    var rabbit = builder.Configuration.GetConnectionString("messaging")
        ?? throw new InvalidOperationException("Connection string 'messaging' is missing.");
    opts.UseRabbitMq(new Uri(rabbit)).AutoProvision();
    opts.PublishMessage<IntakeRequested>().ToRabbitQueue(IntakeQueues.Requests);
    // Receipts are read there too (#19); ReceiptRead comes back on the results queue.
    opts.PublishMessage<ReceiptReceived>().ToRabbitQueue(IntakeQueues.Receipts);
    // And PDF-only statements (#21); StatementPdfRead comes back on the results queue.
    opts.PublishMessage<StatementPdfReceived>().ToRabbitQueue(IntakeQueues.Statements);
    opts.ListenToRabbitQueue(IntakeQueues.Results);
});

// Numbers stay numbers in JSON (and in the generated TypeScript types).
builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.NumberHandling = JsonNumberHandling.Strict);

// OpenAPI 3.1: the Angular client generator does not read 3.2 yet.
builder.Services.AddOpenApi(o => o.OpenApiVersion = Microsoft.OpenApi.OpenApiSpecVersion.OpenApi3_1);

var app = builder.Build();

app.MapOpenApi();
if (app.Environment.IsDevelopment())
{
    app.MapScalarApiReference();
}

app.MapDefaultEndpoints();

var api = app.MapGroup("/api").WithTags("Coin-Op");
api.MapGet("/modules", (IReadOnlyList<IModule> all) =>
        TypedResults.Ok(all.Select(m => new ModuleInfo(m.Name, m.ArcadeName, m.Schema, m.EventSourced)).ToList()))
    .WithName("ListModules");
api.MapGet("/me", (ICurrentUser user) =>
        TypedResults.Ok(new MeResponse(
            user.TenantId.Value,
            user.DisplayName,
            user.Entities.Select(e => new EntityResponse(e.Id.Value, e.Name, e.Kind.ToString(), e.PlayerLabel)).ToList())))
    .WithName("GetMe");
api.MapPreferences();

foreach (var module in modules)
{
    module.MapEndpoints(app);
}

// `dotnet run -- codegen write` (scripts/codegen.ps1) writes the generated code. Without a command (only options, such as the
// --environment the test host passes) the API just runs, as before.
if (args is [var command, ..] && !command.StartsWith('-')) return await app.RunJasperFxCommands(args);
app.Run();
return 0;

/// <summary>Exposed for WebApplicationFactory in integration tests.</summary>
public partial class Program;
