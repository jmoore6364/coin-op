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

// Inventory (#25): documents per entity with a type, a title and an expiry date, a version per upload, encrypted before they
// reach the file store (in memory here). Made-up files only.
[Collection(ApiCollection.Name)]
public sealed class InventoryTests(ApiFactory factory)
{
    private static readonly Guid Business = Guid.Parse("0b9f6a52-3c1d-4b8e-9a51-0c0f1e7d2a01");
    private static readonly Guid Personal = Guid.Parse("0b9f6a52-3c1d-4b8e-9a51-0c0f1e7d2a02");
    private CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly HttpClient _client = factory.CreateClient();

    /// <summary>A made-up certificate, with text that would show if it were stored as it is.</summary>
    private static byte[] Certificate(string marker = "SAMPLE CERTIFICATE OF INSURANCE") =>
        Encoding.ASCII.GetBytes($"%PDF-1.7\n% {marker} for Acme LLC, policy holder Sample Insurer\n%%EOF\n");

    private static MultipartFormDataContent Form(byte[]? bytes, string fileName, string? type, string? title, string? expiresOn)
    {
        // A form with no file still has a field, as a browser's would.
        var form = new MultipartFormDataContent();
        if (type is not null) form.Add(new StringContent(type), "type");
        if (title is not null) form.Add(new StringContent(title), "title");
        if (expiresOn is not null) form.Add(new StringContent(expiresOn), "expiresOn");
        if (bytes is not null)
        {
            var file = new ByteArrayContent(bytes);
            file.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            // filename* (RFC 5987) as browsers send odd names: quotes and accents included.
            file.Headers.ContentDisposition = new ContentDispositionHeaderValue("form-data") { Name = "\"file\"", FileNameStar = fileName };
            form.Add(file);
        }
        if (!form.Any()) form.Add(new StringContent("x"), "other");
        return form;
    }

    private Task<HttpResponseMessage> Upload(Guid entity, byte[]? bytes, string fileName = "coi.pdf", string? type = "CertificateOfInsurance",
        string? title = "Sample insurance certificate", string? expiresOn = "2027-06-30") =>
        _client.PostAsync($"/api/documents/vault?entityId={entity}", Form(bytes, fileName, type, title, expiresOn), Ct);

    private async Task<VaultDocumentResponse> UploadOk(Guid entity, byte[] bytes, string fileName = "coi.pdf", string? type = "CertificateOfInsurance",
        string? title = "Sample insurance certificate", string? expiresOn = "2027-06-30")
    {
        var response = await Upload(entity, bytes, fileName, type, title, expiresOn);
        response.StatusCode.ShouldBe(HttpStatusCode.Created, await response.Content.ReadAsStringAsync(Ct));
        var document = (await response.Content.ReadFromJsonAsync<VaultDocumentResponse>(Ct))!;
        response.Headers.Location!.ToString().ShouldBe($"/api/documents/vault/{document.Id}?entityId={entity}");
        return document;
    }

    private Task<HttpResponseMessage> UploadVersion(Guid id, Guid entity, byte[]? bytes, string fileName = "coi-2027.pdf", string? expiresOn = null) =>
        _client.PostAsync($"/api/documents/vault/{id}/versions?entityId={entity}", Form(bytes, fileName, null, null, expiresOn), Ct);

    private async Task<List<VaultDocumentResponse>> List(Guid entity)
    {
        var response = await _client.GetAsync($"/api/documents/vault?entityId={entity}", Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        return (await response.Content.ReadFromJsonAsync<List<VaultDocumentResponse>>(Ct))!;
    }

    private async Task<VaultDocument> Stored(Guid id)
    {
        await using var session = factory.Services.GetRequiredService<IVaultStore>().QuerySession("local");
        return (await session.LoadAsync<VaultDocument>(id, Ct)).ShouldNotBeNull();
    }

    private static async Task<IDictionary<string, string[]>> Errors(HttpResponseMessage response, CancellationToken ct)
    {
        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest, await response.Content.ReadAsStringAsync(ct));
        return (await response.Content.ReadFromJsonAsync<ValidationProblemDetails>(ct))!.Errors;
    }

