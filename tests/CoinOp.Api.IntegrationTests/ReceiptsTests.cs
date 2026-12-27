using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using CoinOp.Contracts.Documents;
using CoinOp.Documents;
using Marten;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Wolverine;
using Wolverine.Tracking;

namespace CoinOp.Api.IntegrationTests;

// Receipts (#17): upload a receipt photo or PDF per entity. Files go to IFileStore (in memory here). Made-up files only.
[Collection(ApiCollection.Name)]
public sealed class ReceiptsTests(ApiFactory factory)
{
    private static readonly Guid Business = Guid.Parse("0b9f6a52-3c1d-4b8e-9a51-0c0f1e7d2a01");
    private static readonly Guid Personal = Guid.Parse("0b9f6a52-3c1d-4b8e-9a51-0c0f1e7d2a02");
    private CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly HttpClient _client = factory.CreateClient();

    private Task<HttpResponseMessage> Upload(Guid entity, byte[]? bytes, string fileName = "receipt.jpg", string contentType = "image/jpeg")
    {
        // A form with no file still has a field, as a browser's would.
        var form = new MultipartFormDataContent { { new StringContent("receipt"), "kind" } };
        if (bytes is not null)
        {
            var file = new ByteArrayContent(bytes);
            file.Headers.ContentType = new MediaTypeHeaderValue(contentType);
            form.Add(file, "file", fileName);
        }
        return _client.PostAsync($"/api/documents/receipts?entityId={entity}", form, Ct);
    }

    private async Task<(ReceiptResponse Receipt, ITrackedSession Tracked)> UploadOk(Guid entity, byte[] bytes, string fileName, string contentType = "application/octet-stream")
    {
        ReceiptResponse receipt = null!;
        var tracked = await factory.Host.TrackActivity().Timeout(TimeSpan.FromSeconds(30)).ExecuteAndWaitAsync((IMessageContext _) => Run());
        return (receipt, tracked);

        async Task Run()
        {
            var response = await Upload(entity, bytes, fileName, contentType);
            response.StatusCode.ShouldBe(HttpStatusCode.Created, await response.Content.ReadAsStringAsync(Ct));
            receipt = (await response.Content.ReadFromJsonAsync<ReceiptResponse>(Ct))!;
            response.Headers.Location!.ToString().ShouldBe($"/api/documents/receipts/{receipt.Id}");
        }
    }

