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

// Receipts: reading in the intake worker (#19). The worker is not running here: tests play its part by fetching
// through the read link and sending ReceiptRead back. Never calls the Claude API. Made-up figures only.
[Collection(ApiCollection.Name)]
public sealed class ReceiptReadingTests(ApiFactory factory)
{
    private static readonly Guid Business = Guid.Parse("0b9f6a52-3c1d-4b8e-9a51-0c0f1e7d2a01");
    private CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly HttpClient _client = factory.CreateClient();

    private async Task<(ReceiptResponse Receipt, ReceiptReceived Received)> Upload(byte[] bytes, string name)
    {
        ReceiptResponse receipt = null!;
        var tracked = await factory.Host.TrackActivity().Timeout(TimeSpan.FromSeconds(30)).ExecuteAndWaitAsync((IMessageContext _) => Run());
        return (receipt, tracked.FindSingleTrackedMessageOfType<ReceiptReceived>());

        async Task Run()
        {
            var form = new MultipartFormDataContent();
            var file = new ByteArrayContent(bytes);
            file.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            form.Add(file, "file", name);
            var response = await _client.PostAsync($"/api/documents/receipts?entityId={Business}", form, Ct);
            response.StatusCode.ShouldBe(HttpStatusCode.Created);
            receipt = (await response.Content.ReadFromJsonAsync<ReceiptResponse>(Ct))!;
        }
    }

    private Task Read(ReceiptReceived received, string outcome, string? merchant, DateOnly? date, long? total, string? note = null, double confidence = 0.9) =>
        factory.Host.InvokeMessageAndWaitAsync(new ReceiptRead(received.ReceiptId, received.TenantId, received.EntityId, outcome,
            merchant, date, total, total is null ? null : "USD", confidence, note, DateTimeOffset.UtcNow));

    private async Task<ReceiptResponse> Get(Guid id)
    {
        var list = await _client.GetFromJsonAsync<List<ReceiptResponse>>($"/api/documents/receipts?entityId={Business}", Ct);
        return list!.Single(r => r.Id == id);
    }

    private Task<HttpResponseMessage> Confirm(Guid id, object body) =>
        _client.PostAsJsonAsync($"/api/documents/receipts/{id}/confirm", body, Ct);

