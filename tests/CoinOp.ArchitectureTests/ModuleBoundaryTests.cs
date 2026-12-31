using System.Reflection;
using CoinOp.Api;
using CoinOp.Contracts.Intake;
using CoinOp.Intake.Worker;
using NetArchTest.Rules;

namespace CoinOp.ArchitectureTests;

/// <summary>
/// The rules that keep the modular monolith splittable. If one of these fails,
/// a module has reached into another module instead of going through Contracts.
/// </summary>
public sealed class ModuleBoundaryTests
{
    private static readonly Assembly[] ModuleAssemblies =
        ModuleCatalog.All.Select(m => m.GetType().Assembly).ToArray();

    private static readonly string[] ModuleNames =
        ModuleAssemblies.Select(a => a.GetName().Name!).ToArray();

    public static TheoryData<string> Modules => new(ModuleNames);

    [Theory]
    [MemberData(nameof(Modules))]
    public void Module_does_not_depend_on_other_modules(string module)
    {
        var assembly = ModuleAssemblies.Single(a => a.GetName().Name == module);
        var others = ModuleNames.Where(n => n != module).ToArray();

        var result = Types.InAssembly(assembly).ShouldNot().HaveDependencyOnAny(others).GetResult();

        result.IsSuccessful.ShouldBeTrue(Describe(result));
        assembly.GetReferencedAssemblies().Select(r => r.Name).ShouldNotContain(n => others.Contains(n));
    }

    [Theory]
    [MemberData(nameof(Modules))]
    public void Module_does_not_depend_on_the_host(string module)
    {
        var assembly = ModuleAssemblies.Single(a => a.GetName().Name == module);

        var result = Types.InAssembly(assembly).ShouldNot().HaveDependencyOn("CoinOp.Api").GetResult();

        result.IsSuccessful.ShouldBeTrue(Describe(result));
    }

    [Fact]
    public void Contracts_have_no_dependencies_so_any_service_can_use_them()
    {
        var forbidden = ModuleNames
            .Concat(["CoinOp.Api", "CoinOp.SharedKernel", "Marten", "Wolverine", "Microsoft.AspNetCore"])
            .ToArray();

        var result = Types.InAssembly(typeof(IntakeRequested).Assembly)
            .ShouldNot().HaveDependencyOnAny(forbidden).GetResult();

        result.IsSuccessful.ShouldBeTrue(Describe(result));
    }

    [Fact]
    public void Extracted_intake_worker_only_talks_through_contracts()
    {
        var forbidden = ModuleNames
            .Concat(["CoinOp.Api", "CoinOp.SharedKernel", "Marten"])
            .ToArray();

        var result = Types.InAssembly(typeof(IntakeRequestedHandler).Assembly)
            .ShouldNot().HaveDependencyOnAny(forbidden).GetResult();

        result.IsSuccessful.ShouldBeTrue(Describe(result));
    }

    /// <summary>
    /// Levels (#33) makes deadlines from Inventory's and Lives' events: it gets them through Contracts, never by reading those
    /// modules. Besides the rule above, Deadlines has no way to the database but its own Marten store (no Npgsql or Weasel of
    /// its own), and DeadlineSourcesTests checks at run time that the store only touches the "deadlines" schema.
    /// </summary>
    [Fact]
    public void Deadlines_reads_other_modules_only_through_contracts()
    {
        var deadlines = ModuleCatalog.All.Single(m => m.Name == "Deadlines").GetType().Assembly;

        deadlines.GetReferencedAssemblies().Select(r => r.Name)
            .ShouldNotContain(n => n == "CoinOp.Documents" || n == "CoinOp.Subscriptions");
        var result = Types.InAssembly(deadlines)
            .ShouldNot().HaveDependencyOnAny("CoinOp.Documents", "CoinOp.Subscriptions", "Npgsql", "Weasel")
            .GetResult();
        result.IsSuccessful.ShouldBeTrue(Describe(result));

        // The events it turns into deadlines are Contracts types.
        Types.InAssembly(deadlines).That().HaveNameEndingWith("SourceHandler").Should()
            .HaveDependencyOnAll("CoinOp.Contracts.Documents", "CoinOp.Contracts.Subscriptions").GetResult()
            .IsSuccessful.ShouldBeTrue();
    }

    /// <summary>
    /// Worlds (#38): Clients, like Deadlines, reaches the database only through its own Marten store (no Npgsql or Weasel of
    /// its own). ClientsTests checks at run time that the store, events included, only touches the "clients" schema.
    /// </summary>
    [Fact]
    public void Clients_reaches_the_database_only_through_its_own_store()
    {
        var clients = ModuleCatalog.All.Single(m => m.Name == "Clients").GetType().Assembly;

        var result = Types.InAssembly(clients).ShouldNot().HaveDependencyOnAny("Npgsql", "Weasel").GetResult();
        result.IsSuccessful.ShouldBeTrue(Describe(result));
    }

    [Fact]
    public void Every_module_owns_a_distinct_schema()
    {
        var schemas = ModuleCatalog.All.Select(m => m.Schema).ToList();

        schemas.Count.ShouldBe(6);
        schemas.ShouldBeUnique();
        schemas.ShouldNotContain("coinop");
        schemas.ShouldNotContain("wolverine");
    }

    [Fact]
    public void Only_ledger_and_clients_are_event_sourced()
    {
        ModuleCatalog.All.Where(m => m.EventSourced).Select(m => m.Name)
            .ShouldBe(["Ledger", "Clients"], ignoreOrder: true);
    }

    private static string Describe(NetArchTest.Rules.TestResult result) =>
        result.IsSuccessful
            ? ""
            : "Boundary broken by: " + string.Join(", ", result.FailingTypeNames ?? []);
}
