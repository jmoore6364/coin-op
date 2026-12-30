using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using CoinOp.Documents;
using CoinOp.Documents.Vault;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;

namespace CoinOp.Api.IntegrationTests;

// Inventory (#27): power-ups, the documents pinned to the top of an entity's Inventory in the owner's order. Made-up files only.
// The tests share one database, so each starts by unpinning whatever another test left pinned.
[Collection(ApiCollection.Name)]
public sealed class VaultPowerUpsTests(ApiFactory factory)
{
    private static readonly Guid Business = Guid.Parse("0b9f6a52-3c1d-4b8e-9a51-0c0f1e7d2a01");
    private static readonly Guid Personal = Guid.Parse("0b9f6a52-3c1d-4b8e-9a51-0c0f1e7d2a02");
    private CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly HttpClient _client = factory.CreateClient();

    private static byte[] Sample(string marker) => Encoding.ASCII.GetBytes($"%PDF-1.7\n% SAMPLE {marker} for Acme LLC\n%%EOF\n");

    private async Task<VaultDocumentResponse> Upload(Guid entity, string title, string type = "W9")
    {
        var form = new MultipartFormDataContent
        {
            { new StringContent(type), "type" },
            { new StringContent(title), "title" },
        };
        var file = new ByteArrayContent(Sample(title));
        file.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        file.Headers.ContentDisposition = new ContentDispositionHeaderValue("form-data") { Name = "\"file\"", FileNameStar = "sample.pdf" };
        form.Add(file);
        var response = await _client.PostAsync($"/api/documents/vault?entityId={entity}", form, Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.Created, await response.Content.ReadAsStringAsync(Ct));
        return (await response.Content.ReadFromJsonAsync<VaultDocumentResponse>(Ct))!;
    }

    private Task<HttpResponseMessage> Pin(Guid id, Guid entity, int? position = null) =>
        _client.PutAsJsonAsync($"/api/documents/vault/{id}/power-up?entityId={entity}", new { position }, Ct);

    private async Task<List<VaultDocumentResponse>> PinOk(VaultDocumentResponse d, int? position = null)
    {
        var response = await Pin(d.Id, d.EntityId, position);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        return (await response.Content.ReadFromJsonAsync<List<VaultDocumentResponse>>(Ct))!;
    }

    private Task<HttpResponseMessage> Unpin(Guid id, Guid entity) =>
        _client.DeleteAsync($"/api/documents/vault/{id}/power-up?entityId={entity}", Ct);

