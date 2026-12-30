using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using CoinOp.Documents;
using CoinOp.Documents.Vault;
using Marten;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;

namespace CoinOp.Api.IntegrationTests;

// Inventory (#26): expiring share links and each document's audit log. Made-up files only; the clock is pinned where time matters.
[Collection(ApiCollection.Name)]
public sealed class VaultSharingTests(ApiFactory factory)
{
    private static readonly Guid Business = Guid.Parse("0b9f6a52-3c1d-4b8e-9a51-0c0f1e7d2a01");
    private static readonly Guid Personal = Guid.Parse("0b9f6a52-3c1d-4b8e-9a51-0c0f1e7d2a02");
    private CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly HttpClient _client = factory.CreateClient();

    private static byte[] Certificate(string marker) => Encoding.ASCII.GetBytes($"%PDF-1.7\n% SAMPLE W-9 {marker} for Acme LLC\n%%EOF\n");

    private static MultipartFormDataContent Form(byte[] bytes, string fileName, string? type)
    {
        var form = new MultipartFormDataContent();
        if (type is not null) form.Add(new StringContent(type), "type");
        var file = new ByteArrayContent(bytes);
        file.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        file.Headers.ContentDisposition = new ContentDispositionHeaderValue("form-data") { Name = "\"file\"", FileNameStar = fileName };
        form.Add(file);
        return form;
    }

    private async Task<VaultDocumentResponse> Upload(Guid entity, byte[] bytes, string fileName = "w9.pdf")
    {
        var response = await _client.PostAsync($"/api/documents/vault?entityId={entity}", Form(bytes, fileName, "W9"), Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.Created, await response.Content.ReadAsStringAsync(Ct));
        return (await response.Content.ReadFromJsonAsync<VaultDocumentResponse>(Ct))!;
    }

