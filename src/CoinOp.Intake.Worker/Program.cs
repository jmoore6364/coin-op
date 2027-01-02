using Anthropic;
using CoinOp.Contracts.Documents;
using CoinOp.Contracts.Intake;
using CoinOp.Contracts.Ledger;
using CoinOp.Intake.Worker;
using CoinOp.Intake.Worker.Documents;
using CoinOp.Intake.Worker.Receipts;
using CoinOp.Intake.Worker.Statements;
using JasperFx;
using JasperFx.CodeGeneration;
using Wolverine;
using Wolverine.RabbitMQ;

var builder = Host.CreateApplicationBuilder(args);
builder.AddServiceDefaults();

builder.Services.AddSingleton(TimeProvider.System);

// Receipts (#19): read with the Claude API when a key is configured (user secrets or ANTHROPIC_API_KEY), with
// made-up figures for previews and tests, or left for manual entry when there is no key.
var receiptOptions = builder.Configuration.GetSection(ReceiptReadingOptions.Section).Get<ReceiptReadingOptions>() ?? new();
builder.Services.AddSingleton(receiptOptions);
// Plain registrations only: Wolverine builds its handlers from them without service location.
builder.Services.AddHttpClient(HttpReceiptFileSource.ClientName, http => http.BaseAddress = new Uri(receiptOptions.ApiBaseUrl));
builder.Services.AddSingleton<IReceiptFileSource, HttpReceiptFileSource>();
var apiKey = ReceiptReadingOptions.ApiKey(builder.Configuration);
// The SDK's own spans are off, whatever the ANTHROPIC_OPEN_TELEMETRY* variables say: they could be set to hold the prompts
// and replies. The readers' spans (IntakeTelemetry, #52) hold the model and token counts only.
if (apiKey is not null) builder.Services.AddSingleton(new AnthropicClient { ApiKey = apiKey, OpenTelemetry = false });
if (string.Equals(receiptOptions.Reader, "Sample", StringComparison.OrdinalIgnoreCase))
{
    builder.Services.AddSingleton<IReceiptReader, SampleReceiptReader>();
}
else if (apiKey is not null)
{
    builder.Services.AddSingleton<IReceiptReader, ClaudeReceiptReader>();
}
else
{
    builder.Services.AddSingleton<IReceiptReader, NoKeyReceiptReader>();
}

// PDF-only statements (#21): the same key. Without one, every PDF statement comes back as "not set up".
var statementOptions = builder.Configuration.GetSection(StatementReadingOptions.Section).Get<StatementReadingOptions>() ?? new();
builder.Services.AddSingleton(statementOptions);
builder.Services.AddSingleton<IStatementFileSource, HttpStatementFileSource>();
if (string.Equals(statementOptions.Reader, "Sample", StringComparison.OrdinalIgnoreCase))
    builder.Services.AddSingleton<IStatementReader, SampleStatementReader>();
else if (apiKey is not null)
    builder.Services.AddSingleton<IStatementReader, ClaudeStatementReader>();
else
    builder.Services.AddSingleton<IStatementReader, NoKeyStatementReader>();

// Inventory documents (#47): fetched through their read link, then classified and read per type (#48) with the same key
// and, unless set, the receipt model. Without a key nothing is read; personal IDs are never sent (docs/document-intake.md).
var documentOptions = builder.Configuration.GetSection(DocumentReadingOptions.Section).Get<DocumentReadingOptions>() ?? new();
if (string.IsNullOrWhiteSpace(documentOptions.Model)) documentOptions.Model = receiptOptions.Model;
builder.Services.AddSingleton(documentOptions);
builder.Services.AddSingleton<IDocumentFileSource, HttpDocumentFileSource>();
if (string.Equals(documentOptions.Reader, "Sample", StringComparison.OrdinalIgnoreCase))
    builder.Services.AddSingleton<IDocumentReader, SampleDocumentReader>();
else if (apiKey is not null)
    builder.Services.AddSingleton<IDocumentReader, ClaudeDocumentReader>();
else
    builder.Services.AddSingleton<IDocumentReader, NoKeyDocumentReader>();

// Retries (#52): a failure that may pass is tried again with these cooldowns, then dead-lettered and answered as not read.
var retryOptions = builder.Configuration.GetSection(IntakeRetryOptions.Section).Get<IntakeRetryOptions>() ?? new();

// Handler code is pre-generated into Internal/Generated (#53, docs/generated-code.md), as in the API: loaded from this
// assembly outside Development, generated at run time in Development. CoinOp:GeneratedCode overrides that; previews use Static.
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
    IntakeFailurePolicies.Apply(opts, retryOptions);
    var rabbit = builder.Configuration.GetConnectionString("messaging")
        ?? throw new InvalidOperationException("Connection string 'messaging' is missing.");
    opts.UseRabbitMq(new Uri(rabbit)).AutoProvision();
    opts.ListenToRabbitQueue(IntakeQueues.Requests);
    opts.ListenToRabbitQueue(IntakeQueues.Receipts);
    opts.ListenToRabbitQueue(IntakeQueues.Statements);
    opts.PublishMessage<IntakeCompleted>().ToRabbitQueue(IntakeQueues.Results);
    // A document that was read comes back as its classification and one message per suggested deadline (#50).
    opts.PublishMessage<DocumentClassified>().ToRabbitQueue(IntakeQueues.Results);
    opts.PublishMessage<DeadlineSuggested>().ToRabbitQueue(IntakeQueues.Results);
    opts.PublishMessage<ReceiptRead>().ToRabbitQueue(IntakeQueues.Results);
    opts.PublishMessage<StatementPdfRead>().ToRabbitQueue(IntakeQueues.Results);
});

// `dotnet run -- codegen write` (scripts/codegen.ps1) writes the generated code. Without a command the worker just runs.
var worker = builder.Build();
if (args is [var command, ..] && !command.StartsWith('-')) return await worker.RunJasperFxCommands(args);
worker.Run();
return 0;
