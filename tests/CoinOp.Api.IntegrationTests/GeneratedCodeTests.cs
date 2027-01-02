using JasperFx.CodeGeneration;
using Wolverine.Runtime.Handlers;
using Wolverine.Tracking;

namespace CoinOp.Api.IntegrationTests;

/// <summary>
/// The API's pre-generated handler code (#53, docs/generated-code.md) matches the handlers the modules have. Outside Development,
/// and in every preview, the API loads that code and finds its handlers through the generated registry, so a handler without
/// code would never run. If one of these fails, run scripts/codegen.ps1 and commit the result.
/// </summary>
[Collection(ApiCollection.Name)]
public sealed class GeneratedCodeTests(ApiFactory factory)
{
    private const string GeneratedNamespace = "Internal.Generated.WolverineHandlers";

    [Fact]
    public void Every_handler_of_the_api_has_pre_generated_code_and_no_other_code_is_left()
    {
        // The test host generates its code at run time (Development), from the handlers it found in the modules.
        var expected = factory.Host.GetRuntime().Handlers.Chains.Select(c => ((ICodeFile)c).FileName).Order().ToList();
        var generated = typeof(Program).Assembly.GetTypes()
            .Where(t => t.Namespace == GeneratedNamespace && typeof(MessageHandler).IsAssignableFrom(t))
            .Select(t => t.Name).Order().ToList();

        expected.ShouldNotBeEmpty();
        generated.ShouldBe(expected, "The pre-generated handler code is stale: run scripts/codegen.ps1.");
    }

    [Fact]
    public void The_pre_generated_registry_lists_the_handler_types_the_modules_have()
    {
        var registry = typeof(Program).Assembly.GetType($"{GeneratedNamespace}.GeneratedHandlerRegistry").ShouldNotBeNull();
        var listed = ((HandlerRegistry)Activator.CreateInstance(registry)!).HandlerTypes().Select(t => t.FullName).Order().ToList();
        var handlers = factory.Host.GetRuntime().Handlers.Chains.SelectMany(c => c.Handlers).Select(h => h.HandlerType.FullName)
            .Distinct().Order().ToList();

        listed.ShouldBe(handlers, "The pre-generated handler registry is stale: run scripts/codegen.ps1.");
    }
}
