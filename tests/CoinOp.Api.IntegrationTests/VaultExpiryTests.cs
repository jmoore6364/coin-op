using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using CoinOp.Contracts.Documents;
using CoinOp.Documents;
using CoinOp.Documents.Vault;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Wolverine;
using Wolverine.Tracking;

namespace CoinOp.Api.IntegrationTests;

// Inventory (#29): expiring items. Each test pins the clock to its own far-off year, so the sweep only meets that test's
// documents (the tests share one database). Made-up files only.
[Collection(ApiCollection.Name)]
public sealed class VaultExpiryTests(ApiFactory factory)
{
    private static readonly Guid Business = Guid.Parse("0b9f6a52-3c1d-4b8e-9a51-0c0f1e7d2a01");
    private static readonly Guid Personal = Guid.Parse("0b9f6a52-3c1d-4b8e-9a51-0c0f1e7d2a02");
    private CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly HttpClient _client = factory.CreateClient();

    /// <summary>Stops the app's clock at noon on <paramref name="day"/>, local time.</summary>
    private IDisposable PinTo(DateOnly day)
    {
        var noon = day.ToDateTime(new TimeOnly(12, 0));
        return factory.Clock.Pin(new DateTimeOffset(noon, TimeZoneInfo.Local.GetUtcOffset(noon)));
    }

    private static string Iso(DateOnly day) => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static MultipartFormDataContent Form(string marker, string? type, string? title, DateOnly? expiresOn)
    {
        var form = new MultipartFormDataContent();
        if (type is not null) form.Add(new StringContent(type), "type");
        if (title is not null) form.Add(new StringContent(title), "title");
        if (expiresOn is { } day) form.Add(new StringContent(Iso(day)), "expiresOn");
        var file = new ByteArrayContent(Encoding.ASCII.GetBytes($"%PDF-1.7\n% SAMPLE {marker} for Acme LLC\n%%EOF\n"));
        file.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        file.Headers.ContentDisposition = new ContentDispositionHeaderValue("form-data") { Name = "\"file\"", FileNameStar = "sample.pdf" };
        form.Add(file);
        return form;
    }

    private async Task<VaultDocumentResponse> Upload(Guid entity, string title, DateOnly? expiresOn, string type = "CertificateOfInsurance")
    {
        var response = await _client.PostAsync($"/api/documents/vault?entityId={entity}", Form(title, type, title, expiresOn), Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.Created, await response.Content.ReadAsStringAsync(Ct));
        return (await response.Content.ReadFromJsonAsync<VaultDocumentResponse>(Ct))!;
    }

