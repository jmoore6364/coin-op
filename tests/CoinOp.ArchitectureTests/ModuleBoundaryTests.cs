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
    /// The extraction evaluation tool (#51) runs the worker's own readers on local sample files: like the worker, it knows
    /// only the worker and Contracts, never a module, the API or a database.
    /// </summary>
    [Fact]
    public void Intake_evaluation_tool_uses_only_the_worker_and_contracts()
    {
        var assembly = typeof(CoinOp.Intake.Eval.EvalRunner).Assembly;
        var forbidden = ModuleNames
            .Concat(["CoinOp.Api", "CoinOp.SharedKernel", "Marten", "Wolverine", "Npgsql"])
            .ToArray();

        var result = Types.InAssembly(assembly).ShouldNot().HaveDependencyOnAny(forbidden).GetResult();

        result.IsSuccessful.ShouldBeTrue(Describe(result));
        assembly.GetReferencedAssemblies().Select(r => r.Name).ShouldNotContain(n => forbidden.Contains(n));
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
            .ShouldNotContain(n => n == "CoinOp.Documents" || n == "CoinOp.Subscriptions" || n == "CoinOp.Clients");
        var result = Types.InAssembly(deadlines)
            .ShouldNot().HaveDependencyOnAny("CoinOp.Documents", "CoinOp.Subscriptions", "CoinOp.Clients", "Npgsql", "Weasel")
            .GetResult();
        result.IsSuccessful.ShouldBeTrue(Describe(result));

        // The events it turns into deadlines are Contracts types.
        Types.InAssembly(deadlines).That().HaveNameEndingWith("SourceHandler").Should()
            .HaveDependencyOnAll("CoinOp.Contracts.Documents", "CoinOp.Contracts.Subscriptions", "CoinOp.Contracts.Clients").GetResult()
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

    /// <summary>
    /// Worlds (#42): contract renewals and client requirements become Levels deadlines through events Clients publishes
    /// (CoinOp.Contracts.Clients). Clients does not know who listens: it references neither the Deadlines module nor the
    /// Deadlines contracts. DeadlineSourcesTests and ClientsTests check at run time that each store keeps to its own schema.
    /// </summary>
    [Fact]
    public void Clients_publishes_its_deadline_dates_without_knowing_Deadlines()
    {
        var clients = ModuleCatalog.All.Single(m => m.Name == "Clients").GetType().Assembly;

        clients.GetReferencedAssemblies().Select(r => r.Name).ShouldNotContain("CoinOp.Deadlines");
        var result = Types.InAssembly(clients).ShouldNot().HaveDependencyOnAny("CoinOp.Deadlines", "CoinOp.Contracts.Deadlines").GetResult();
        result.IsSuccessful.ShouldBeTrue(Describe(result));

        // The events are Contracts types, which Clients publishes from its deadline check.
        Types.InAssembly(clients).That().HaveName("CheckClientDeadlinesHandler").Should()
            .HaveDependencyOn("CoinOp.Contracts.Clients").GetResult().IsSuccessful.ShouldBeTrue();
        typeof(CoinOp.Contracts.Clients.ContractRenewalDue).Assembly.GetName().Name.ShouldBe("CoinOp.Contracts");
    }

    /// <summary>
    /// Payroll (#43), like Clients, reaches the database only through its own Marten store (no Npgsql or Weasel of its own), and
    /// talks to no other module. PayrollTests checks at run time that the store only touches the "payroll" schema.
    /// </summary>
    [Fact]
    public void Payroll_reaches_the_database_only_through_its_own_store()
    {
        var payroll = ModuleCatalog.All.Single(m => m.Name == "Payroll").GetType().Assembly;

        var result = Types.InAssembly(payroll).ShouldNot().HaveDependencyOnAny("Npgsql", "Weasel").GetResult();
        result.IsSuccessful.ShouldBeTrue(Describe(result));
    }

    /// <summary>
    /// The review queue (#50): confirming a read document in Inventory makes Levels deadlines and a draft Worlds contract only
    /// through events Documents publishes (CoinOp.Contracts.Documents: DocumentDeadlineConfirmed, ContractDocumentConfirmed).
    /// Documents knows neither listener: it references neither module nor their contracts. Levels and Worlds consume the events
    /// from Contracts, never Documents itself. DeadlineSourcesTests and ClientsTests check at run time that each store keeps to
    /// its own schema while handling them.
    /// </summary>
    [Fact]
    public void The_review_queue_reaches_Levels_and_Worlds_only_through_published_events()
    {
        var documents = ModuleCatalog.All.Single(m => m.Name == "Documents").GetType().Assembly;
        var clients = ModuleCatalog.All.Single(m => m.Name == "Clients").GetType().Assembly;
        var deadlines = ModuleCatalog.All.Single(m => m.Name == "Deadlines").GetType().Assembly;

        documents.GetReferencedAssemblies().Select(r => r.Name).ShouldNotContain(n => n == "CoinOp.Clients" || n == "CoinOp.Deadlines");
        Types.InAssembly(documents).ShouldNot()
            .HaveDependencyOnAny("CoinOp.Clients", "CoinOp.Deadlines", "CoinOp.Contracts.Clients", "CoinOp.Contracts.Deadlines").GetResult()
            .IsSuccessful.ShouldBeTrue();
        Types.InAssembly(documents).That().HaveName("VaultReview").Should().HaveDependencyOn("CoinOp.Contracts.Documents").GetResult()
            .IsSuccessful.ShouldBeTrue();

        // The listeners take the events from Contracts.
        Types.InAssembly(clients).That().HaveName("ContractDocumentConfirmedHandler").Should().HaveDependencyOn("CoinOp.Contracts.Documents").GetResult()
            .IsSuccessful.ShouldBeTrue();
        Types.InAssembly(deadlines).That().HaveName("DeadlineSourceHandler").Should().HaveDependencyOn("CoinOp.Contracts.Documents").GetResult()
            .IsSuccessful.ShouldBeTrue();
        clients.GetReferencedAssemblies().Select(r => r.Name).ShouldNotContain("CoinOp.Documents");
        foreach (var e in new[] { typeof(CoinOp.Contracts.Documents.DocumentDeadlineConfirmed), typeof(CoinOp.Contracts.Documents.ContractDocumentConfirmed),
                     typeof(DocumentClassified), typeof(DeadlineSuggested) })
            e.Assembly.GetName().Name.ShouldBe("CoinOp.Contracts");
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
