using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using CoinOp.Documents;
using CoinOp.Documents.Vault;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;

namespace CoinOp.Api.IntegrationTests;

// Inventory (#30): personal ID documents. Only the encrypted file, type, title, holder label and expiry date are kept: there is
// no field for the ID number anywhere. They can't be power-ups or go in vendor packets, and a share link needs an explicit yes
// and lasts 24 hours. Made-up files only; every number here is invented.
[Collection(ApiCollection.Name)]
public sealed partial class VaultIdDocumentsTests(ApiFactory factory)
{
    private static readonly Guid Business = Guid.Parse("0b9f6a52-3c1d-4b8e-9a51-0c0f1e7d2a01");
    private static readonly Guid Personal = Guid.Parse("0b9f6a52-3c1d-4b8e-9a51-0c0f1e7d2a02");
    private CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly HttpClient _client = factory.CreateClient();

    private static byte[] Sample(string marker) => Encoding.ASCII.GetBytes($"%PDF-1.7\n% SAMPLE {marker}\n%%EOF\n");

    private Task<HttpResponseMessage> Post(Guid entity, string type, string? title, string? holder = null, string fileName = "scan.pdf",
        string? expiresOn = null)
    {
        var form = new MultipartFormDataContent { { new StringContent(type), "type" } };
        if (title is not null) form.Add(new StringContent(title), "title");
        if (holder is not null) form.Add(new StringContent(holder), "holderLabel");
        if (expiresOn is not null) form.Add(new StringContent(expiresOn), "expiresOn");
        var file = new ByteArrayContent(Sample(type));
        file.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        file.Headers.ContentDisposition = new ContentDispositionHeaderValue("form-data") { Name = "\"file\"", FileNameStar = fileName };
        form.Add(file);
        return _client.PostAsync($"/api/documents/vault?entityId={entity}", form, Ct);
    }

    private async Task<VaultDocumentResponse> Upload(Guid entity, string type, string? title, string? holder = null, string fileName = "scan.pdf",
        string? expiresOn = null)
    {
        var response = await Post(entity, type, title, holder, fileName, expiresOn);
        response.StatusCode.ShouldBe(HttpStatusCode.Created, await response.Content.ReadAsStringAsync(Ct));
        return (await response.Content.ReadFromJsonAsync<VaultDocumentResponse>(Ct))!;
    }