    private async Task<List<ReceiptResponse>> List(Guid entity)
    {
        var response = await _client.GetAsync($"/api/documents/receipts?entityId={entity}", Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        return (await response.Content.ReadFromJsonAsync<List<ReceiptResponse>>(Ct))!;
    }

    private static async Task<IDictionary<string, string[]>> Errors(HttpResponseMessage response, CancellationToken ct)
    {
        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        return (await response.Content.ReadFromJsonAsync<ValidationProblemDetails>(ct))!.Errors;
    }

    [Fact]
    public async Task Uploads_a_photo_into_the_file_store_and_records_a_new_receipt()
    {
        var bytes = ReceiptFilesTests.JpegBytes;
        var (receipt, tracked) = await UploadOk(Business, bytes, "Sample Cafe lunch.jpg", "image/jpeg");

        receipt.EntityId.ShouldBe(Business);
        receipt.FileName.ShouldBe("Sample Cafe lunch.jpg");
        receipt.ContentType.ShouldBe("image/jpeg");
        receipt.Length.ShouldBe(bytes.Length);
        receipt.Source.ShouldBe(ReceiptSource.Upload);
        receipt.Status.ShouldBe(ReceiptStatus.New);
        receipt.FileUrl.ShouldBe($"/api/documents/receipts/{receipt.Id}/file");

        // The document points at the stored file, under the tenant and entity.
        var store = factory.Services.GetRequiredService<IVaultStore>();
        await using var session = store.QuerySession("local");
        var saved = (await session.LoadAsync<Receipt>(receipt.Id, Ct)).ShouldNotBeNull();
        saved.FileKey.ShouldStartWith($"local/{Business}/");
        factory.Files.Read(saved.FileKey).ShouldBe(bytes);

        // ReceiptReceived is published for reading it later (#19).
        var received = tracked.FindSingleTrackedMessageOfType<ReceiptReceived>();
        received.ReceiptId.ShouldBe(receipt.Id);
        received.TenantId.ShouldBe("local");
        received.EntityId.ShouldBe(Business);
        received.FileKey.ShouldBe(saved.FileKey);
        received.FileName.ShouldBe("Sample Cafe lunch.jpg");
        received.ContentType.ShouldBe("image/jpeg");
        received.Length.ShouldBe(bytes.Length);
        received.Source.ShouldBe("Upload");
    }

    [Fact]
    public async Task Takes_the_type_from_the_content_not_the_name_or_the_browser()
    {
        // A phone sends HEIC as octet-stream; a PDF can arrive named .jpg.
        var (heic, _) = await UploadOk(Business, ReceiptFilesTests.Heic(), "IMG_0001.HEIC");
        heic.ContentType.ShouldBe("image/heic");

        var (pdf, _) = await UploadOk(Business, ReceiptFilesTests.PdfBytes, "scan.jpg", "image/jpeg");
        pdf.ContentType.ShouldBe("application/pdf");

        var (png, _) = await UploadOk(Personal, ReceiptFilesTests.PngBytes, "screenshot", "text/plain");
        png.ContentType.ShouldBe("image/png");
    }

    [Fact]
    public async Task Refuses_a_file_that_is_not_a_photo_or_pdf_even_with_a_photo_name()
    {
        var before = factory.Files.Keys.Count;

        var errors = await Errors(await Upload(Business, "<html><script>alert(1)</script></html>"u8.ToArray(), "receipt.jpg", "image/jpeg"), Ct);

        errors["file"].ShouldBe(["That file is not a JPEG, PNG, HEIC photo or a PDF."]);
        factory.Files.Keys.Count.ShouldBe(before);
    }

    [Fact]
    public async Task Refuses_a_missing_or_empty_file()
    {
        (await Errors(await Upload(Business, null), Ct))["file"].ShouldBe(["Choose a receipt photo or PDF."]);
        (await Errors(await Upload(Business, []), Ct))["file"].ShouldBe(["Choose a receipt photo or PDF."]);
    }

    [Fact]
    public async Task Refuses_a_file_over_15_mb()
    {
        var big = new byte[15 * 1024 * 1024 + 1];
        ReceiptFilesTests.PdfBytes.CopyTo(big, 0);

        (await Errors(await Upload(Business, big, "big.pdf", "application/pdf"), Ct))["file"].ShouldBe(["The file is too big (15 MB at most)."]);

        var limit = new byte[15 * 1024 * 1024];
        ReceiptFilesTests.PdfBytes.CopyTo(limit, 0);
        var (receipt, _) = await UploadOk(Business, limit, "limit.pdf");
        receipt.Length.ShouldBe(limit.Length);
    }

    [Fact]
    public async Task Refuses_an_entity_that_is_not_on_the_account()
    {
        var stranger = Guid.NewGuid();
        (await Upload(stranger, ReceiptFilesTests.JpegBytes)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await _client.GetAsync($"/api/documents/receipts?entityId={stranger}", Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Lists_receipts_per_entity_newest_first()
    {
        var (first, _) = await UploadOk(Personal, ReceiptFilesTests.JpegBytes, "first.jpg");
        var (second, _) = await UploadOk(Personal, ReceiptFilesTests.PngBytes, "second.png");
        var (business, _) = await UploadOk(Business, ReceiptFilesTests.PdfBytes, "business.pdf");

        var personal = await List(Personal);
        personal.Select(r => r.Id).ShouldContain(first.Id);
        personal.Select(r => r.Id).ShouldContain(second.Id);
        personal.ShouldNotContain(r => r.Id == business.Id);
        personal.ShouldAllBe(r => r.EntityId == Personal);
        personal.IndexOf(personal.Single(r => r.Id == second.Id)).ShouldBeLessThan(personal.IndexOf(personal.Single(r => r.Id == first.Id)));

        (await List(Business)).ShouldContain(r => r.Id == business.Id);
    }

    [Fact]
    public async Task Serves_the_file_inline_with_its_checked_type()
    {
        var (receipt, _) = await UploadOk(Business, ReceiptFilesTests.PdfBytes, "Sample Store.pdf");

        var response = await _client.GetAsync(receipt.FileUrl, Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        response.Content.Headers.ContentType!.MediaType.ShouldBe("application/pdf");
        response.Content.Headers.ContentDisposition!.DispositionType.ShouldBe("inline");
        response.Content.Headers.ContentDisposition.FileName!.Trim('"').ShouldBe("Sample Store.pdf");
        response.Headers.GetValues("X-Content-Type-Options").ShouldBe(["nosniff"]);
        (await response.Content.ReadAsByteArrayAsync(Ct)).ShouldBe(ReceiptFilesTests.PdfBytes);
    }

    [Fact]
    public async Task Receipts_of_other_players_or_other_tenants_are_not_found()
    {
        var store = factory.Services.GetRequiredService<IVaultStore>();
        var strangers = new List<Guid>();
        // One on this account but under a player that is not on it; one under this player but in another tenant.
        foreach (var (tenant, entity) in new[] { ("local", Guid.NewGuid()), ("another-tenant", Business) })
        {
            var stored = await factory.Files.SaveAsync(new(tenant), new(entity), "receipt.pdf", "application/pdf", new MemoryStream(ReceiptFilesTests.PdfBytes), Ct);
            var receipt = new Receipt { Id = Guid.NewGuid(), EntityId = entity, FileKey = stored.Key, FileName = "receipt.pdf", ContentType = "application/pdf" };
            await using var session = store.LightweightSession(tenant);
            session.Store(receipt);
            await session.SaveChangesAsync(Ct);
            strangers.Add(receipt.Id);
        }

        foreach (var id in strangers)
            (await _client.GetAsync($"/api/documents/receipts/{id}/file", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await List(Business)).ShouldNotContain(r => strangers.Contains(r.Id));
    }

    [Fact]
    public async Task A_receipt_whose_file_is_gone_is_not_found()
    {
        var (receipt, _) = await UploadOk(Business, ReceiptFilesTests.JpegBytes, "gone.jpg");
        var store = factory.Services.GetRequiredService<IVaultStore>();
        await using (var session = store.QuerySession("local"))
        {
            await factory.Files.DeleteAsync((await session.LoadAsync<Receipt>(receipt.Id, Ct))!.FileKey, Ct);
        }

        (await _client.GetAsync(receipt.FileUrl, Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task An_unknown_receipt_file_is_not_found()
    {
        (await _client.GetAsync($"/api/documents/receipts/{Guid.NewGuid()}/file", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }
}
