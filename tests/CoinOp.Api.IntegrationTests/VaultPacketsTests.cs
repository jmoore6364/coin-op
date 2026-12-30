using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using CoinOp.Contracts.Documents;
using CoinOp.Documents;
using CoinOp.Documents.Vault;
using Microsoft.AspNetCore.Mvc;
using Wolverine;
using Wolverine.Tracking;

namespace CoinOp.Api.IntegrationTests;

// Inventory (#28): vendor packets. A saved template lists documents in order; "Get packet" gives one ZIP of their current
// versions, decrypted, records Sent in each document's log and publishes PacketSent. Made-up names and files only.
[Collection(ApiCollection.Name)]
public sealed class VaultPacketsTests(ApiFactory factory)
{
    private static readonly Guid Business = Guid.Parse("0b9f6a52-3c1d-4b8e-9a51-0c0f1e7d2a01");
    private static readonly Guid Personal = Guid.Parse("0b9f6a52-3c1d-4b8e-9a51-0c0f1e7d2a02");
    private CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly HttpClient _client = factory.CreateClient();

    private static byte[] Sample(string marker) => Encoding.ASCII.GetBytes($"%PDF-1.7\n% SAMPLE {marker} for Acme LLC\n%%EOF\n");

    private static MultipartFormDataContent FileForm(byte[] bytes, string fileName)
    {
        var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(bytes);
        file.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        file.Headers.ContentDisposition = new ContentDispositionHeaderValue("form-data") { Name = "\"file\"", FileNameStar = fileName };
        form.Add(file);
        return form;
    }

    private async Task<VaultDocumentResponse> Upload(Guid entity, string title, string type = "W9", string? expiresOn = null, byte[]? bytes = null)
    {
        var form = FileForm(bytes ?? Sample(title), "sample.pdf");
        form.Add(new StringContent(type), "type");
        form.Add(new StringContent(title), "title");
        if (expiresOn is not null) form.Add(new StringContent(expiresOn), "expiresOn");
        var response = await _client.PostAsync($"/api/documents/vault?entityId={entity}", form, Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.Created, await response.Content.ReadAsStringAsync(Ct));
        return (await response.Content.ReadFromJsonAsync<VaultDocumentResponse>(Ct))!;
    }