    private async Task UploadVersion(VaultDocumentResponse d, byte[] bytes)
    {
        var response = await _client.PostAsync($"/api/documents/vault/{d.Id}/versions?entityId={d.EntityId}", Form(bytes, "w9-v2.pdf", null), Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
    }

    private Task<HttpResponseMessage> CreateLink(Guid id, Guid entity, object? body = null) =>
        _client.PostAsJsonAsync($"/api/documents/vault/{id}/links?entityId={entity}", body ?? new { }, Ct);

    private async Task<VaultShareLinkCreatedResponse> CreateLinkOk(VaultDocumentResponse d, object? body = null)
    {
        var response = await CreateLink(d.Id, d.EntityId, body);
        response.StatusCode.ShouldBe(HttpStatusCode.Created, await response.Content.ReadAsStringAsync(Ct));
        return (await response.Content.ReadFromJsonAsync<VaultShareLinkCreatedResponse>(Ct))!;
    }

    private async Task<List<VaultShareLinkResponse>> Links(VaultDocumentResponse d)
    {
        var response = await _client.GetAsync($"/api/documents/vault/{d.Id}/links?entityId={d.EntityId}", Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        return (await response.Content.ReadFromJsonAsync<List<VaultShareLinkResponse>>(Ct))!;
    }

    private async Task<List<VaultAuditEntryResponse>> Audit(VaultDocumentResponse d)
    {
        var response = await _client.GetAsync($"/api/documents/vault/{d.Id}/audit?entityId={d.EntityId}", Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        return (await response.Content.ReadFromJsonAsync<List<VaultAuditEntryResponse>>(Ct))!;
    }

    private Task<HttpResponseMessage> Revoke(VaultDocumentResponse d, Guid linkId, Guid? entity = null) =>
        _client.DeleteAsync($"/api/documents/vault/{d.Id}/links/{linkId}?entityId={entity ?? d.EntityId}", Ct);

    /// <summary>Opens a link with no cookies or headers of the app: as someone the owner sent it to.</summary>
    private async Task<HttpResponseMessage> Open(string url)
    {
        using var stranger = factory.CreateClient();
        return await stranger.GetAsync(url, Ct);
    }

    [Fact]
    public async Task A_link_gives_the_current_file_until_it_expires_and_then_404()
    {
        var start = new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);
        using var _ = factory.Clock.Pin(start);
        var bytes = Certificate("link test");
        var document = await Upload(Business, bytes, "Sample W-9.pdf");

        var created = await CreateLinkOk(document, new { days = 2 });
        created.Url.ShouldStartWith("/api/documents/shared/");
        created.Link.State.ShouldBe(VaultShareLinkState.Active);
        created.Link.ExpiresAt.ShouldBe(start.AddDays(2));
        created.Link.Version.ShouldBeNull();
        created.Link.CreatedBy.ShouldBe("owner");

        var opened = await Open(created.Url);
        opened.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await opened.Content.ReadAsByteArrayAsync(Ct)).ShouldBe(bytes);
        opened.Content.Headers.ContentType!.MediaType.ShouldBe("application/pdf");
        opened.Content.Headers.ContentDisposition!.DispositionType.ShouldBe("attachment");
        opened.Content.Headers.ContentDisposition.FileNameStar.ShouldBe("Sample W-9.pdf");
        opened.Headers.GetValues("X-Content-Type-Options").ShouldBe(["nosniff"]);
        opened.Headers.CacheControl!.NoStore.ShouldBeTrue();
        opened.Headers.GetValues("Referrer-Policy").ShouldBe(["no-referrer"]);

        using (factory.Clock.Pin(start.AddDays(2).AddSeconds(-1)))
            (await Open(created.Url)).StatusCode.ShouldBe(HttpStatusCode.OK);

        using (factory.Clock.Pin(start.AddDays(2)))
        {
            var expired = await Open(created.Url);
            expired.StatusCode.ShouldBe(HttpStatusCode.NotFound);
            (await Links(document)).ShouldHaveSingleItem().State.ShouldBe(VaultShareLinkState.Expired);
        }
    }

    [Fact]
    public async Task Lasts_seven_days_by_default_and_thirty_at_most()
    {
        var start = new DateTimeOffset(2026, 12, 2, 9, 0, 0, TimeSpan.Zero);
        using var _ = factory.Clock.Pin(start);
        var document = await Upload(Business, Certificate("lifetime"));

        (await CreateLinkOk(document)).Link.ExpiresAt.ShouldBe(start.AddDays(7));
        (await CreateLinkOk(document, new { days = 30 })).Link.ExpiresAt.ShouldBe(start.AddDays(30));

        foreach (var days in new[] { 0, 31, -1 })
        {
            var response = await CreateLink(document.Id, Business, new { days });
            response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
            (await response.Content.ReadFromJsonAsync<ValidationProblemDetails>(Ct))!.Errors["days"].ShouldBe(["A link can last 1 to 30 days."]);
        }
        var badVersion = await CreateLink(document.Id, Business, new { version = 2 });
        (await badVersion.Content.ReadFromJsonAsync<ValidationProblemDetails>(Ct))!.Errors["version"].ShouldBe(["That is not a version of this document."]);
    }

    [Fact]
    public async Task A_pinned_link_keeps_its_version_and_a_current_one_follows_new_versions()
    {
        var first = Certificate("first");
        var second = Certificate("second");
        var document = await Upload(Business, first);
        var pinned = await CreateLinkOk(document, new { version = 1 });
        var current = await CreateLinkOk(document);

        await UploadVersion(document, second);

        (await (await Open(pinned.Url)).Content.ReadAsByteArrayAsync(Ct)).ShouldBe(first);
        (await (await Open(current.Url)).Content.ReadAsByteArrayAsync(Ct)).ShouldBe(second);
    }

    [Fact]
    public async Task A_revoked_link_is_404_and_looks_like_an_unknown_one()
    {
        var document = await Upload(Business, Certificate("revoke"));
        var created = await CreateLinkOk(document);
        (await Open(created.Url)).StatusCode.ShouldBe(HttpStatusCode.OK);

        (await Revoke(document, created.Link.Id)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        // Again: nothing changes, and no second entry in the log.
        (await Revoke(document, created.Link.Id)).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        var revoked = await Open(created.Url);
        var unknown = await Open($"/api/documents/shared/{VaultShareTokens.NewToken()}");
        revoked.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        unknown.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await revoked.Content.ReadAsStringAsync(Ct)).ShouldBe(await unknown.Content.ReadAsStringAsync(Ct));
        (await Open("/api/documents/shared/not%20a%20token")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await Open($"/api/documents/shared/{new string('a', 200)}")).StatusCode.ShouldBe(HttpStatusCode.NotFound);

        var link = (await Links(document)).ShouldHaveSingleItem();
        link.State.ShouldBe(VaultShareLinkState.Revoked);
        link.RevokedAt.ShouldNotBeNull();
        link.Opens.ShouldBe(1);
        (await Audit(document)).Count(e => e.Action == VaultAuditAction.LinkRevoked).ShouldBe(1);
    }

    [Fact]
    public async Task A_link_to_a_deleted_document_is_404()
    {
        var document = await Upload(Business, Certificate("deleted"));
        var created = await CreateLinkOk(document);

        (await _client.DeleteAsync($"/api/documents/vault/{document.Id}?entityId={Business}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        (await Open(created.Url)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task The_token_is_never_stored_only_its_hash()
    {
        var document = await Upload(Business, Certificate("hash"));
        var created = await CreateLinkOk(document);
        var token = created.Url["/api/documents/shared/".Length..];
        token.Length.ShouldBe(43);
        await Open(created.Url);

        await using var session = factory.Services.GetRequiredService<IVaultStore>().QuerySession("local");
        var json = (await session.Json.FindByIdAsync<VaultShareLink>(created.Link.Id, Ct)).ShouldNotBeNull();
        json.ShouldNotContain(token);
        json.ShouldContain(VaultShareTokens.Hash(token));
        var stored = (await session.LoadAsync<VaultShareLink>(created.Link.Id, Ct)).ShouldNotBeNull();
        stored.TokenHash.ShouldBe(VaultShareTokens.Hash(token));
        stored.TokenHash.ShouldNotBe(token);

        // Nor anywhere in the audit log.
        foreach (var entry in await session.Query<VaultAuditEntry>().Where(e => e.DocumentId == document.Id).ToListAsync(Ct))
            (await session.Json.FindByIdAsync<VaultAuditEntry>(entry.Id, Ct))!.ShouldNotContain(token);
    }

    [Fact]
    public async Task The_audit_log_records_each_upload_view_link_and_delete()
    {
        var start = new DateTimeOffset(2026, 12, 3, 9, 0, 0, TimeSpan.Zero);
        VaultDocumentResponse document;
        VaultShareLinkCreatedResponse created;
        using (factory.Clock.Pin(start))
        {
            document = await Upload(Business, Certificate("audit"));
            await UploadVersion(document, Certificate("audit v2"));
            (await _client.GetAsync($"/api/documents/vault/{document.Id}/file?entityId={Business}&version=1", Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
            created = await CreateLinkOk(document, new { version = 2, days = 3 });
        }
        using (factory.Clock.Pin(start.AddHours(5)))
            (await Open(created.Url)).StatusCode.ShouldBe(HttpStatusCode.OK);
        using (factory.Clock.Pin(start.AddHours(6)))
            (await Revoke(document, created.Link.Id)).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        var log = await Audit(document);
        log.Select(e => e.Action).ShouldBe(
            [VaultAuditAction.LinkOpened, VaultAuditAction.LinkRevoked, VaultAuditAction.LinkCreated, VaultAuditAction.Viewed,
             VaultAuditAction.NewVersion, VaultAuditAction.Uploaded],
            ignoreOrder: true);
        // Newest first.
        log[0].Action.ShouldBe(VaultAuditAction.LinkRevoked);
        log[0].At.ShouldBe(start.AddHours(6));
        log[1].Action.ShouldBe(VaultAuditAction.LinkOpened);
        log[1].At.ShouldBe(start.AddHours(5));

        log.Single(e => e.Action == VaultAuditAction.Uploaded).ShouldSatisfyAllConditions(
            e => e.Actor.ShouldBe("owner"), e => e.Version.ShouldBe(1), e => e.LinkId.ShouldBeNull());
        log.Single(e => e.Action == VaultAuditAction.NewVersion).Version.ShouldBe(2);
        log.Single(e => e.Action == VaultAuditAction.Viewed).ShouldSatisfyAllConditions(e => e.Actor.ShouldBe("owner"), e => e.Version.ShouldBe(1));
        log.Single(e => e.Action == VaultAuditAction.LinkCreated).ShouldSatisfyAllConditions(
            e => e.LinkId.ShouldBe(created.Link.Id), e => e.Version.ShouldBe(2));
        // A download through a link: when and through which link, nothing about who opened it.
        log.Single(e => e.Action == VaultAuditAction.LinkOpened).ShouldSatisfyAllConditions(
            e => e.Actor.ShouldBe(DocumentsModule.LinkActor), e => e.LinkId.ShouldBe(created.Link.Id), e => e.Version.ShouldBe(2));
        log.Single(e => e.Action == VaultAuditAction.LinkRevoked).LinkId.ShouldBe(created.Link.Id);

        var link = (await Links(document)).ShouldHaveSingleItem();
        link.Opens.ShouldBe(1);
        link.LastOpenedAt.ShouldBe(start.AddHours(5));

        // Deleting is recorded too, though the deleted document's log is no longer served.
        (await _client.DeleteAsync($"/api/documents/vault/{document.Id}?entityId={Business}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        await using var session = factory.Services.GetRequiredService<IVaultStore>().QuerySession("local");
        var stored = await session.Query<VaultAuditEntry>().Where(e => e.DocumentId == document.Id).ToListAsync(Ct);
        stored.Count.ShouldBe(7);
        stored.ShouldContain(e => e.Action == VaultAuditAction.Deleted && e.Actor == "owner");
        stored.ShouldAllBe(e => e.TenantId == "local" && e.EntityId == Business);
    }

    [Fact]
    public async Task A_link_failing_to_open_is_not_logged_as_opened()
    {
        var document = await Upload(Business, Certificate("not opened"));
        var created = await CreateLinkOk(document);
        await Revoke(document, created.Link.Id);

        await Open(created.Url);

        (await Audit(document)).ShouldNotContain(e => e.Action == VaultAuditAction.LinkOpened);
    }

    [Fact]
    public async Task A_player_not_on_the_account_is_forbidden()
    {
        var document = await Upload(Business, Certificate("forbidden"));
        var created = await CreateLinkOk(document);
        var stranger = Guid.NewGuid();

        (await CreateLink(document.Id, stranger)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await _client.GetAsync($"/api/documents/vault/{document.Id}/links?entityId={stranger}", Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await Revoke(document, created.Link.Id, stranger)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await _client.GetAsync($"/api/documents/vault/{document.Id}/audit?entityId={stranger}", Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Another_players_or_unknown_documents_and_links_are_not_found()
    {
        var document = await Upload(Business, Certificate("other player"));
        var created = await CreateLinkOk(document);
        var other = await Upload(Business, Certificate("other document"));

        foreach (var (id, entity) in new[] { (Guid.NewGuid(), Business), (document.Id, Personal) })
        {
            (await CreateLink(id, entity)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
            (await _client.GetAsync($"/api/documents/vault/{id}/links?entityId={entity}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
            (await _client.DeleteAsync($"/api/documents/vault/{id}/links/{created.Link.Id}?entityId={entity}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
            (await _client.GetAsync($"/api/documents/vault/{id}/audit?entityId={entity}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        }
        // A link is revoked only through its own document, and an unknown link is not found.
        (await Revoke(other, created.Link.Id)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await Revoke(document, Guid.NewGuid())).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await Open(created.Url)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await Links(other)).ShouldBeEmpty();
    }

    [Fact]
    public async Task Another_tenants_link_opens_only_its_own_tenants_document()
    {
        // A link stored for another tenant pointing at this tenant's document id: the document is looked up in the link's
        // tenant, where it does not exist.
        var document = await Upload(Business, Certificate("tenant"));
        var token = VaultShareTokens.NewToken();
        await using (var session = factory.Services.GetRequiredService<IVaultStore>().LightweightSession("another-tenant"))
        {
            session.Insert(new VaultShareLink
            {
                Id = Guid.CreateVersion7(),
                DocumentId = document.Id,
                EntityId = Business,
                TokenHash = VaultShareTokens.Hash(token),
                CreatedAt = factory.Clock.GetUtcNow(),
                CreatedBy = "someone",
                ExpiresAt = factory.Clock.GetUtcNow().AddDays(1),
            });
            await session.SaveChangesAsync(Ct);
        }

        (await Open($"/api/documents/shared/{token}")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }
}
