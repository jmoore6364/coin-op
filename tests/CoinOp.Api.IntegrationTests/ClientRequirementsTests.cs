using System.Net;
using System.Net.Http.Json;
using CoinOp.Clients;
using Microsoft.AspNetCore.Mvc;

namespace CoinOp.Api.IntegrationTests;

// Worlds (#42): a client's requirements (COI, bank proof, workers' comp form, W-9, other) with renew-by dates. Dates are far
// off (2198), and every test deletes what it adds, so the deadline sweeps of other tests never meet them. Made-up names only.
[Collection(ApiCollection.Name)]
public sealed class ClientRequirementsTests(ApiFactory factory)
{
    private static readonly Guid Business = Guid.Parse("0b9f6a52-3c1d-4b8e-9a51-0c0f1e7d2a01");
    private static readonly Guid Personal = Guid.Parse("0b9f6a52-3c1d-4b8e-9a51-0c0f1e7d2a02");
    private static readonly DateOnly Far = new(2198, 3, 31);
    private CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly HttpClient _client = factory.CreateClient();

    private static string Tag() => Guid.NewGuid().ToString("N")[..8];

    private async Task<ClientResponse> CreateClient(Guid entityId, string name)
    {
        var response = await _client.PostAsJsonAsync($"/api/clients?entityId={entityId}", new ClientDetails(name, [], null), Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.Created);
        return (await response.Content.ReadFromJsonAsync<ClientResponse>(Ct))!;
    }

    private Task<HttpResponseMessage> PostRequirement(ClientResponse c, RequirementDetails d, Guid? entityId = null) =>
        _client.PostAsJsonAsync($"/api/clients/{c.Id}/requirements?entityId={entityId ?? c.EntityId}", d, Ct);

    private async Task<ClientRequirementResponse> Add(ClientResponse c, RequirementDetails d)
    {
        var response = await PostRequirement(c, d);
        response.StatusCode.ShouldBe(HttpStatusCode.Created, await response.Content.ReadAsStringAsync(Ct));
        return (await response.Content.ReadFromJsonAsync<ClientRequirementResponse>(Ct))!;
    }

    private async Task<List<ClientRequirementResponse>> List(ClientResponse c) =>
        (await _client.GetFromJsonAsync<List<ClientRequirementResponse>>($"/api/clients/{c.Id}/requirements?entityId={c.EntityId}", Ct))!;