    [Fact]
    public async Task The_read_link_serves_that_one_file_without_signing_in()
    {
        var (receipt, received) = await Upload(ReceiptFilesTests.PngBytes, "Sample Cafe.png");

        received.ReadLink.ShouldStartWith($"/api/documents/receipts/{receipt.Id}/read-file?token=");
        var response = await _client.GetAsync(received.ReadLink, Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        response.Content.Headers.ContentType!.MediaType.ShouldBe("image/png");
        response.Headers.GetValues("X-Content-Type-Options").ShouldBe(["nosniff"]);
        (await response.Content.ReadAsByteArrayAsync(Ct)).ShouldBe(ReceiptFilesTests.PngBytes);
    }

    [Fact]
    public async Task A_changed_borrowed_or_expired_link_is_refused()
    {
        var (receipt, received) = await Upload(ReceiptFilesTests.PdfBytes, "Sample Store.pdf");
        var (other, _) = await Upload(ReceiptFilesTests.JpegBytes, "other.jpg");

        (await _client.GetAsync(received.ReadLink + "x", Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await _client.GetAsync($"/api/documents/receipts/{receipt.Id}/read-file", Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        // A link is for one receipt only.
        var token = received.ReadLink[(received.ReadLink.IndexOf("?token=", StringComparison.Ordinal) + 7)..];
        (await _client.GetAsync($"/api/documents/receipts/{other.Id}/read-file?token={token}", Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);

        var links = factory.Services.GetRequiredService<ReceiptReadLinks>();
        // Already run out when made: no waiting on the real clock.
        var expired = links.Create("local", receipt.Id, TimeSpan.FromMinutes(-1));
        (await _client.GetAsync(expired, Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task A_read_receipt_waits_for_review_with_the_suggested_figures_masked()
    {
        var (receipt, received) = await Upload(ReceiptFilesTests.JpegBytes, "lunch.jpg");

        // Even if the worker let a number through, it is masked before it is stored.
        await Read(received, ReceiptRead.Read, "Sample Cafe 4111111111111111", new DateOnly(2026, 12, 20), 1250, "Two totals; took the larger");

        var read = await Get(receipt.Id);
        read.Status.ShouldBe(ReceiptStatus.NeedsReview);
        read.Merchant.ShouldBe("Sample Cafe ••••••••••••1111");
        read.PurchaseDate.ShouldBe(new DateOnly(2026, 12, 20));
        read.TotalCents.ShouldBe(1250);
        read.Currency.ShouldBe("USD");
        read.Confidence.ShouldBe(0.9);
        read.ReadNote.ShouldBe("Two totals; took the larger");
        read.ReadAt.ShouldNotBeNull();
        read.ConfirmedAt.ShouldBeNull();
    }

    [Fact]
    public async Task Nothing_readable_needs_manual_entry_and_can_be_read_again()
    {
        var (receipt, received) = await Upload(ReceiptFilesTests.Heic(), "IMG_0002.HEIC");
        await Read(received, ReceiptRead.NeedsManualEntry, null, null, null, "HEIC photos cannot be read automatically yet.", 0);

        var manual = await Get(receipt.Id);
        manual.Status.ShouldBe(ReceiptStatus.NeedsManualEntry);
        manual.ReadNote.ShouldBe("HEIC photos cannot be read automatically yet.");
        manual.Confidence.ShouldBeNull();

        HttpResponseMessage response = null!;
        var tracked = await factory.Host.TrackActivity().Timeout(TimeSpan.FromSeconds(30)).ExecuteAndWaitAsync((IMessageContext _) => Send());
        response.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        (await response.Content.ReadFromJsonAsync<ReceiptResponse>(Ct))!.Status.ShouldBe(ReceiptStatus.New);

        // Sent to the worker again with a fresh link that works.
        var again = tracked.FindSingleTrackedMessageOfType<ReceiptReceived>();
        again.ReceiptId.ShouldBe(receipt.Id);
        again.ReadLink.ShouldNotBe(received.ReadLink);
        (await _client.GetAsync(again.ReadLink, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await Get(receipt.Id)).ReadNote.ShouldBeNull();

        async Task Send() => response = await _client.PostAsync($"/api/documents/receipts/{receipt.Id}/read-again", null, Ct);
    }

    [Fact]
    public async Task The_owner_confirms_or_corrects_the_figures()
    {
        var (receipt, received) = await Upload(ReceiptFilesTests.PdfBytes, "invoice.pdf");
        await Read(received, ReceiptRead.Read, "Sample Supply", new DateOnly(2026, 12, 18), 4999);

        var response = await Confirm(receipt.Id, new { merchant = "  Sample Supply Co  ", date = "2026-12-19", totalCents = 5099, currency = "usd" });

        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        var confirmed = (await response.Content.ReadFromJsonAsync<ReceiptResponse>(Ct))!;
        confirmed.Status.ShouldBe(ReceiptStatus.Confirmed);
        confirmed.Merchant.ShouldBe("Sample Supply Co");
        confirmed.PurchaseDate.ShouldBe(new DateOnly(2026, 12, 19));
        confirmed.TotalCents.ShouldBe(5099);
        confirmed.Currency.ShouldBe("USD");
        confirmed.ConfirmedAt.ShouldNotBeNull();
        (await Get(receipt.Id)).Status.ShouldBe(ReceiptStatus.Confirmed);

        // A late reading never overwrites what the owner confirmed, and a confirmed receipt is not read again.
        await Read(received, ReceiptRead.Read, "Something else", new DateOnly(2026, 12, 1), 1);
        (await Get(receipt.Id)).TotalCents.ShouldBe(5099);
        (await _client.PostAsync($"/api/documents/receipts/{receipt.Id}/read-again", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task A_receipt_can_be_entered_by_hand_and_the_merchant_is_masked()
    {
        var (receipt, _) = await Upload(ReceiptFilesTests.JpegBytes, "faded.jpg");

        var response = await Confirm(receipt.Id, new { merchant = "Sample Bank 123456789", date = "2026-12-01", totalCents = 0 });

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        var confirmed = (await response.Content.ReadFromJsonAsync<ReceiptResponse>(Ct))!;
        confirmed.Merchant.ShouldBe("Sample Bank •••••6789");
        confirmed.Currency.ShouldBe("USD");
    }

    [Fact]
    public async Task Bad_figures_are_refused_field_by_field()
    {
        var (receipt, _) = await Upload(ReceiptFilesTests.JpegBytes, "bad.jpg");

        var response = await Confirm(receipt.Id, new { merchant = " ", date = (string?)null, totalCents = -1, currency = "dollars" });

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        var errors = (await response.Content.ReadFromJsonAsync<ValidationProblemDetails>(Ct))!.Errors;
        errors["merchant"].ShouldBe(["Enter the merchant."]);
        errors["date"].ShouldBe(["Enter the receipt date."]);
        errors["totalCents"].ShouldBe(["The total cannot be negative."]);
        errors["currency"].ShouldBe(["Use a three-letter currency code, such as USD."]);

        var future = await Confirm(receipt.Id, new { merchant = "Sample", date = factory.Clock.Today.AddDays(5).ToString("yyyy-MM-dd"), totalCents = (long?)null });
        var futureErrors = (await future.Content.ReadFromJsonAsync<ValidationProblemDetails>(Ct))!.Errors;
        futureErrors["date"].ShouldBe(["The date is in the future."]);
        futureErrors["totalCents"].ShouldBe(["Enter the total."]);

        (await Get(receipt.Id)).Status.ShouldBe(ReceiptStatus.New);
    }

    [Fact]
    public async Task Receipts_of_other_players_are_refused_and_of_other_tenants_not_found()
    {
        var store = factory.Services.GetRequiredService<IVaultStore>();
        async Task<Guid> Stranger(string tenant, Guid entity)
        {
            var stored = await factory.Files.SaveAsync(new(tenant), new(entity), "receipt.png", "image/png", new MemoryStream(ReceiptFilesTests.PngBytes), Ct);
            var receipt = new Receipt
            {
                Id = Guid.NewGuid(), EntityId = entity, FileKey = stored.Key, FileName = "receipt.png", ContentType = "image/png",
                Status = ReceiptStatus.NeedsReview, Merchant = "Sample Cafe",
            };
            await using var session = store.LightweightSession(tenant);
            session.Store(receipt);
            await session.SaveChangesAsync(Ct);
            return receipt.Id;
        }
        var body = new { merchant = "Sample", date = "2026-12-01", totalCents = 100 };

        // On this account but under a player that is not on it: refused, like the player itself.
        var otherPlayer = await Stranger("local", Guid.NewGuid());
        (await Confirm(otherPlayer, body)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await _client.PostAsync($"/api/documents/receipts/{otherPlayer}/read-again", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);

        // Another tenant's: not there at all.
        var otherTenant = await Stranger("another-tenant", Business);
        (await Confirm(otherTenant, body)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await _client.PostAsync($"/api/documents/receipts/{otherTenant}/read-again", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);

        // A read link made for another tenant's receipt only works in that tenant: this one has no such receipt.
        var links = factory.Services.GetRequiredService<ReceiptReadLinks>();
        (await _client.GetAsync(links.Create("local", otherTenant), Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);

        await using var check = store.QuerySession("local");
        (await check.LoadAsync<Receipt>(otherPlayer, Ct))!.Status.ShouldBe(ReceiptStatus.NeedsReview);
    }

    [Fact]
    public async Task An_unknown_receipt_is_not_found()
    {
        (await Confirm(Guid.NewGuid(), new { merchant = "Sample", date = "2026-12-01", totalCents = 100 })).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await _client.PostAsync($"/api/documents/receipts/{Guid.NewGuid()}/read-again", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }
}