    [Fact]
    public async Task Uploads_a_document_with_its_type_title_and_expiry()
    {
        var bytes = Certificate();
        var document = await UploadOk(Business, bytes, "Sample COI 2026.pdf");

        document.EntityId.ShouldBe(Business);
        document.Type.ShouldBe(VaultDocumentType.CertificateOfInsurance);
        document.Title.ShouldBe("Sample insurance certificate");
        document.ExpiresOn.ShouldBe(new DateOnly(2027, 6, 30));
        document.Version.ShouldBe(1);
        document.FileName.ShouldBe("Sample COI 2026.pdf");
        document.ContentType.ShouldBe("application/pdf");
        document.Length.ShouldBe(bytes.Length);
        document.FileUrl.ShouldBe($"/api/documents/vault/{document.Id}/file?entityId={Business}");
        document.Versions.ShouldHaveSingleItem().FileUrl.ShouldBe($"/api/documents/vault/{document.Id}/file?entityId={Business}&version=1");

        var get = await _client.GetFromJsonAsync<VaultDocumentResponse>($"/api/documents/vault/{document.Id}?entityId={Business}", Ct);
        get!.Title.ShouldBe(document.Title);

        (await List(Business)).ShouldContain(d => d.Id == document.Id);
        // Per entity: Personal's Inventory does not show the business's document.
        (await List(Personal)).ShouldNotContain(d => d.Id == document.Id);
    }

    [Fact]
    public async Task Stores_only_ciphertext_in_the_file_store()
    {
        var bytes = Certificate("PLAINTEXT MARKER 7f3a");
        var document = await UploadOk(Business, bytes, "Sample COI.pdf");

        var version = (await Stored(document.Id)).Versions.ShouldHaveSingleItem();
        var blob = factory.Files.Read(version.FileKey).ShouldNotBeNull();

        blob.ShouldNotBe(bytes);
        Encoding.Latin1.GetString(blob).ShouldNotContain("PLAINTEXT MARKER");
        Encoding.Latin1.GetString(blob).ShouldNotContain("%PDF");
        blob.AsSpan(0, 4).ToArray().ShouldBe("COV1"u8.ToArray());
        // Nonce and tag on top of the file itself.
        blob.Length.ShouldBe(bytes.Length + 4 + 12 + 16);
        factory.Files.ContentTypeOf(version.FileKey).ShouldBe("application/octet-stream");
        // The storage key says whose it is, never what it is.
        version.FileKey.ShouldStartWith($"local/{Business}/");
        version.FileKey.ShouldNotContain("COI");
        // The key it was written with is recorded, so keys can rotate.
        version.KeyId.ShouldBe(VaultKey.FromBase64(ApiFactory.VaultTestKey, "test").Id);
    }

    [Fact]
    public async Task Downloads_the_file_decrypted_with_its_type_as_an_attachment()
    {
        var bytes = Certificate();
        var document = await UploadOk(Business, bytes, "Sample \"COI\" \u00e9t\u00e9.pdf");

        var response = await _client.GetAsync(document.FileUrl, Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await response.Content.ReadAsByteArrayAsync(Ct)).ShouldBe(bytes);
        response.Content.Headers.ContentType!.MediaType.ShouldBe("application/pdf");
        var disposition = response.Content.Headers.ContentDisposition!;
        disposition.DispositionType.ShouldBe("attachment");
        disposition.FileNameStar.ShouldBe("Sample \"COI\" \u00e9t\u00e9.pdf");
        response.Headers.GetValues("X-Content-Type-Options").ShouldBe(["nosniff"]);
        response.Headers.CacheControl!.NoStore.ShouldBeTrue();
    }