    private async Task DeleteClient(ClientResponse c) =>
        (await _client.DeleteAsync($"/api/clients/{c.Id}?entityId={c.EntityId}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);

    [Fact]
    public async Task Adds_lists_edits_renews_and_deletes_requirements_of_a_client()
    {
        var client = await CreateClient(Business, $"Sample Client {Tag()}");
        try
        {
            var docId = Guid.NewGuid();
            var coi = await Add(client, new RequirementDetails(RequirementType.CertificateOfInsurance, null, Far, RequirementRecurrence.Yearly, docId, "Names Acme LLC as insured"));
            coi.Name.ShouldBe("Certificate of insurance");
            coi.ClientId.ShouldBe(client.Id);
            coi.EntityId.ShouldBe(Business);
            coi.DocumentId.ShouldBe(docId);
            coi.Notes.ShouldBe("Names Acme LLC as insured");
            coi.Status.ShouldBe(RequirementStatus.Current);
            coi.OnLevels.ShouldBeFalse();
            coi.DaysLeft.ShouldBe(Far.DayNumber - factory.Clock.Today.DayNumber);

            var other = await Add(client, new RequirementDetails(RequirementType.Other, "  Sample   safety plan ", Far.AddMonths(-2), RequirementRecurrence.None, null, null));
            other.Name.ShouldBe("Sample safety plan");
            (await List(client)).Select(r => r.Id).ShouldBe([other.Id, coi.Id]);

            // Edit: a W-9 now, no document.
            var put = await _client.PutAsJsonAsync($"/api/clients/requirements/{coi.Id}?entityId={Business}",
                new RequirementDetails(RequirementType.W9, null, Far, RequirementRecurrence.Yearly, null, null), Ct);
            put.StatusCode.ShouldBe(HttpStatusCode.OK);
            var edited = (await put.Content.ReadFromJsonAsync<ClientRequirementResponse>(Ct))!;
            edited.Type.ShouldBe(RequirementType.W9);
            edited.Name.ShouldBe("W-9");
            edited.DocumentId.ShouldBeNull();

            // Renewed: a yearly one moves on a year; a one-off needs the next date.
            var renewed = await _client.PostAsJsonAsync($"/api/clients/requirements/{coi.Id}/renew?entityId={Business}", new RenewRequirementRequest(null, docId), Ct);
            renewed.StatusCode.ShouldBe(HttpStatusCode.OK);
            var next = (await renewed.Content.ReadFromJsonAsync<ClientRequirementResponse>(Ct))!;
            next.RenewBy.ShouldBe(Far.AddYears(1));
            next.DocumentId.ShouldBe(docId);
            next.LastRenewedOn.ShouldBe(factory.Clock.Today);
            var once = await _client.PostAsJsonAsync($"/api/clients/requirements/{other.Id}/renew?entityId={Business}", new RenewRequirementRequest(null, null), Ct);
            once.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
            (await once.Content.ReadFromJsonAsync<ValidationProblemDetails>(Ct))!.Errors.ShouldContainKey("nextRenewBy");
            (await _client.PostAsJsonAsync($"/api/clients/requirements/{other.Id}/renew?entityId={Business}",
                new RenewRequirementRequest(Far.AddMonths(4), null), Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);

            // A monthly one anchored on the 31st: through February, the anchor day the page prefills from stays the 31st.
            var monthly = await Add(client, new RequirementDetails(RequirementType.BankProof, null, new DateOnly(2198, 1, 31), RequirementRecurrence.Monthly, null, null));
            monthly.AnchorDay.ShouldBe(31);
            var feb = (await (await _client.PostAsJsonAsync($"/api/clients/requirements/{monthly.Id}/renew?entityId={Business}",
                new RenewRequirementRequest(null, null), Ct)).Content.ReadFromJsonAsync<ClientRequirementResponse>(Ct))!;
            (feb.RenewBy, feb.AnchorDay).ShouldBe((new DateOnly(2198, 2, 28), 31));
            var mar = (await (await _client.PostAsJsonAsync($"/api/clients/requirements/{monthly.Id}/renew?entityId={Business}",
                new RenewRequirementRequest(null, null), Ct)).Content.ReadFromJsonAsync<ClientRequirementResponse>(Ct))!;
            mar.RenewBy.ShouldBe(new DateOnly(2198, 3, 31));
            (await _client.DeleteAsync($"/api/clients/requirements/{monthly.Id}?entityId={Business}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);

            (await _client.DeleteAsync($"/api/clients/requirements/{other.Id}?entityId={Business}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
            (await List(client)).ShouldHaveSingleItem().Id.ShouldBe(coi.Id);
        }
        finally
        {
            // Deleting the client takes its requirements with it.
            await DeleteClient(client);
        }
    }

    [Fact]
    public async Task Bad_input_is_a_validation_problem()
    {
        var client = await CreateClient(Business, $"Sample Client {Tag()}");
        try
        {
            var noName = await PostRequirement(client, new RequirementDetails(RequirementType.Other, " ", Far, RequirementRecurrence.None, null, null));
            noName.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
            (await noName.Content.ReadFromJsonAsync<ValidationProblemDetails>(Ct))!.Errors.ShouldContainKey("name");
            var badDate = await PostRequirement(client, new RequirementDetails(RequirementType.BankProof, null, new DateOnly(1800, 1, 1), RequirementRecurrence.None, null, null));
            (await badDate.Content.ReadFromJsonAsync<ValidationProblemDetails>(Ct))!.Errors.ShouldContainKey("renewBy");

            var coi = await Add(client, new RequirementDetails(RequirementType.CertificateOfInsurance, null, Far, RequirementRecurrence.Yearly, null, null));
            var badEdit = await _client.PutAsJsonAsync($"/api/clients/requirements/{coi.Id}?entityId={Business}",
                new RequirementDetails(RequirementType.Other, null, Far, RequirementRecurrence.Yearly, null, null), Ct);
            badEdit.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
            var backwards = await _client.PostAsJsonAsync($"/api/clients/requirements/{coi.Id}/renew?entityId={Business}",
                new RenewRequirementRequest(Far.AddDays(-1), null), Ct);
            backwards.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        }
        finally
        {
            await DeleteClient(client);
        }
    }

    [Fact]
    public async Task Another_players_client_or_requirement_is_not_found_and_a_stranger_is_refused()
    {
        var client = await CreateClient(Business, $"Sample Client {Tag()}");
        var personalClient = await CreateClient(Personal, $"Sample Client Two {Tag()}");
        ClientRequirementResponse? kept = null;
        try
        {
            var coi = kept = await Add(client, new RequirementDetails(RequirementType.CertificateOfInsurance, null, Far, RequirementRecurrence.Yearly, null, null));
            var details = new RequirementDetails(RequirementType.BankProof, null, Far, RequirementRecurrence.None, null, null);

            // 404: an unknown client or requirement, or one of the other player.
            (await _client.GetAsync($"/api/clients/{Guid.NewGuid()}/requirements?entityId={Business}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
            (await _client.GetAsync($"/api/clients/{client.Id}/requirements?entityId={Personal}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
            (await PostRequirement(client, details, Personal)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
            (await PostRequirement(personalClient, details, Business)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
            (await _client.PutAsJsonAsync($"/api/clients/requirements/{coi.Id}?entityId={Personal}", details, Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
            (await _client.PutAsJsonAsync($"/api/clients/requirements/{Guid.NewGuid()}?entityId={Business}", details, Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
            (await _client.PostAsJsonAsync($"/api/clients/requirements/{coi.Id}/renew?entityId={Personal}", new RenewRequirementRequest(null, null), Ct))
                .StatusCode.ShouldBe(HttpStatusCode.NotFound);
            (await _client.PostAsJsonAsync($"/api/clients/requirements/{Guid.NewGuid()}/renew?entityId={Business}", new RenewRequirementRequest(null, null), Ct))
                .StatusCode.ShouldBe(HttpStatusCode.NotFound);
            (await _client.DeleteAsync($"/api/clients/requirements/{coi.Id}?entityId={Personal}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
            (await _client.DeleteAsync($"/api/clients/requirements/{Guid.NewGuid()}?entityId={Business}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);

            // 403: a player that is not on the account.
            var stranger = Guid.NewGuid();
            (await _client.GetAsync($"/api/clients/{client.Id}/requirements?entityId={stranger}", Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
            (await PostRequirement(client, details, stranger)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
            (await _client.PutAsJsonAsync($"/api/clients/requirements/{coi.Id}?entityId={stranger}", details, Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
            (await _client.PostAsJsonAsync($"/api/clients/requirements/{coi.Id}/renew?entityId={stranger}", new RenewRequirementRequest(null, null), Ct))
                .StatusCode.ShouldBe(HttpStatusCode.Forbidden);
            (await _client.DeleteAsync($"/api/clients/requirements/{coi.Id}?entityId={stranger}", Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);

            // Still there, unchanged.
            (await List(client)).ShouldHaveSingleItem().Type.ShouldBe(RequirementType.CertificateOfInsurance);
        }
        finally
        {
            await DeleteClient(client);
            await DeleteClient(personalClient);
        }

        // Its requirements went with the client.
        (await _client.DeleteAsync($"/api/clients/requirements/{kept!.Id}?entityId={Business}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }
}