    private async Task<VaultDocumentResponse> NewVersion(VaultDocumentResponse d, DateOnly? expiresOn)
    {
        var response = await _client.PostAsync($"/api/documents/vault/{d.Id}/versions?entityId={d.EntityId}", Form("renewed", null, null, expiresOn), Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        return (await response.Content.ReadFromJsonAsync<VaultDocumentResponse>(Ct))!;
    }

    private Task<HttpResponseMessage> SetExpiry(Guid id, Guid entity, object body) =>
        _client.PutAsJsonAsync($"/api/documents/vault/{id}/expiry?entityId={entity}", body, Ct);

    private async Task<VaultDocumentResponse> SetExpiryOk(VaultDocumentResponse d, DateOnly? expiresOn)
    {
        var response = await SetExpiry(d.Id, d.EntityId, new { expiresOn = expiresOn is { } day ? Iso(day) : null });
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        return (await response.Content.ReadFromJsonAsync<VaultDocumentResponse>(Ct))!;
    }

    private async Task<Dictionary<Guid, VaultDocumentResponse>> Listed(Guid entity) =>
        (await _client.GetFromJsonAsync<List<VaultDocumentResponse>>($"/api/documents/vault?entityId={entity}", Ct))!.ToDictionary(d => d.Id);

    private Task<ITrackedSession> Track(Func<Task> action) =>
        factory.Host.TrackActivity().Timeout(TimeSpan.FromSeconds(30)).ExecuteAndWaitAsync((IMessageContext _) => action());

    private async Task RunSweep()
    {
        await using var scope = factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<ExpirySweep>().RunAsync(Ct);
    }

    private static Dictionary<Guid, DocumentExpiring> Notices(ITrackedSession tracked, params Guid[] ours) =>
        tracked.FindEnvelopesWithMessageType<DocumentExpiring>()
            .Select(e => (DocumentExpiring)e.Message!)
            .Where(m => ours.Contains(m.DocumentId))
            .ToDictionary(m => m.DocumentId);

    [Fact]
    public async Task Documents_say_whether_they_are_expiring_or_expired()
    {
        var today = new DateOnly(2091, 5, 20);
        var clock = PinTo(today);
        var later = await Upload(Business, "Sample license, later", today.AddDays(31), "License");
        var edge = await Upload(Business, "Sample insurance, 30 days", today.AddDays(30));
        var lastDay = await Upload(Business, "Sample insurance, last day", today);
        var expired = await Upload(Business, "Sample insurance, expired", today.AddDays(-1));
        var none = await Upload(Business, "Sample W-9, no expiry", null, "W9");

        later.Expiry.ShouldBe(VaultExpiryState.Current);
        later.DaysToExpiry.ShouldBe(31);
        var listed = await Listed(Business);
        listed[edge.Id].Expiry.ShouldBe(VaultExpiryState.Expiring);
        listed[edge.Id].DaysToExpiry.ShouldBe(30);
        listed[lastDay.Id].Expiry.ShouldBe(VaultExpiryState.Expiring);
        listed[lastDay.Id].DaysToExpiry.ShouldBe(0);
        listed[expired.Id].Expiry.ShouldBe(VaultExpiryState.Expired);
        listed[expired.Id].DaysToExpiry.ShouldBe(-1);
        listed[none.Id].Expiry.ShouldBe(VaultExpiryState.None);
        listed[none.Id].DaysToExpiry.ShouldBeNull();
        listed[later.Id].Expiry.ShouldBe(VaultExpiryState.Current);

        // The day after, the last-day one has run out; the state follows the clock, not the upload.
        clock.Dispose();
        using var _ = PinTo(today.AddDays(1));
        var got = (await _client.GetFromJsonAsync<VaultDocumentResponse>($"/api/documents/vault/{lastDay.Id}?entityId={Business}", Ct))!;
        got.Expiry.ShouldBe(VaultExpiryState.Expired);
        (await Listed(Business))[later.Id].Expiry.ShouldBe(VaultExpiryState.Expiring);

        // The power-up strip says the same (30 days on the first day, 29 now).
        var pin = await _client.PutAsJsonAsync($"/api/documents/vault/{edge.Id}/power-up?entityId={Business}", new { position = (int?)null }, Ct);
        try
        {
            pin.StatusCode.ShouldBe(HttpStatusCode.OK, await pin.Content.ReadAsStringAsync(Ct));
            var strip = (await _client.GetFromJsonAsync<List<VaultDocumentResponse>>($"/api/documents/vault/power-ups?entityId={Business}", Ct))!;
            strip.Single(d => d.Id == edge.Id).Expiry.ShouldBe(VaultExpiryState.Expiring);
        }
        finally
        {
            await _client.DeleteAsync($"/api/documents/vault/{edge.Id}/power-up?entityId={Business}", Ct);
        }
    }

    [Fact]
    public async Task A_new_version_or_an_edited_date_refreshes_it()
    {
        var today = new DateOnly(2092, 8, 1);
        using var _ = PinTo(today);
        var expiring = await Upload(Personal, "Sample passport", today.AddDays(5), "Passport");
        var expired = await Upload(Personal, "Sample driver's license", today.AddDays(-10), "DriversLicense");
        expiring.Expiry.ShouldBe(VaultExpiryState.Expiring);
        expired.Expiry.ShouldBe(VaultExpiryState.Expired);

        // A new version with no date keeps the old one, so it is still expiring...
        (await NewVersion(expiring, null)).Expiry.ShouldBe(VaultExpiryState.Expiring);
        // ...and one with a later date refreshes it.
        var renewed = await NewVersion(expiring, today.AddYears(10));
        renewed.Expiry.ShouldBe(VaultExpiryState.Current);
        renewed.ExpiresOn.ShouldBe(today.AddYears(10));
        renewed.Version.ShouldBe(3);

        var edited = await SetExpiryOk(expired, today.AddDays(200));
        edited.Expiry.ShouldBe(VaultExpiryState.Current);
        edited.ExpiresOn.ShouldBe(today.AddDays(200));
        edited.Version.ShouldBe(1);
        (await Listed(Personal))[expired.Id].Expiry.ShouldBe(VaultExpiryState.Current);

        // Cleared: it no longer expires. The same date again changes nothing and is not logged twice.
        (await SetExpiryOk(edited, null)).Expiry.ShouldBe(VaultExpiryState.None);
        (await SetExpiryOk(edited, null)).ExpiresOn.ShouldBeNull();
        var audit = (await _client.GetFromJsonAsync<List<VaultAuditEntryResponse>>($"/api/documents/vault/{expired.Id}/audit?entityId={Personal}", Ct))!;
        audit.Count(e => e.Action == VaultAuditAction.ExpiryChanged).ShouldBe(2);
    }

    [Fact]
    public async Task The_sweep_publishes_DocumentExpiring_once_per_expiry_date()
    {
        var today = new DateOnly(2093, 2, 10);
        using var clock = PinTo(today);
        var soon = await Upload(Business, "Sample insurance, soon", today.AddDays(10));
        var edge = await Upload(Personal, "Sample license, 30 days", today.AddDays(DocumentExpiryRules.NoticeDays), "License");
        var later = await Upload(Business, "Sample formation, later", today.AddDays(DocumentExpiryRules.NoticeDays + 1), "Formation");
        var expired = await Upload(Business, "Sample agreement, expired", today.AddDays(-2), "Agreement");
        var deleted = await Upload(Business, "Sample contract, deleted", today.AddDays(3), "Contract");
        (await _client.DeleteAsync($"/api/documents/vault/{deleted.Id}?entityId={Business}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        var ours = new[] { soon.Id, edge.Id, later.Id, expired.Id, deleted.Id };

        var first = Notices(await Track(RunSweep), ours);
        var second = Notices(await Track(RunSweep), ours);

        first.Keys.ShouldBe([soon.Id, edge.Id], ignoreOrder: true);
        var notice = first[soon.Id];
        notice.TenantId.ShouldBe("local");
        notice.EntityId.ShouldBe(Business);
        notice.Title.ShouldBe("Sample insurance, soon");
        notice.Type.ShouldBe("CertificateOfInsurance");
        notice.ExpiresOn.ShouldBe(today.AddDays(10));
        notice.NoticedAt.ShouldBe(factory.Clock.GetUtcNow());
        first[edge.Id].EntityId.ShouldBe(Personal);
        first[edge.Id].Type.ShouldBe("License");
        second.ShouldBeEmpty();

        // Renewed: the new date gets its own notice, once, when it comes near, and not before.
        await SetExpiryOk(soon, today.AddDays(45));
        Notices(await Track(RunSweep), ours).ShouldBeEmpty();

        clock.Dispose();
        using var _ = PinTo(today.AddDays(20));
        var third = Notices(await Track(RunSweep), ours);
        var fourth = Notices(await Track(RunSweep), ours);

        third.Keys.ShouldBe([soon.Id, later.Id], ignoreOrder: true);
        third[soon.Id].ExpiresOn.ShouldBe(today.AddDays(45));
        fourth.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_bad_expiry_date_is_rejected()
    {
        var d = await Upload(Business, "Sample expiry validation", new DateOnly(2027, 6, 30));

        var response = await SetExpiry(d.Id, Business, new { expiresOn = "1850-01-01" });

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await response.Content.ReadFromJsonAsync<ValidationProblemDetails>(Ct))!.Errors.ShouldContainKey("expiresOn");
        (await Listed(Business))[d.Id].ExpiresOn.ShouldBe(new DateOnly(2027, 6, 30));
    }

    [Fact]
    public async Task A_player_not_on_the_account_is_forbidden()
    {
        var d = await Upload(Business, "Sample expiry forbidden", new DateOnly(2027, 6, 30));

        (await SetExpiry(d.Id, Guid.NewGuid(), new { expiresOn = "2028-01-01" })).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Unknown_deleted_or_other_players_documents_are_not_found()
    {
        var d = await Upload(Business, "Sample expiry not found", new DateOnly(2027, 6, 30));
        var gone = await Upload(Business, "Sample expiry deleted", new DateOnly(2027, 6, 30));
        (await _client.DeleteAsync($"/api/documents/vault/{gone.Id}?entityId={Business}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        var body = new { expiresOn = "2028-01-01" };
        (await SetExpiry(Guid.NewGuid(), Business, body)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await SetExpiry(gone.Id, Business, body)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await SetExpiry(d.Id, Personal, body)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }
}