    [Fact]
    public async Task A_new_file_becomes_the_current_version_and_older_ones_stay_downloadable()
    {
        var first = Certificate("first year");
        var second = ReceiptFilesTests.PngBytes;
        var document = await UploadOk(Business, first, "coi-2026.pdf", expiresOn: "2026-12-31");

        var response = await UploadVersion(document.Id, Business, second, "coi-2027.png", expiresOn: "2027-12-31");
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        var updated = (await response.Content.ReadFromJsonAsync<VaultDocumentResponse>(Ct))!;

        updated.Version.ShouldBe(2);
        updated.FileName.ShouldBe("coi-2027.png");
        updated.ContentType.ShouldBe("image/png");
        updated.ExpiresOn.ShouldBe(new DateOnly(2027, 12, 31));
        updated.Title.ShouldBe(document.Title);
        updated.Type.ShouldBe(document.Type);
        updated.Versions.Select(v => v.Version).ShouldBe([2, 1]);

        (await _client.GetByteArrayAsync(updated.FileUrl, Ct)).ShouldBe(second);
        (await _client.GetByteArrayAsync(updated.Versions[1].FileUrl, Ct)).ShouldBe(first);
        (await _client.GetAsync($"/api/documents/vault/{document.Id}/file?entityId={Business}&version=3", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);

        // Without a new expiry date the old one stays.
        var third = await UploadVersion(document.Id, Business, Certificate("third"), "coi-copy.pdf");
        (await third.Content.ReadFromJsonAsync<VaultDocumentResponse>(Ct))!.ExpiresOn.ShouldBe(new DateOnly(2027, 12, 31));

        // Each version is its own blob, under its own nonce.
        var stored = await Stored(document.Id);
        stored.Versions.Select(v => v.FileKey).Distinct().Count().ShouldBe(3);
    }

    [Fact]
    public async Task The_title_defaults_to_the_file_name_and_the_expiry_is_optional()
    {
        var document = await UploadOk(Personal, ReceiptFilesTests.JpegBytes, "Sample passport scan.jpg", type: "Passport", title: "  ", expiresOn: null);

        document.Title.ShouldBe("Sample passport scan");
        document.ExpiresOn.ShouldBeNull();
        document.ContentType.ShouldBe("image/jpeg");
    }

    [Fact]
    public async Task Takes_office_documents_by_their_content_and_name()
    {
        byte[] zip = [0x50, 0x4B, 0x03, 0x04, 0x14, 0x00, 0x06, 0x00, .. "[Content_Types].xml"u8];
        byte[] ole = [0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1, 0, 0, 0, 0, 0, 0, 0, 0];

        (await UploadOk(Business, zip, "Sample agreement.docx", type: "Agreement")).ContentType.ShouldBe(VaultFiles.Docx);
        (await UploadOk(Business, ole, "Sample license.xls", type: "License")).ContentType.ShouldBe(VaultFiles.Xls);

        (await Errors(await Upload(Business, zip, "archive.zip"), Ct))["file"]
            .ShouldBe(["That file is not a PDF, PNG or JPEG image, or a Word, Excel or PowerPoint document."]);
    }

    [Fact]
    public async Task Refuses_a_file_that_is_not_an_allowed_type_whatever_its_name()
    {
        var before = factory.Files.Keys.Count;

        var errors = await Errors(await Upload(Business, "<html><script>alert(1)</script></html>"u8.ToArray(), "coi.pdf"), Ct);

        errors["file"].ShouldBe(["That file is not a PDF, PNG or JPEG image, or a Word, Excel or PowerPoint document."]);
        factory.Files.Keys.Count.ShouldBe(before);
    }

    [Fact]
    public async Task Refuses_a_missing_empty_or_too_big_file()
    {
        (await Errors(await Upload(Business, null), Ct))["file"].ShouldBe(["Choose a file."]);
        (await Errors(await Upload(Business, []), Ct))["file"].ShouldBe(["Choose a file."]);

        var big = new byte[25 * 1024 * 1024 + 1];
        Certificate().CopyTo(big, 0);
        (await Errors(await Upload(Business, big), Ct))["file"].ShouldBe(["The file is too big (25 MB at most)."]);
    }

    [Fact]
    public async Task Refuses_a_missing_type_a_long_title_or_an_odd_expiry()
    {
        var errors = await Errors(await Upload(Business, Certificate(), type: null, title: new string('t', 121), expiresOn: "0202-01-01"), Ct);

        errors["type"].ShouldBe(["Choose a document type."]);
        errors["title"].ShouldBe(["Keep the title to 120 characters."]);
        errors["expiresOn"].ShouldBe(["That expiry date does not look right."]);

        (await Upload(Business, Certificate(), type: "NotAType")).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await Errors(await Upload(Business, Certificate(), type: "99"), Ct))["type"].ShouldBe(["Choose a document type."]);
    }

