using Anthropic;
using CoinOp.Contracts.Documents;
using CoinOp.Contracts.Intake;
using CoinOp.Intake.Worker;
using CoinOp.Intake.Worker.Receipts;
using Wolverine;
using Wolverine.RabbitMQ;

var builder = Host.CreateApplicationBuilder(args);
builder.AddServiceDefaults();

builder.Services.AddSingleton<IDocumentExtractor, StubDocumentExtractor>();
builder.Services.AddSingleton(TimeProvider.System);

// Receipts (#19): read with the Claude API when a key is configured (user secrets or ANTHROPIC_API_KEY), with
// made-up figures for previews and tests, or left for manual entry when there is no key.
var receiptOptions = builder.Configuration.GetSection(ReceiptReadingOptions.Section).Get<ReceiptReadingOptions>() ?? new();
builder.Services.AddSingleton(receiptOptions);
// Plain registrations only: Wolverine builds its handlers from them without service location.
builder.Services.AddHttpClient(HttpReceiptFileSource.ClientName, http => http.BaseAddress = new Uri(receiptOptions.ApiBaseUrl));
builder.Services.AddSingleton<IReceiptFileSource, HttpReceiptFileSource>();
if (string.Equals(receiptOptions.Reader, "Sample", StringComparison.OrdinalIgnoreCase))
{
    builder.Services.AddSingleton<IReceiptReader, SampleReceiptReader>();
}
else if (ReceiptReadingOptions.ApiKey(builder.Configuration) is { } apiKey)
{
    builder.Services.AddSingleton(new AnthropicClient { ApiKey = apiKey });
    builder.Services.AddSingleton<IReceiptReader, ClaudeReceiptReader>();
}
else
{
    builder.Services.AddSingleton<IReceiptReader, NoKeyReceiptReader>();
}

builder.UseWolverine(opts =>
{
    var rabbit = builder.Configuration.GetConnectionString("messaging")
        ?? throw new InvalidOperationException("Connection string 'messaging' is missing.");
    opts.UseRabbitMq(new Uri(rabbit)).AutoProvision();
    opts.ListenToRabbitQueue(IntakeQueues.Requests);
    opts.ListenToRabbitQueue(IntakeQueues.Receipts);
    opts.PublishMessage<IntakeCompleted>().ToRabbitQueue(IntakeQueues.Results);
    opts.PublishMessage<ReceiptRead>().ToRabbitQueue(IntakeQueues.Results);
});

builder.Build().Run();
