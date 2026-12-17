using CoinOp.Contracts.Intake;
using CoinOp.Intake.Worker;
using Wolverine;
using Wolverine.RabbitMQ;

var builder = Host.CreateApplicationBuilder(args);
builder.AddServiceDefaults();

builder.Services.AddSingleton<IDocumentExtractor, StubDocumentExtractor>();

builder.UseWolverine(opts =>
{
    var rabbit = builder.Configuration.GetConnectionString("messaging")
        ?? throw new InvalidOperationException("Connection string 'messaging' is missing.");
    opts.UseRabbitMq(new Uri(rabbit)).AutoProvision();
    opts.ListenToRabbitQueue(IntakeQueues.Requests);
    opts.PublishMessage<IntakeCompleted>().ToRabbitQueue(IntakeQueues.Results);
});

builder.Build().Run();