    private async Task NewVersion(VaultDocumentResponse d, byte[] bytes)
    {
        var response = await _client.PostAsync($"/api/documents/vault/{d.Id}/versions?entityId={d.EntityId}", FileForm(bytes, "renewed.pdf"), Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
    }

    private Task<HttpResponseMessage> Create(Guid entity, object body) =>
        _client.PostAsJsonAsync($"/api/documents/packets?entityId={entity}", body, Ct);

    private async Task<VaultPacketResponse> CreateOk(Guid entity, string name, string? recipient, params Guid[] documentIds)
    {
        var response = await Create(entity, new { name, recipientLabel = recipient, documentIds });
        response.StatusCode.ShouldBe(HttpStatusCode.Created, await response.Content.ReadAsStringAsync(Ct));
        return (await response.Content.ReadFromJsonAsync<VaultPacketResponse>(Ct))!;
    }

    private Task<HttpResponseMessage> Update(Guid id, Guid entity, object body) =>
        _client.PutAsJsonAsync($"/api/documents/packets/{id}?entityId={entity}", body, Ct);

    private async Task<List<VaultPacketResponse>> List(Guid entity) =>
        (await _client.GetFromJsonAsync<List<VaultPacketResponse>>($"/api/documents/packets?entityId={entity}", Ct))!;

    private async Task<VaultPacketCheckResponse> Check(VaultPacketResponse p)
    {
        var response = await _client.GetAsync($"/api/documents/packets/{p.Id}/check?entityId={p.EntityId}", Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        return (await response.Content.ReadFromJsonAsync<VaultPacketCheckResponse>(Ct))!;
    }

    private Task<HttpResponseMessage> Zip(Guid id, Guid entity) => _client.PostAsync($"/api/documents/packets/{id}/zip?entityId={entity}", null, Ct);

    private Task<ITrackedSession> Track(Func<Task> action) =>
        factory.Host.TrackActivity().Timeout(TimeSpan.FromSeconds(30)).ExecuteAndWaitAsync((IMessageContext _) => action());

    private static List<PacketSent> Published(ITrackedSession tracked, Guid packetId) =>
        tracked.FindEnvelopesWithMessageType<PacketSent>()
            .Select(e => (PacketSent)e.Message!)
            .Where(m => m.TemplateId == packetId)
            .DistinctBy(m => m.SendId)
            .ToList();

    private static List<(string Name, byte[] Bytes)> Entries(byte[] zip)
    {
        using var archive = new ZipArchive(new MemoryStream(zip), ZipArchiveMode.Read);
        return archive.Entries.Select(e =>
        {
            using var stream = e.Open();
            using var copy = new MemoryStream();
            stream.CopyTo(copy);
            return (e.FullName, copy.ToArray());
        }).ToList();
    }

    private async Task<List<VaultAuditEntryResponse>> Audit(VaultDocumentResponse d) =>
        (await _client.GetFromJsonAsync<List<VaultAuditEntryResponse>>($"/api/documents/vault/{d.Id}/audit?entityId={d.EntityId}", Ct))!;

    [Fact]
    public async Task A_template_is_created_listed_edited_and_deleted()
    {
        var w9 = await Upload(Business, "Sample packet W-9");
        var coi = await Upload(Business, "Sample packet COI", "CertificateOfInsurance");

        var created = await CreateOk(Business, "  Sample Client vendor packet  ", "  Sample Client ", w9.Id, coi.Id);
        created.Name.ShouldBe("Sample Client vendor packet");
        created.RecipientLabel.ShouldBe("Sample Client");
        created.DocumentIds.ShouldBe([w9.Id, coi.Id]);
        (await List(Business)).ShouldContain(p => p.Id == created.Id);
        (await List(Personal)).ShouldNotContain(p => p.Id == created.Id);

        var edited = await Update(created.Id, Business, new { name = "Sample renamed packet", recipientLabel = " ", documentIds = new[] { coi.Id, w9.Id } });
        edited.StatusCode.ShouldBe(HttpStatusCode.OK, await edited.Content.ReadAsStringAsync(Ct));
        var saved = (await List(Business)).Single(p => p.Id == created.Id);
        saved.Name.ShouldBe("Sample renamed packet");
        saved.RecipientLabel.ShouldBeNull();
        saved.DocumentIds.ShouldBe([coi.Id, w9.Id]);

        (await _client.DeleteAsync($"/api/documents/packets/{created.Id}?entityId={Business}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await List(Business)).ShouldNotContain(p => p.Id == created.Id);
        (await _client.DeleteAsync($"/api/documents/packets/{created.Id}?entityId={Business}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        // The documents stay.
        (await _client.GetAsync($"/api/documents/vault/{w9.Id}?entityId={Business}", Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_bad_template_is_a_validation_problem()
    {
        var mine = await Upload(Business, "Sample valid doc");
        var personal = await Upload(Personal, "Sample personal doc", "License");
        var deleted = await Upload(Business, "Sample deleted before listing");
        (await _client.DeleteAsync($"/api/documents/vault/{deleted.Id}?entityId={Business}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        async Task<IDictionary<string, string[]>> Errors(object body)
        {
            var response = await Create(Business, body);
            response.StatusCode.ShouldBe(HttpStatusCode.BadRequest, await response.Content.ReadAsStringAsync(Ct));
            return (await response.Content.ReadFromJsonAsync<ValidationProblemDetails>(Ct))!.Errors;
        }

        var empty = await Errors(new { name = " ", documentIds = Array.Empty<Guid>() });
        empty["name"].ShouldBe(["Give the packet a name."]);
        empty["documentIds"].ShouldBe(["Choose at least one document."]);
        (await Errors(new { name = new string('x', 121), documentIds = new[] { mine.Id } }))["name"].ShouldBe(["Keep the name to 120 characters."]);
        (await Errors(new { name = "Sample", recipientLabel = new string('x', 121), documentIds = new[] { mine.Id } }))["recipientLabel"]
            .ShouldBe(["Keep the recipient to 120 characters."]);
        (await Errors(new { name = "Sample", documentIds = new[] { mine.Id, mine.Id } }))["documentIds"].ShouldBe(["A document can be in a packet only once."]);
        (await Errors(new { name = "Sample", documentIds = new[] { mine.Id, personal.Id } }))["documentIds"]
            .ShouldBe(["Document 2 is not one of this player's documents."]);
        (await Errors(new { name = "Sample", documentIds = new[] { Guid.NewGuid() } }))["documentIds"]
            .ShouldBe(["Document 1 is not one of this player's documents."]);
        (await Errors(new { name = "Sample", documentIds = new[] { deleted.Id } }))["documentIds"]
            .ShouldBe(["Document 1 is not one of this player's documents."]);
        (await Errors(new { name = "Sample", documentIds = Enumerable.Range(0, 26).Select(_ => Guid.NewGuid()).ToArray() }))["documentIds"]
            .ShouldBe(["A packet holds at most 25 documents."]);
    }

    [Fact]
    public async Task The_zip_holds_the_current_versions_in_order_and_PacketSent_is_published()
    {
        var w9 = await Upload(Business, "Sample W-9");
        var standing = await Upload(Business, "Sample good standing", "GoodStanding");
        var formation = await Upload(Business, "Sample formation", "Formation");
        var agreement = await Upload(Business, "Sample agreement: v/2", "Agreement");
        var renewed = Sample("good standing renewed");
        await NewVersion(standing, renewed);
        var packet = await CreateOk(Business, "Sample Client vendor packet", "Sample Client", w9.Id, standing.Id, formation.Id, agreement.Id);

        var check = await Check(packet);
        check.Warnings.ShouldBeEmpty();
        check.Included.ShouldBe(4);
        check.ZipName.ShouldBe("Sample Client vendor packet.zip");
        check.Items.Select(i => i.Status).ShouldAllBe(s => s == VaultPacketItemStatus.Ready);
        check.Items.Select(i => i.Version).ShouldBe([1, 2, 1, 1]);

        HttpResponseMessage response = null!;
        var tracked = await Track(async () => response = await Zip(packet.Id, Business));

        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        response.Content.Headers.ContentType!.MediaType.ShouldBe("application/zip");
        response.Content.Headers.ContentDisposition!.DispositionType.ShouldBe("attachment");
        response.Content.Headers.ContentDisposition.FileNameStar.ShouldBe("Sample Client vendor packet.zip");
        response.Headers.CacheControl!.NoStore.ShouldBeTrue();
        var entries = Entries(await response.Content.ReadAsByteArrayAsync(Ct));
        entries.Select(e => e.Name).ShouldBe(["01 - Sample W-9.pdf", "02 - Sample good standing.pdf", "03 - Sample formation.pdf", "04 - Sample agreement v 2.pdf"]);
        entries.Select(e => e.Name).ShouldBe(check.Items.Select(i => i.EntryName!));
        // The decrypted files, current version: the renewed good standing, not the first one.
        entries[0].Bytes.ShouldBe(Sample("Sample W-9"));
        entries[1].Bytes.ShouldBe(renewed);
        entries[2].Bytes.ShouldBe(Sample("Sample formation"));
        entries[3].Bytes.ShouldBe(Sample("Sample agreement: v/2"));

        var sent = Published(tracked, packet.Id).ShouldHaveSingleItem();
        sent.TenantId.ShouldBe("local");
        sent.EntityId.ShouldBe(Business);
        sent.TemplateName.ShouldBe("Sample Client vendor packet");
        sent.RecipientLabel.ShouldBe("Sample Client");
        sent.DocumentIds.ShouldBe([w9.Id, standing.Id, formation.Id, agreement.Id]);
        sent.Via.ShouldBe(PacketSent.Download);

        var log = await Audit(standing);
        log[0].Action.ShouldBe(VaultAuditAction.Sent);
        log[0].Version.ShouldBe(2);
        log[0].PacketId.ShouldBe(packet.Id);
        log[0].Actor.ShouldNotBe(DocumentsModule.LinkActor);
        (await Audit(w9)).Select(e => e.Action).ShouldBe([VaultAuditAction.Sent, VaultAuditAction.Uploaded]);
    }

    [Fact]
    public async Task Deleted_documents_are_left_out_and_expired_ones_go_in_with_warnings()
    {
        var kept = await Upload(Business, "Sample kept W-9");
        var gone = await Upload(Business, "Sample gone COI", "CertificateOfInsurance");
        var old = await Upload(Business, "Sample old license", "License", expiresOn: "2020-01-31");
        var packet = await CreateOk(Business, "Sample warnings packet", null, kept.Id, gone.Id, old.Id);
        (await _client.DeleteAsync($"/api/documents/vault/{gone.Id}?entityId={Business}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        var check = await Check(packet);
        check.Items.Select(i => i.Status).ShouldBe([VaultPacketItemStatus.Ready, VaultPacketItemStatus.Deleted, VaultPacketItemStatus.Expired]);
        check.Warnings.ShouldBe([
            "Sample gone COI (document 2) was deleted. It is left out.",
            "Sample old license (document 3) expired on 2020-01-31. It goes in as it is.",
        ]);
        check.Included.ShouldBe(2);

        HttpResponseMessage response = null!;
        var tracked = await Track(async () => response = await Zip(packet.Id, Business));
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        Entries(await response.Content.ReadAsByteArrayAsync(Ct)).Select(e => e.Name).ShouldBe(["01 - Sample kept W-9.pdf", "03 - Sample old license.pdf"]);
        Published(tracked, packet.Id).ShouldHaveSingleItem().DocumentIds.ShouldBe([kept.Id, old.Id]);

        // A deleted document may stay listed when the packet is edited.
        (await Update(packet.Id, Business, new { name = "Sample warnings packet 2", documentIds = new[] { gone.Id, kept.Id } }))
            .StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_packet_whose_documents_are_all_deleted_cannot_go_out()
    {
        var only = await Upload(Business, "Sample only document");
        var packet = await CreateOk(Business, "Sample empty packet", null, only.Id);
        (await _client.DeleteAsync($"/api/documents/vault/{only.Id}?entityId={Business}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        var response = await Zip(packet.Id, Business);
        response.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await response.Content.ReadFromJsonAsync<ProblemDetails>(Ct))!.Title
            .ShouldBe("None of this packet's documents can go out: they were all deleted. Edit the packet first.");
        (await _client.PostAsJsonAsync($"/api/documents/packets/{packet.Id}/links?entityId={Business}", new { }, Ct))
            .StatusCode.ShouldBe(HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task A_GET_of_the_zip_sends_nothing()
    {
        // A prefetch, a link preview or a crawler only ever does a GET: that must never record a send.
        var d = await Upload(Business, "Sample prefetched document");
        var packet = await CreateOk(Business, "Sample prefetched packet", null, d.Id);

        var response = await _client.GetAsync($"/api/documents/packets/{packet.Id}/zip?entityId={Business}", Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.MethodNotAllowed);
        (await Audit(d)).Select(e => e.Action).ShouldBe([VaultAuditAction.Uploaded]);
    }

    [Fact]
    public async Task A_packet_link_gives_the_zip_without_signing_in_until_revoked()
    {
        var w9 = await Upload(Business, "Sample linked W-9");
        var coi = await Upload(Business, "Sample linked COI", "CertificateOfInsurance");
        var packet = await CreateOk(Business, "Sample linked packet", "Sample Client", w9.Id, coi.Id);

        HttpResponseMessage created = null!;
        var tracked = await Track(async () => created = await _client.PostAsJsonAsync($"/api/documents/packets/{packet.Id}/links?entityId={Business}", new { days = 3 }, Ct));
        created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync(Ct));
        var link = (await created.Content.ReadFromJsonAsync<VaultPacketLinkCreatedResponse>(Ct))!;
        link.Url.ShouldStartWith("/api/documents/shared/packets/");
        link.Link.Documents.ShouldBe(2);
        link.Link.State.ShouldBe(VaultShareLinkState.Active);
        (link.Link.ExpiresAt - link.Link.CreatedAt).ShouldBe(TimeSpan.FromDays(3));
        var sent = Published(tracked, packet.Id).ShouldHaveSingleItem();
        sent.Via.ShouldBe(PacketSent.Link);
        sent.DocumentIds.ShouldBe([w9.Id, coi.Id]);

        // A new version after the link was made: the link gives the current one.
        var renewed = Sample("COI renewed");
        await NewVersion(coi, renewed);

        var stranger = factory.CreateClient();
        var opened = await stranger.GetAsync(link.Url, Ct);
        opened.StatusCode.ShouldBe(HttpStatusCode.OK);
        opened.Headers.GetValues("Referrer-Policy").ShouldBe(["no-referrer"]);
        var entries = Entries(await opened.Content.ReadAsByteArrayAsync(Ct));
        entries.Select(e => e.Name).ShouldBe(["01 - Sample linked W-9.pdf", "02 - Sample linked COI.pdf"]);
        entries[1].Bytes.ShouldBe(renewed);

        var log = await Audit(coi);
        log.Select(e => e.Action).ShouldBe([VaultAuditAction.LinkOpened, VaultAuditAction.NewVersion, VaultAuditAction.Sent, VaultAuditAction.Uploaded]);
        log[0].Actor.ShouldBe(DocumentsModule.LinkActor);
        log[0].LinkId.ShouldBe(link.Link.Id);
        log[2].LinkId.ShouldBe(link.Link.Id);

        var listed = (await _client.GetFromJsonAsync<List<VaultPacketLinkResponse>>($"/api/documents/packets/{packet.Id}/links?entityId={Business}", Ct))!;
        listed.ShouldHaveSingleItem().Opens.ShouldBe(1);

        (await _client.DeleteAsync($"/api/documents/packets/{packet.Id}/links/{link.Link.Id}?entityId={Business}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await stranger.GetAsync(link.Url, Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await stranger.GetAsync("/api/documents/shared/packets/not-a-real-token", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Deleting_a_template_stops_its_links()
    {
        var d = await Upload(Business, "Sample doc of a deleted packet");
        var packet = await CreateOk(Business, "Sample packet to delete", null, d.Id);
        var created = await _client.PostAsJsonAsync($"/api/documents/packets/{packet.Id}/links?entityId={Business}", new { }, Ct);
        var link = (await created.Content.ReadFromJsonAsync<VaultPacketLinkCreatedResponse>(Ct))!;
        (link.Link.ExpiresAt - link.Link.CreatedAt).ShouldBe(TimeSpan.FromDays(VaultShareRules.DefaultDays));
        (await _client.GetAsync(link.Url, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);

        (await _client.DeleteAsync($"/api/documents/packets/{packet.Id}?entityId={Business}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await _client.GetAsync(link.Url, Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task A_bad_link_lifetime_is_a_validation_problem()
    {
        var d = await Upload(Business, "Sample doc for a long link");
        var packet = await CreateOk(Business, "Sample long link packet", null, d.Id);
        var response = await _client.PostAsJsonAsync($"/api/documents/packets/{packet.Id}/links?entityId={Business}", new { days = 31 }, Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await response.Content.ReadFromJsonAsync<ValidationProblemDetails>(Ct))!.Errors["days"].ShouldBe(["A link can last 1 to 30 days."]);
    }

    [Fact]
    public async Task A_player_not_on_the_account_is_forbidden()
    {
        var d = await Upload(Business, "Sample forbidden packet doc");
        var packet = await CreateOk(Business, "Sample forbidden packet", null, d.Id);
        var stranger = Guid.NewGuid();
        var body = new { name = "Sample", documentIds = new[] { d.Id } };

        (await _client.GetAsync($"/api/documents/packets?entityId={stranger}", Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await Create(stranger, body)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await Update(packet.Id, stranger, body)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await _client.DeleteAsync($"/api/documents/packets/{packet.Id}?entityId={stranger}", Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await _client.GetAsync($"/api/documents/packets/{packet.Id}/check?entityId={stranger}", Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await Zip(packet.Id, stranger)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await _client.PostAsJsonAsync($"/api/documents/packets/{packet.Id}/links?entityId={stranger}", new { }, Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await _client.GetAsync($"/api/documents/packets/{packet.Id}/links?entityId={stranger}", Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await _client.DeleteAsync($"/api/documents/packets/{packet.Id}/links/{Guid.NewGuid()}?entityId={stranger}", Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);

        // Nothing went out.
        (await Audit(d)).Select(e => e.Action).ShouldBe([VaultAuditAction.Uploaded]);
    }

    [Fact]
    public async Task Another_players_or_unknown_packets_are_not_found()
    {
        var d = await Upload(Business, "Sample other player packet doc");
        var packet = await CreateOk(Business, "Sample other player packet", null, d.Id);
        var body = new { name = "Sample", documentIds = new[] { d.Id } };

        foreach (var (id, entity) in new[] { (Guid.NewGuid(), Business), (packet.Id, Personal) })
        {
            (await Update(id, entity, body)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
            (await _client.DeleteAsync($"/api/documents/packets/{id}?entityId={entity}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
            (await _client.GetAsync($"/api/documents/packets/{id}/check?entityId={entity}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
            (await Zip(id, entity)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
            (await _client.PostAsJsonAsync($"/api/documents/packets/{id}/links?entityId={entity}", new { }, Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
            (await _client.GetAsync($"/api/documents/packets/{id}/links?entityId={entity}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        }
        // A link id that is not this packet's.
        (await _client.DeleteAsync($"/api/documents/packets/{packet.Id}/links/{Guid.NewGuid()}?entityId={Business}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);

        (await List(Business)).Single(p => p.Id == packet.Id).Name.ShouldBe("Sample other player packet");
        (await Audit(d)).Select(e => e.Action).ShouldBe([VaultAuditAction.Uploaded]);
    }
}