    private async Task<List<VaultDocumentResponse>> PowerUps(Guid entity)
    {
        var response = await _client.GetAsync($"/api/documents/vault/power-ups?entityId={entity}", Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        return (await response.Content.ReadFromJsonAsync<List<VaultDocumentResponse>>(Ct))!;
    }

    private async Task<List<VaultDocumentResponse>> Documents(Guid entity) =>
        (await _client.GetFromJsonAsync<List<VaultDocumentResponse>>($"/api/documents/vault?entityId={entity}", Ct))!;

    private async Task ClearPowerUps(Guid entity)
    {
        foreach (var d in await PowerUps(entity))
            (await Unpin(d.Id, entity)).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Pinned_documents_come_back_in_the_owners_order()
    {
        await ClearPowerUps(Business);
        var w9 = await Upload(Business, "Sample W-9");
        var coi = await Upload(Business, "Sample certificate of insurance", "CertificateOfInsurance");
        var standing = await Upload(Business, "Sample good standing", "GoodStanding");
        var other = await Upload(Business, "Sample agreement", "Agreement");

        (await PinOk(w9)).Select(d => d.Id).ShouldBe([w9.Id]);
        (await PinOk(coi)).Select(d => d.Id).ShouldBe([w9.Id, coi.Id]);
        var afterFirst = await PinOk(standing, 0);
        afterFirst.Select(d => d.Id).ShouldBe([standing.Id, w9.Id, coi.Id]);
        afterFirst.Select(d => d.PowerUpPosition).ShouldBe([0, 1, 2]);

        var listed = await PowerUps(Business);
        listed.Select(d => d.Id).ShouldBe([standing.Id, w9.Id, coi.Id]);
        listed.Select(d => d.Title).ShouldBe(["Sample good standing", "Sample W-9", "Sample certificate of insurance"]);

        // The document list says which are power-ups and where.
        var documents = (await Documents(Business)).ToDictionary(d => d.Id);
        documents[standing.Id].PowerUpPosition.ShouldBe(0);
        documents[coi.Id].PowerUpPosition.ShouldBe(2);
        documents[other.Id].PowerUpPosition.ShouldBeNull();
    }

    [Fact]
    public async Task A_power_up_moves_and_pinning_it_again_with_no_position_leaves_it_be()
    {
        await ClearPowerUps(Business);
        var a = await Upload(Business, "Sample A");
        var b = await Upload(Business, "Sample B");
        var c = await Upload(Business, "Sample C");
        await PinOk(a);
        await PinOk(b);
        await PinOk(c);

        (await PinOk(c, 0)).Select(d => d.Id).ShouldBe([c.Id, a.Id, b.Id]);
        (await PinOk(c, 1)).Select(d => d.Id).ShouldBe([a.Id, c.Id, b.Id]);
        (await PinOk(a, 10)).Select(d => d.Id).ShouldBe([c.Id, b.Id, a.Id]);
        (await PinOk(b)).Select(d => d.Id).ShouldBe([c.Id, b.Id, a.Id]);
        (await PowerUps(Business)).Select(d => d.PowerUpPosition).ShouldBe([0, 1, 2]);
    }

    [Fact]
    public async Task Unpinning_closes_the_gap_and_unpinning_twice_changes_nothing()
    {
        await ClearPowerUps(Business);
        var a = await Upload(Business, "Sample unpin A");
        var b = await Upload(Business, "Sample unpin B");
        var c = await Upload(Business, "Sample unpin C");
        await PinOk(a);
        await PinOk(b);
        await PinOk(c);

        var unpinned = await Unpin(b.Id, Business);
        unpinned.StatusCode.ShouldBe(HttpStatusCode.OK);
        var left = (await unpinned.Content.ReadFromJsonAsync<List<VaultDocumentResponse>>(Ct))!;
        left.Select(d => d.Id).ShouldBe([a.Id, c.Id]);
        left.Select(d => d.PowerUpPosition).ShouldBe([0, 1]);

        (await Unpin(b.Id, Business)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await PowerUps(Business)).Select(d => d.Id).ShouldBe([a.Id, c.Id]);
        (await Documents(Business)).Single(d => d.Id == b.Id).PowerUpPosition.ShouldBeNull();
    }

    [Fact]
    public async Task A_deleted_document_leaves_the_power_ups()
    {
        await ClearPowerUps(Business);
        var a = await Upload(Business, "Sample kept");
        var b = await Upload(Business, "Sample deleted");
        await PinOk(a);
        await PinOk(b);

        (await _client.DeleteAsync($"/api/documents/vault/{b.Id}?entityId={Business}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        (await PowerUps(Business)).Select(d => d.Id).ShouldBe([a.Id]);
        (await Pin(b.Id, Business)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Power_ups_are_per_entity()
    {
        await ClearPowerUps(Business);
        await ClearPowerUps(Personal);
        var business = await Upload(Business, "Sample business W-9");
        var personal = await Upload(Personal, "Sample personal license", "License");
        await PinOk(business);
        await PinOk(personal);

        (await PowerUps(Business)).Select(d => d.Id).ShouldBe([business.Id]);
        (await PowerUps(Personal)).Select(d => d.Id).ShouldBe([personal.Id]);
        (await PinOk(personal, 0)).Select(d => d.Id).ShouldBe([personal.Id]);
        await ClearPowerUps(Personal);
    }

    [Fact]
    public async Task At_most_twelve_and_moving_one_still_works_when_full()
    {
        await ClearPowerUps(Personal);
        var pinned = new List<VaultDocumentResponse>();
        for (var i = 0; i < VaultPowerUps.Max; i++)
        {
            var d = await Upload(Personal, $"Sample full {i}", "Other");
            await PinOk(d);
            pinned.Add(d);
        }
        var extra = await Upload(Personal, "Sample one too many", "Other");

        var refused = await Pin(extra.Id, Personal);
        refused.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await refused.Content.ReadFromJsonAsync<ProblemDetails>(Ct))!.Title.ShouldBe("There are already 12 power-ups. Unpin one first.");
        (await PinOk(pinned[^1], 0))[0].Id.ShouldBe(pinned[^1].Id);

        (await Unpin(pinned[0].Id, Personal)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await PinOk(extra))[^1].Id.ShouldBe(extra.Id);
        await ClearPowerUps(Personal);
    }

    [Fact]
    public async Task A_negative_position_is_a_validation_problem()
    {
        var d = await Upload(Business, "Sample negative");

        var response = await Pin(d.Id, Business, -1);
        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await response.Content.ReadFromJsonAsync<ValidationProblemDetails>(Ct))!.Errors["position"].ShouldBe(["The position starts at 0."]);
        (await Documents(Business)).Single(x => x.Id == d.Id).PowerUpPosition.ShouldBeNull();
    }

    [Fact]
    public async Task Pinning_with_no_body_puts_it_last()
    {
        await ClearPowerUps(Business);
        var a = await Upload(Business, "Sample no body A");
        var b = await Upload(Business, "Sample no body B");
        await PinOk(a);

        var response = await _client.PutAsync($"/api/documents/vault/{b.Id}/power-up?entityId={Business}", null, Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        (await PowerUps(Business)).Select(x => x.Id).ShouldBe([a.Id, b.Id]);
    }

    [Fact]
    public async Task A_player_not_on_the_account_is_forbidden()
    {
        var d = await Upload(Business, "Sample forbidden");
        var stranger = Guid.NewGuid();

        (await _client.GetAsync($"/api/documents/vault/power-ups?entityId={stranger}", Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await Pin(d.Id, stranger)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await Unpin(d.Id, stranger)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await Documents(Business)).Single(x => x.Id == d.Id).PowerUpPosition.ShouldBeNull();
    }

    [Fact]
    public async Task Another_players_or_unknown_documents_are_not_found()
    {
        var d = await Upload(Business, "Sample other player");
        await PinOk(d);

        foreach (var (id, entity) in new[] { (Guid.NewGuid(), Business), (d.Id, Personal) })
        {
            (await Pin(id, entity)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
            (await Unpin(id, entity)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        }
        (await PowerUps(Business)).ShouldContain(x => x.Id == d.Id);
        (await PowerUps(Personal)).ShouldNotContain(x => x.Id == d.Id);
    }

    [Fact]
    public async Task Another_tenants_power_ups_are_not_listed()
    {
        await ClearPowerUps(Business);
        var mine = await Upload(Business, "Sample mine");
        await PinOk(mine);
        await using (var session = factory.Services.GetRequiredService<IVaultStore>().LightweightSession("another-tenant"))
        {
            session.Store(new VaultDocument
            {
                Id = Guid.CreateVersion7(),
                EntityId = Business,
                Type = VaultDocumentType.W9,
                Title = "Another tenant's W-9",
                CreatedAt = factory.Clock.GetUtcNow(),
                PowerUpPosition = 0,
                Versions = [new VaultFileVersion { Number = 1, FileKey = "nowhere", FileName = "w9.pdf", ContentType = VaultFiles.Pdf, KeyId = "k" }],
            });
            await session.SaveChangesAsync(Ct);
        }

        (await PowerUps(Business)).Select(d => d.Id).ShouldBe([mine.Id]);
        (await PinOk(mine, 0)).Select(d => d.Id).ShouldBe([mine.Id]);
    }

    [Fact]
    public async Task A_share_link_from_a_power_up_is_in_the_audit_log()
    {
        // The strip's "copy share link" is the link of #26: made the same way, logged the same way.
        var d = await Upload(Business, "Sample linked power-up");
        await PinOk(d);

        var created = await _client.PostAsJsonAsync($"/api/documents/vault/{d.Id}/links?entityId={Business}", new { }, Ct);
        created.StatusCode.ShouldBe(HttpStatusCode.Created);
        var audit = (await _client.GetFromJsonAsync<List<VaultAuditEntryResponse>>($"/api/documents/vault/{d.Id}/audit?entityId={Business}", Ct))!;
        audit.Select(e => e.Action).ShouldBe([VaultAuditAction.LinkCreated, VaultAuditAction.Uploaded]);
    }
}