    private async Task<ValidationProblemDetails> Invalid(HttpResponseMessage response)
    {
        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest, await response.Content.ReadAsStringAsync(Ct));
        return (await response.Content.ReadFromJsonAsync<ValidationProblemDetails>(Ct))!;
    }

    private Task<HttpResponseMessage> CreateLink(Guid id, Guid entity, object body) =>
        _client.PostAsJsonAsync($"/api/documents/vault/{id}/links?entityId={entity}", body, Ct);

    [Fact]
    public async Task An_id_document_keeps_its_file_title_holder_and_expiry_and_nothing_else()
    {
        var passport = await Upload(Personal, "Passport", "Owner's passport", "Owner", expiresOn: "2031-05-31");

        passport.Type.ShouldBe(VaultDocumentType.Passport);
        passport.IsIdDocument.ShouldBeTrue();
        passport.Title.ShouldBe("Owner's passport");
        passport.HolderLabel.ShouldBe("Owner");
        passport.ExpiresOn.ShouldBe(new DateOnly(2031, 5, 31));

        // The raw JSON has no field for a number of any kind.
        var raw = JsonNode.Parse(await _client.GetStringAsync($"/api/documents/vault/{passport.Id}?entityId={Personal}", Ct))!.AsObject();
        raw.Select(p => p.Key).ShouldNotContain(k => NumberLike().IsMatch(k));
        raw["holderLabel"]!.GetValue<string>().ShouldBe("Owner");

        // Any entity may hold one, and the other types still work as before.
        var license = await Upload(Business, "DriversLicense", "Driver's license", null);
        license.IsIdDocument.ShouldBeTrue();
        license.HolderLabel.ShouldBeNull();
        (await Upload(Business, "W9", "Sample W-9")).IsIdDocument.ShouldBeFalse();
    }

    [Theory]
    [InlineData("Passport 123456789")]
    [InlineData("License D1234567")]
    [InlineData("State ID 123-45-6789")]
    public async Task A_title_that_looks_like_it_holds_the_number_is_refused(string title)
    {
        var problem = await Invalid(await Post(Personal, "StateId", title));
        problem.Errors["title"].ShouldBe([VaultIdDocuments.NumberInTitle]);
    }

    [Fact]
    public async Task The_holder_must_not_hold_the_number_and_is_only_for_id_documents()
    {
        (await Invalid(await Post(Personal, "Passport", "Passport", "Owner 987654321"))).Errors["holderLabel"].ShouldBe([VaultIdDocuments.NumberInHolder]);
        (await Invalid(await Post(Business, "W9", "Sample W-9", "Owner"))).Errors["holderLabel"].ShouldHaveSingleItem();
        // A certificate's title may keep its policy number: the rule is for ID documents.
        (await Upload(Business, "CertificateOfInsurance", "Sample policy 1234567")).Title.ShouldBe("Sample policy 1234567");
    }

    [Fact]
    public async Task Without_a_title_an_id_document_is_named_by_its_type_and_a_file_name_with_the_number_is_not_kept()
    {
        var passport = await Upload(Personal, "Passport", null, fileName: "passport 123456789.pdf");
        passport.Title.ShouldBe("Passport");
        passport.FileName.ShouldBe("passport.pdf");
        passport.Versions.ShouldHaveSingleItem().FileName.ShouldBe("passport.pdf");

        var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(Sample("renewed"));
        file.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        file.Headers.ContentDisposition = new ContentDispositionHeaderValue("form-data") { Name = "\"file\"", FileNameStar = "renewed X12345678.pdf" };
        form.Add(file);
        var renewed = await _client.PostAsync($"/api/documents/vault/{passport.Id}/versions?entityId={Personal}", form, Ct);
        renewed.StatusCode.ShouldBe(HttpStatusCode.OK, await renewed.Content.ReadAsStringAsync(Ct));
        (await renewed.Content.ReadFromJsonAsync<VaultDocumentResponse>(Ct))!.FileName.ShouldBe("passport.pdf");

        var download = await _client.GetAsync(passport.FileUrl, Ct);
        download.StatusCode.ShouldBe(HttpStatusCode.OK);
        download.Content.Headers.ContentDisposition!.FileNameStar.ShouldBe("passport.pdf");

        (await Upload(Personal, "GovernmentId", "  ", fileName: "ID 987654321.pdf")).Title.ShouldBe("Government ID");
        // A file name without a number still gives the title, as for any document.
        (await Upload(Personal, "StateId", null, fileName: "Sample state ID scan.pdf")).Title.ShouldBe("Sample state ID scan");
    }

    [Fact]
    public async Task An_id_document_cannot_be_a_power_up()
    {
        var license = await Upload(Personal, "DriversLicense", "Driver's license");

        var pinned = await _client.PutAsJsonAsync($"/api/documents/vault/{license.Id}/power-up?entityId={Personal}", new { position = 0 }, Ct);
        pinned.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await pinned.Content.ReadFromJsonAsync<ProblemDetails>(Ct))!.Title.ShouldBe("ID documents can't be power-ups.");

        // One pinned before this rule (stored straight in the database) is not shown, and unpinning it still works.
        var older = await Upload(Personal, "Passport", "Older passport");
        await using (var session = factory.Services.GetRequiredService<IVaultStore>().LightweightSession("local"))
        {
            var stored = (await session.LoadAsync<VaultDocument>(older.Id, Ct))!;
            stored.PowerUpPosition = 0;
            session.Store(stored);
            await session.SaveChangesAsync(Ct);
        }
        var strip = (await _client.GetFromJsonAsync<List<VaultDocumentResponse>>($"/api/documents/vault/power-ups?entityId={Personal}", Ct))!;
        strip.ShouldNotContain(d => d.Id == older.Id || d.Id == license.Id);
        (await _client.DeleteAsync($"/api/documents/vault/{older.Id}/power-up?entityId={Personal}", Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task An_id_document_cannot_go_in_a_vendor_packet()
    {
        var w9 = await Upload(Personal, "W9", "Sample W-9 (personal)");
        var passport = await Upload(Personal, "Passport", "Passport");

        var created = await _client.PostAsJsonAsync($"/api/documents/packets?entityId={Personal}",
            new { name = "Sample packet", recipientLabel = "Sample Client", documentIds = new[] { w9.Id, passport.Id } }, Ct);
        (await Invalid(created)).Errors["documentIds"].ShouldBe(["Document 2 is an ID document. ID documents can't go in a vendor packet."]);

        // A packet saved before this rule (stored straight in the database) leaves the ID document out, with a warning.
        var packetId = Guid.CreateVersion7();
        await using (var session = factory.Services.GetRequiredService<IVaultStore>().LightweightSession("local"))
        {
            session.Store(new VaultPacket
            {
                Id = packetId,
                EntityId = Personal,
                Name = "Older packet",
                DocumentIds = [w9.Id, passport.Id],
                CreatedAt = factory.Clock.GetUtcNow(),
                UpdatedAt = factory.Clock.GetUtcNow(),
            });
            await session.SaveChangesAsync(Ct);
        }
        var check = (await _client.GetFromJsonAsync<VaultPacketCheckResponse>($"/api/documents/packets/{packetId}/check?entityId={Personal}", Ct))!;
        check.Items.Select(i => i.Status).ShouldBe([VaultPacketItemStatus.Ready, VaultPacketItemStatus.IdDocument]);
        check.Warnings.ShouldBe(["Passport (document 2) is an ID document. ID documents never go in a packet, so it is left out."]);

        var zip = await _client.PostAsync($"/api/documents/packets/{packetId}/zip?entityId={Personal}", null, Ct);
        zip.StatusCode.ShouldBe(HttpStatusCode.OK);
        using var archive = new System.IO.Compression.ZipArchive(await zip.Content.ReadAsStreamAsync(Ct));
        archive.Entries.Select(e => e.Name).ShouldBe(["01 - Sample W-9 (personal).pdf"]);
    }

    [Fact]
    public async Task Sharing_an_id_document_needs_a_yes_and_lasts_24_hours()
    {
        var start = new DateTimeOffset(2026, 12, 10, 9, 0, 0, TimeSpan.Zero);
        using var _ = factory.Clock.Pin(start);
        var passport = await Upload(Personal, "Passport", "Passport");

        foreach (var body in new object[] { new { }, new { days = 1 }, new { shareIdDocument = false } })
        {
            var refused = await CreateLink(passport.Id, Personal, body);
            refused.StatusCode.ShouldBe(HttpStatusCode.Conflict);
            (await refused.Content.ReadFromJsonAsync<ProblemDetails>(Ct))!.Title!.ShouldContain("ID document");
        }
        (await Invalid(await CreateLink(passport.Id, Personal, new { shareIdDocument = true, days = 2 }))).Errors["days"]
            .ShouldBe(["A link to an ID document lasts 24 hours (1 day) at most."]);

        var created = await CreateLink(passport.Id, Personal, new { shareIdDocument = true });
        created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync(Ct));
        var link = (await created.Content.ReadFromJsonAsync<VaultShareLinkCreatedResponse>(Ct))!;
        link.Link.ExpiresAt.ShouldBe(start.AddHours(24));

        // Nothing went out without the yes: one link, one LinkCreated.
        var audit = (await _client.GetFromJsonAsync<List<VaultAuditEntryResponse>>($"/api/documents/vault/{passport.Id}/audit?entityId={Personal}", Ct))!;
        audit.Count(e => e.Action == VaultAuditAction.LinkCreated).ShouldBe(1);

        // Other documents are unchanged: no yes needed, 7 days by default; the flag changes nothing for them.
        var w9 = await Upload(Personal, "W9", "Sample W-9 (link)");
        var plain = await CreateLink(w9.Id, Personal, new { shareIdDocument = true });
        plain.StatusCode.ShouldBe(HttpStatusCode.Created);
        (await plain.Content.ReadFromJsonAsync<VaultShareLinkCreatedResponse>(Ct))!.Link.ExpiresAt.ShouldBe(start.AddDays(7));

        (await _client.GetAsync(link.Url, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        using (factory.Clock.Pin(start.AddHours(24).AddSeconds(-1)))
            (await _client.GetAsync(link.Url, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        using (factory.Clock.Pin(start.AddHours(24)))
            (await _client.GetAsync(link.Url, Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Another_players_or_unknown_id_documents_are_forbidden_or_not_found()
    {
        var passport = await Upload(Personal, "Passport", "Passport");
        var stranger = Guid.NewGuid();

        (await Post(stranger, "Passport", "Passport")).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await CreateLink(passport.Id, stranger, new { shareIdDocument = true })).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await _client.PutAsJsonAsync($"/api/documents/vault/{passport.Id}/power-up?entityId={stranger}", new { }, Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);

        foreach (var (id, entity) in new[] { (Guid.NewGuid(), Personal), (passport.Id, Business) })
        {
            (await CreateLink(id, entity, new { shareIdDocument = true })).StatusCode.ShouldBe(HttpStatusCode.NotFound);
            (await _client.PutAsJsonAsync($"/api/documents/vault/{id}/power-up?entityId={entity}", new { }, Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
            (await _client.GetAsync($"/api/documents/vault/{id}?entityId={entity}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        }
    }

    [Fact]
    public void The_api_schema_has_no_field_for_an_id_number()
    {
        // The committed OpenAPI snapshot (what the Angular client is generated from): no Inventory schema, upload form or share
        // request has a property that could hold an ID number.
        var api = JsonNode.Parse(File.ReadAllText(Path.Combine(RepoRoot(), "web", "coinop-app", "openapi", "coinop.json")))!;
        var schemas = api["components"]!["schemas"]!.AsObject();

        var vaultSchemas = schemas.Where(s => s.Key.Contains("Vault")).ToList();
        vaultSchemas.Select(s => s.Key).ShouldContain("VaultDocumentResponse");
        vaultSchemas.Select(s => s.Key).ShouldContain("CreateVaultShareLinkRequest");
        var names = vaultSchemas.SelectMany(s => PropertyNames(s.Value)).ToList();

        var upload = api["paths"]!["/api/documents/vault"]!["post"]!["requestBody"]!["content"]!["multipart/form-data"]!["schema"]!;
        var uploadNames = PropertyNames(upload).ToList();
        uploadNames.ShouldBe(["file", "type", "title", "expiresOn", "holderLabel"], ignoreOrder: true);
        names.AddRange(uploadNames);

        names.ShouldContain("holderLabel");
        names.ShouldContain("shareIdDocument");
        names.ShouldNotContain(n => NumberLike().IsMatch(n), "An Inventory schema has a field that could hold an ID number.");

        // The ID types are there, and no type is a number.
        var types = schemas["VaultDocumentType"]!["enum"]!.AsArray().Select(t => t!.GetValue<string>()).ToList();
        types.ShouldContain("Passport");
        types.ShouldContain("DriversLicense");
        types.ShouldContain("StateId");
        types.ShouldContain("GovernmentId");
    }

    /// <summary>Every property name in the schema, nested ones and those of allOf/oneOf/anyOf parts included.</summary>
    private static IEnumerable<string> PropertyNames(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject obj:
                if (obj["properties"] is JsonObject props)
                    foreach (var p in props)
                    {
                        yield return p.Key;
                        foreach (var inner in PropertyNames(p.Value)) yield return inner;
                    }
                foreach (var key in new[] { "allOf", "oneOf", "anyOf", "items" })
                    foreach (var inner in PropertyNames(obj[key])) yield return inner;
                break;
            case JsonArray arr:
                foreach (var item in arr)
                    foreach (var inner in PropertyNames(item)) yield return inner;
                break;
        }
    }

    [GeneratedRegex("(?i)number|^(ssn|ein|tin|idNo|passportNo|licenseNo|documentNo)$")]
    private static partial Regex NumberLike();

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "CoinOp.slnx"))) dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("Could not find CoinOp.slnx above the test output folder.");
    }
}
