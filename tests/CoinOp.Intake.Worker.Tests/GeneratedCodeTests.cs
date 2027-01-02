using System.Reflection;
using CoinOp.Contracts.Documents;
using CoinOp.Contracts.Intake;
using CoinOp.Contracts.Ledger;
using CoinOp.Intake.Worker.Documents;
using CoinOp.Intake.Worker.Receipts;
using CoinOp.Intake.Worker.Statements;
using JasperFx;
using JasperFx.CodeGeneration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Wolverine;
using Wolverine.Runtime.Handlers;
using Wolverine.Tracking;

namespace CoinOp.Intake.Worker.Tests;

// The worker's pre-generated handler code (#53, docs/generated-code.md) matches its handlers, and a host loads it statically as
// a deployed worker and every preview do. If one of these fails, run scripts/codegen.ps1 and commit the result.
public sealed class GeneratedCodeTests
{
    private const string GeneratedNamespace = "Internal.Generated.WolverineHandlers";
    private static readonly Assembly Worker = typeof(IntakeRequestedHandler).Assembly;

    [Fact]
    public async Task Every_handler_of_the_worker_has_pre_generated_code_and_no_other_code_is_left()
    {
        using var host = await Start(TypeLoadMode.Dynamic);

        var expected = host.GetRuntime().Handlers.Chains.Select(c => ((ICodeFile)c).FileName).Order().ToList();
        var generated = Worker.GetTypes()
            .Where(t => t.Namespace == GeneratedNamespace && typeof(MessageHandler).IsAssignableFrom(t))
            .Select(t => t.Name).Order().ToList();

        expected.ShouldNotBeEmpty();
        generated.ShouldBe(expected, "The pre-generated handler code is stale: run scripts/codegen.ps1.");
    }

    [Fact]
    public async Task The_pre_generated_registry_lists_the_handler_types_the_worker_has()
    {
        using var host = await Start(TypeLoadMode.Dynamic);

        var registry = Worker.GetType($"{GeneratedNamespace}.GeneratedHandlerRegistry").ShouldNotBeNull();
        var listed = ((HandlerRegistry)Activator.CreateInstance(registry)!).HandlerTypes().Select(t => t.FullName).Order().ToList();
        var handlers = host.GetRuntime().Handlers.Chains.SelectMany(c => c.Handlers).Select(h => h.HandlerType.FullName)
            .Distinct().Order().ToList();

        listed.ShouldBe(handlers, "The pre-generated handler registry is stale: run scripts/codegen.ps1.");
    }

    [Fact]
    public async Task A_host_in_static_mode_starts_and_handles_a_request_with_the_pre_generated_code()
    {
        using var host = await Start(TypeLoadMode.Static);

        var handler = host.GetRuntime().Handlers.HandlerFor(typeof(IntakeRequested)).ShouldNotBeNull();
        var tracked = await host.TrackActivity().Timeout(TimeSpan.FromSeconds(30)).InvokeMessageAndWaitAsync(Request());

        handler.GetType().Namespace.ShouldBe(GeneratedNamespace);
        tracked.Sent.SingleMessage<IntakeCompleted>().Outcome.ShouldNotBe(IntakeOutcomes.Read);
    }

    // The worker's own handler discovery (its assembly, no explicit types) with stand-ins for the services it takes.
    private static Task<IHost> Start(TypeLoadMode mode) =>
        Host.CreateDefaultBuilder()
            .ConfigureLogging(l => l.ClearProviders())
            .ConfigureServices(services => services.CritterStackDefaults(x =>
            {
                x.Production.GeneratedCodeMode = x.Development.GeneratedCodeMode = mode;
                x.Production.AssertAllPreGeneratedTypesExist = x.Development.AssertAllPreGeneratedTypesExist = mode == TypeLoadMode.Static;
                x.Production.SourceCodeWritingEnabled = x.Development.SourceCodeWritingEnabled = false;
                x.ApplicationAssembly = Worker;
                x.RememberApplicationAssembly = false;
            }))
            .UseWolverine(opts =>
            {
                opts.ApplicationAssembly = Worker;
                opts.RememberApplicationAssembly = false;
                opts.Services.AddSingleton(TimeProvider.System);
                opts.Services.AddSingleton<IDocumentFileSource>(new NoFiles());
                opts.Services.AddSingleton<IDocumentReader, NoKeyDocumentReader>();
                opts.Services.AddSingleton<IReceiptFileSource>(new NoFiles());
                opts.Services.AddSingleton<IReceiptReader, NoKeyReceiptReader>();
                opts.Services.AddSingleton<IStatementFileSource>(new NoFiles());
                opts.Services.AddSingleton<IStatementReader, NoKeyStatementReader>();
                opts.Services.AddSingleton(new ReceiptReadingOptions());
                opts.Services.AddSingleton(new StatementReadingOptions());
                opts.Services.AddSingleton(new DocumentReadingOptions());
                IntakeFailurePolicies.Apply(opts, new IntakeRetryOptions());
                opts.PublishMessage<IntakeCompleted>().ToLocalQueue("results");
                opts.PublishMessage<DocumentClassified>().ToLocalQueue("results");
                opts.PublishMessage<DeadlineSuggested>().ToLocalQueue("results");
                opts.PublishMessage<ReceiptRead>().ToLocalQueue("results");
                opts.PublishMessage<StatementPdfRead>().ToLocalQueue("results");
            })
            .StartAsync(TestContext.Current.CancellationToken);

    private static IntakeRequested Request() =>
        new(Guid.NewGuid(), "local", Guid.NewGuid(), Guid.NewGuid(), "sample.pdf", "application/pdf",
            new DateTimeOffset(2027, 1, 1, 12, 0, 0, TimeSpan.Zero), "/api/documents/vault/x/read-file?token=t",
            DateTimeOffset.UtcNow.AddHours(1), "W9");

    /// <summary>A read link that has expired: nothing is fetched, so the request is answered as not read.</summary>
    private sealed class NoFiles : IDocumentFileSource, IReceiptFileSource, IStatementFileSource
    {
        public Task<DocumentFile?> FetchAsync(IntakeRequested request, CancellationToken ct) => Task.FromResult<DocumentFile?>(null);
        public Task<ReceiptFile?> FetchAsync(ReceiptReceived receipt, CancellationToken ct) => Task.FromResult<ReceiptFile?>(null);
        public Task<StatementFile?> FetchAsync(StatementPdfReceived statement, CancellationToken ct) => Task.FromResult<StatementFile?>(null);
    }
}