    [Fact]
    public async Task Every_route_needs_the_entity()
    {
        var document = await UploadOk(Business, Certificate());

        (await _client.GetAsync("/api/documents/vault", Ct)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await _client.PostAsync("/api/documents/vault", Form(Certificate(), "coi.pdf", "W9", null, null), Ct)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await _client.GetAsync($"/api/documents/vault/{document.Id}", Ct)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await _client.GetAsync($"/api/documents/vault/{document.Id}/file", Ct)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await _client.PostAsync($"/api/documents/vault/{document.Id}/versions", Form(Certificate(), "coi.pdf", null, null, null), Ct))
            .StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await _client.DeleteAsync($"/api/documents/vault/{document.Id}", Ct)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task A_player_not_on_the_account_is_forbidden_everywhere()
    {
        var document = await UploadOk(Business, Certificate());
        var stranger = Guid.NewGuid();

        (await _client.GetAsync($"/api/documents/vault?entityId={stranger}", Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await Upload(stranger, Certificate())).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await _client.GetAsync($"/api/documents/vault/{document.Id}?entityId={stranger}", Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await _client.GetAsync($"/api/documents/vault/{document.Id}/file?entityId={stranger}", Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await UploadVersion(document.Id, stranger, Certificate())).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await _client.DeleteAsync($"/api/documents/vault/{document.Id}?entityId={stranger}", Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Unknown_documents_and_other_players_documents_are_not_found()
    {
        var document = await UploadOk(Business, Certificate());

        foreach (var (id, entity) in new[] { (Guid.NewGuid(), Business), (document.Id, Personal) })
        {
            (await _client.GetAsync($"/api/documents/vault/{id}?entityId={entity}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
            (await _client.GetAsync($"/api/documents/vault/{id}/file?entityId={entity}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
            (await UploadVersion(id, entity, Certificate())).StatusCode.ShouldBe(HttpStatusCode.NotFound);
            (await _client.DeleteAsync($"/api/documents/vault/{id}?entityId={entity}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        }

        // Another tenant's copy of the document is not found either.
        await using (var session = factory.Services.GetRequiredService<IVaultStore>().LightweightSession("another-tenant"))
        {
            var copy = await Stored(document.Id);
            var theirs = new VaultDocument { Id = Guid.CreateVersion7(), EntityId = Business, Type = copy.Type, Title = "Theirs", Versions = copy.Versions };
            session.Store(theirs);
            await session.SaveChangesAsync(Ct);
            (await _client.GetAsync($"/api/documents/vault/{theirs.Id}?entityId={Business}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
            (await List(Business)).ShouldNotContain(d => d.Id == theirs.Id);
        }
    }

    [Fact]
    public async Task A_deleted_document_leaves_the_list_and_cannot_be_downloaded()
    {
        var document = await UploadOk(Business, Certificate());

        (await _client.DeleteAsync($"/api/documents/vault/{document.Id}?entityId={Business}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        (await List(Business)).ShouldNotContain(d => d.Id == document.Id);
        (await _client.GetAsync($"/api/documents/vault/{document.Id}?entityId={Business}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await _client.GetAsync(document.FileUrl, Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await UploadVersion(document.Id, Business, Certificate())).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await _client.DeleteAsync($"/api/documents/vault/{document.Id}?entityId={Business}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await Stored(document.Id)).DeletedAt.ShouldNotBeNull();
    }

    [Fact]
    public async Task A_file_changed_in_storage_or_gone_is_never_served()
    {
        var changed = await UploadOk(Business, Certificate());
        var key = (await Stored(changed.Id)).Versions[0].FileKey;
        var blob = factory.Files.Read(key)!.ToArray();
        blob[^1] ^= 0x01;
        factory.Files.Overwrite(key, blob);

        var response = await _client.GetAsync(changed.FileUrl, Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.InternalServerError);
        (await response.Content.ReadFromJsonAsync<ProblemDetails>(Ct))!.Title.ShouldBe("This file could not be decrypted: it was changed in storage or the key is wrong.");

        var gone = await UploadOk(Business, Certificate());
        await factory.Files.DeleteAsync((await Stored(gone.Id)).Versions[0].FileKey, Ct);
        (await _client.GetAsync(gone.FileUrl, Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task A_blob_moved_onto_another_document_does_not_open()
    {
        var mine = await UploadOk(Business, Certificate("mine"));
        var other = await UploadOk(Business, Certificate("other"));
        var mineKey = (await Stored(mine.Id)).Versions[0].FileKey;
        var otherKey = (await Stored(other.Id)).Versions[0].FileKey;
        factory.Files.Overwrite(otherKey, factory.Files.Read(mineKey)!);

        (await _client.GetAsync(other.FileUrl, Ct)).StatusCode.ShouldBe(HttpStatusCode.InternalServerError);
    }
}
