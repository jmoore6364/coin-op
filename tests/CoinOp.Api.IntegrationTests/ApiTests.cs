using System.Net;
using System.Net.Http.Json;
using CoinOp.Contracts.Intake;
using CoinOp.Documents;
using CoinOp.SharedKernel.Modules;
using Microsoft.Extensions.DependencyInjection;
using Wolverine;

namespace CoinOp.Api.IntegrationTests;

[Collection(ApiCollection.Name)]
public sealed class ApiTests(ApiFactory factory)
{
    private static readonly Guid BusinessEntity = Guid.Parse("0b9f6a52-3c1d-4b8e-9a51-0c0f1e7d2a01");
    private CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Health_check_passes()
    {
        var response = await factory.CreateClient().GetAsync("/health", Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Lists_all_six_modules()
    {
        var modules = await factory.CreateClient().GetFromJsonAsync<List<ModuleInfo>>("/api/modules", Ct);

        modules.ShouldNotBeNull();
        modules.Select(m => m.ArcadeName).ShouldBe(["Coins", "Worlds", "Lives", "Inventory", "Levels", "Payroll"]);
    }

    [Fact]
    public async Task Me_returns_both_players()
    {
        var me = await factory.CreateClient().GetFromJsonAsync<MeResponse>("/api/me", Ct);

        me.ShouldNotBeNull();
        me.Entities.Select(e => e.PlayerLabel).ShouldBe(["PLAYER 1", "PLAYER 2"]);
        me.Entities[0].Name.ShouldBe("Acme LLC");
    }

    [Fact]
    public async Task Intake_result_is_stored_in_the_documents_schema_for_the_tenant()
    {
        var requestId = Guid.NewGuid();
        var completed = new IntakeCompleted(
            requestId, "local", BusinessEntity, Guid.NewGuid(), "w9",
            [new ExtractedField("name", "Acme LLC", 0.99)], [], DateTimeOffset.UtcNow);

        using (var scope = factory.Services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<IMessageBus>().InvokeAsync(completed, Ct);
        }

        var results = await factory.CreateClient().GetFromJsonAsync<List<IntakeResultResponse>>("/api/documents/intake-results", Ct);
        results.ShouldNotBeNull();
        results.ShouldContain(r => r.Id == requestId && r.DocumentKind == "w9" && r.FieldCount == 1);
    }

    [Fact]
    public async Task Intake_ping_rejects_an_entity_the_user_cannot_access()
    {
        var response = await factory.CreateClient()
            .PostAsync($"/api/documents/intake-ping?entityId={Guid.NewGuid()}", null, Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }
}
