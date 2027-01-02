using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using CoinOp.Contracts.Intake;
using CoinOp.Documents;
using Microsoft.Extensions.DependencyInjection;
using Wolverine;
using Wolverine.Tracking;

namespace CoinOp.Api.IntegrationTests;

// AI intake of Inventory documents (#47). The worker is not running here: tests play its part by fetching through the read
// link and sending IntakeCompleted back. Never calls the Claude API. Made-up files only.
[Collection(ApiCollection.Name)]
public sealed class VaultIntakeTests(ApiFactory factory)
{
    private static readonly Guid Business = Guid.Parse("0b9f6a52-3c1d-4b8e-9a51-0c0f1e7d2a01");
    private static readonly Guid Personal = Guid.Parse("0b9f6a52-3c1d-4b8e-9a51-0c0f1e7d2a02");
    private CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly HttpClient _client = factory.CreateClient();

    private static byte[] Sample(string marker) => Encoding.ASCII.GetBytes($"%PDF-1.7\n% SAMPLE {marker} for Acme LLC\n%%EOF\n");

    private static MultipartFormDataContent Form(byte[] bytes, string? type, string fileName = "sample.pdf")
    {
        var form = new MultipartFormDataContent();
        if (type is not null) form.Add(new StringContent(type), "type");
        var file = new ByteArrayContent(bytes);
        file.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        file.Headers.ContentDisposition = new ContentDispositionHeaderValue("form-data") { Name = "\"file\"", FileNameStar = fileName };
        form.Add(file);
        return form;
    }

    /// <summary>Runs <paramref name="action"/> and returns what it sent, once every message has been handled.</summary>
    private Task<ITrackedSession> Tracked(Func<Task> action) =>
        factory.Host.TrackActivity().Timeout(TimeSpan.FromSeconds(30)).ExecuteAndWaitAsync((IMessageContext _) => action());

    private async Task<(VaultDocumentResponse Document, ITrackedSession Tracked)> Upload(Guid entity, byte[] bytes, string type = "W9")
    {
        VaultDocumentResponse document = null!;
        var tracked = await Tracked(async () =>
        {
            var response = await _client.PostAsync($"/api/documents/vault?entityId={entity}", Form(bytes, type), Ct);
            response.StatusCode.ShouldBe(HttpStatusCode.Created, await response.Content.ReadAsStringAsync(Ct));
            document = (await response.Content.ReadFromJsonAsync<VaultDocumentResponse>(Ct))!;
        });
        return (document, tracked);
    }

    private async Task<VaultDocumentResponse> Get(Guid id, Guid entity = default)
    {
        var list = await _client.GetFromJsonAsync<List<VaultDocumentResponse>>($"/api/documents/vault?entityId={(entity == default ? Business : entity)}", Ct);
        return list!.Single(d => d.Id == id);
    }

    private static IntakeCompleted Answer(IntakeRequested request, string outcome, string? note = null, int fields = 0) =>
        new(request.RequestId, request.TenantId, request.EntityId, request.DocumentId, fields > 0 ? "W9" : IntakeDocumentKinds.Unknown,
            Enumerable.Range(0, fields).Select(i => new ExtractedField($"field{i}", "Sample", 0.9)).ToList(), [], DateTimeOffset.UtcNow, outcome, note);

    private Task<ITrackedSession> Complete(object answer) =>
        factory.Host.TrackActivity().Timeout(TimeSpan.FromSeconds(30)).InvokeMessageAndWaitAsync(answer);

    /// <summary>What the worker sends for a document it read (#50): the classification, with made-up fields.</summary>
    private static DocumentClassified Classified(IntakeRequested request, int fields, int deadlines = 0) =>
        new(request.RequestId, request.TenantId, request.EntityId, request.DocumentId, "W9", 0.9,
            Enumerable.Range(0, fields).Select(i => new ExtractedField($"field{i}", "Sample", 0.9)).ToList(), deadlines, DateTimeOffset.UtcNow);

    private static DeadlineSuggested Suggested(IntakeRequested request, int index, string title, DateOnly dueOn, string reason, string kind = IntakeDeadlineKinds.Renewal) =>
        new(request.RequestId, request.TenantId, request.EntityId, request.DocumentId, index, "Contract", title, dueOn, reason, kind, DateTimeOffset.UtcNow);

    private async Task<(HttpResponseMessage Response, ITrackedSession Tracked)> ReadAgain(Guid id, Guid entity)
    {
        HttpResponseMessage response = null!;
        var tracked = await Tracked(async () => response = await _client.PostAsync($"/api/documents/vault/{id}/read-again?entityId={entity}", null, Ct));
        return (response, tracked);
    }

    [Fact]
    public async Task An_upload_sends_IntakeRequested_with_a_link_that_serves_the_decrypted_file()
    {
        var bytes = Sample("W-9 FORM");
        var (document, tracked) = await Upload(Business, bytes);

        document.IntakeStatus.ShouldBe(VaultIntakeStatus.Waiting);
        var request = tracked.Sent.SingleMessage<IntakeRequested>();
        request.DocumentId.ShouldBe(document.Id);
        request.EntityId.ShouldBe(Business);
        request.TenantId.ShouldBe("local");
        request.DeclaredType.ShouldBe("W9");
        request.ContentType.ShouldBe("application/pdf");
        request.ReadLink.ShouldNotBeNull().ShouldStartWith($"/api/documents/vault/{document.Id}/read-file?token=");
        request.ReadLinkExpiresAt.ShouldNotBeNull().ShouldBeInRange(DateTimeOffset.UtcNow.AddMinutes(55), DateTimeOffset.UtcNow.AddMinutes(61));

        // No sign-in needed: the token is the permission. What comes out is the file itself, not the stored ciphertext.
        var response = await factory.CreateClient().GetAsync(request.ReadLink, Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        response.Content.Headers.ContentType!.MediaType.ShouldBe("application/pdf");
        response.Headers.GetValues("X-Content-Type-Options").ShouldBe(["nosniff"]);
        (await response.Content.ReadAsByteArrayAsync(Ct)).ShouldBe(bytes);
    }

    [Fact]
    public async Task The_answer_moves_the_status_on_and_the_note_is_masked()
    {
        var (document, tracked) = await Upload(Business, Sample("CONTRACT"), "Contract");
        var request = tracked.Sent.SingleMessage<IntakeRequested>();

        await Complete(Answer(request, IntakeOutcomes.NotRead, "Could not read page 4111111111111111"));

        var read = await Get(document.Id);
        read.IntakeStatus.ShouldBe(VaultIntakeStatus.CouldNotRead);
        read.IntakeNote.ShouldBe("Could not read page ••••••••••••1111");

        // A repeated or late answer to the same request changes nothing, nor does a classification after it.
        await Complete(Answer(request, IntakeOutcomes.Read, fields: 2));
        await Complete(Classified(request, 2));
        (await Get(document.Id)).IntakeStatus.ShouldBe(VaultIntakeStatus.CouldNotRead);

        // It stays out of the intake worker test's results on Home, which would otherwise fill up with documents.
        var results = await _client.GetFromJsonAsync<List<IntakeResultResponse>>("/api/documents/intake-results", Ct);
        results!.ShouldNotContain(r => r.DocumentId == document.Id);
    }

    [Fact]
    public async Task Read_again_sends_a_fresh_link_and_only_the_newest_answer_counts()
    {
        var (document, tracked) = await Upload(Business, Sample("AGREEMENT"), "Agreement");
        var first = tracked.Sent.SingleMessage<IntakeRequested>();
        await Complete(Answer(first, IntakeOutcomes.NotRead, "Nothing could be read."));

        var (response, again) = await ReadAgain(document.Id, Business);
        response.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        (await response.Content.ReadFromJsonAsync<VaultDocumentResponse>(Ct))!.IntakeStatus.ShouldBe(VaultIntakeStatus.Waiting);
        var second = again.Sent.SingleMessage<IntakeRequested>();
        second.RequestId.ShouldNotBe(first.RequestId);
        second.ReadLink.ShouldNotBe(first.ReadLink);
        (await _client.GetAsync(second.ReadLink, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await Get(document.Id)).IntakeNote.ShouldBeNull();

        // An answer to the older request is ignored; the newest one is applied. What was read comes as DocumentClassified
        // (#50): an IntakeCompleted saying "Read" keeps nothing and leaves the document waiting.
        await Complete(Classified(first, 1));
        (await Get(document.Id)).IntakeStatus.ShouldBe(VaultIntakeStatus.Waiting);
        await Complete(Answer(second, IntakeOutcomes.Read, fields: 3));
        (await Get(document.Id)).IntakeStatus.ShouldBe(VaultIntakeStatus.Waiting);
        await Complete(Classified(second, 3));
        var read = await Get(document.Id);
        read.IntakeStatus.ShouldBe(VaultIntakeStatus.NeedsReview);
        read.IntakeFields.Count.ShouldBe(3);
    }

    [Fact]
    public async Task The_upload_trace_travels_with_IntakeRequested_to_the_worker()
    {
        // #52: one trace from the upload to the answer. The request's W3C trace context is the parent of the outbox message.
        var trace = ActivityTraceId.CreateRandom();
        ITrackedSession tracked = null!;
        tracked = await Tracked(async () =>
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/documents/vault?entityId={Business}") { Content = Form(Sample("TRACE"), "W9") };
            request.Headers.Add("traceparent", $"00-{trace}-{ActivitySpanId.CreateRandom()}-01");
            var response = await _client.SendAsync(request, Ct);
            response.StatusCode.ShouldBe(HttpStatusCode.Created, await response.Content.ReadAsStringAsync(Ct));
        });

        var sent = tracked.Sent.Envelopes().Single(e => e.Message is IntakeRequested);
        sent.ParentId.ShouldNotBeNull();
        ActivityContext.Parse(sent.ParentId!, null).TraceId.ShouldBe(trace);
    }

    [Fact]
    public async Task After_the_workers_last_try_the_document_could_not_be_read_with_the_reason_and_can_be_read_again()
    {
        // #52: the worker tried, dead-lettered the request and answered NotRead with a plain reason.
        var (document, tracked) = await Upload(Business, Sample("RETRIES"), "W9");
        var request = tracked.Sent.SingleMessage<IntakeRequested>();
        const string reason = "The Claude API was busy or could not be reached, even after several tries. Use Read again.";

        await Complete(Answer(request, IntakeOutcomes.NotRead, reason));
        // A redelivered answer changes nothing.
        await Complete(Answer(request, IntakeOutcomes.NotRead, reason));

        var unread = await Get(document.Id);
        unread.IntakeStatus.ShouldBe(VaultIntakeStatus.CouldNotRead);
        unread.IntakeNote.ShouldBe(reason);

        var (response, again) = await ReadAgain(document.Id, Business);
        response.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        again.Sent.SingleMessage<IntakeRequested>().RequestId.ShouldNotBe(request.RequestId);
        (await Get(document.Id)).IntakeStatus.ShouldBe(VaultIntakeStatus.Waiting);
    }

    [Fact]
    public async Task A_new_version_is_sent_with_a_link_to_that_version()
    {
        var (document, _) = await Upload(Business, Sample("COI 2026"), "CertificateOfInsurance");
        var v2 = Sample("COI 2027");

        HttpResponseMessage response = null!;
        var tracked = await Tracked(async () => response = await _client.PostAsync(
            $"/api/documents/vault/{document.Id}/versions?entityId={Business}", Form(v2, null, "coi-2027.pdf"), Ct));

        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        (await response.Content.ReadFromJsonAsync<VaultDocumentResponse>(Ct))!.IntakeStatus.ShouldBe(VaultIntakeStatus.Waiting);
        var request = tracked.Sent.SingleMessage<IntakeRequested>();
        request.FileName.ShouldBe("coi-2027.pdf");
        (await (await _client.GetAsync(request.ReadLink, Ct)).Content.ReadAsByteArrayAsync(Ct)).ShouldBe(v2);
    }

    [Fact]
    public async Task A_personal_id_is_never_sent_and_is_skipped()
    {
        var (document, tracked) = await Upload(Personal, Sample("PASSPORT"), "Passport");

        tracked.Sent.MessagesOf<IntakeRequested>().ShouldBeEmpty();
        document.IntakeStatus.ShouldBe(VaultIntakeStatus.Skipped);
        (await Get(document.Id, Personal)).IntakeStatus.ShouldBe(VaultIntakeStatus.Skipped);

        // Nor on Read again, nor through a link made for it anyway.
        var (response, again) = await ReadAgain(document.Id, Personal);
        response.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        again.Sent.MessagesOf<IntakeRequested>().ShouldBeEmpty();
        var (link, _) = factory.Services.GetRequiredService<VaultReadLinks>().Create("local", Personal, document.Id, 1);
        (await _client.GetAsync(link, Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);

        // And a new version of it is not sent either.
        var version = await Tracked(async () => (await _client.PostAsync($"/api/documents/vault/{document.Id}/versions?entityId={Personal}",
            Form(Sample("PASSPORT RENEWED"), null), Ct)).StatusCode.ShouldBe(HttpStatusCode.OK));
        version.Sent.MessagesOf<IntakeRequested>().ShouldBeEmpty();
    }

    [Fact]
    public async Task A_changed_borrowed_expired_or_other_tenants_link_is_refused()
    {
        var (document, tracked) = await Upload(Business, Sample("FORMATION"), "Formation");
        var (other, _) = await Upload(Business, Sample("GOOD STANDING"), "GoodStanding");
        var link = tracked.Sent.SingleMessage<IntakeRequested>().ReadLink!;
        var anonymous = factory.CreateClient();

        (await anonymous.GetAsync(link + "x", Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await anonymous.GetAsync($"/api/documents/vault/{document.Id}/read-file", Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        // A link is for one document only.
        var token = link[(link.IndexOf("?token=", StringComparison.Ordinal) + 7)..];
        (await anonymous.GetAsync($"/api/documents/vault/{other.Id}/read-file?token={token}", Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);

        var links = factory.Services.GetRequiredService<VaultReadLinks>();
        // Already run out when made: no waiting on the real clock.
        var (expired, expiresAt) = links.Create("local", Business, document.Id, 1, TimeSpan.FromMinutes(-1));
        expiresAt.ShouldBeLessThan(DateTimeOffset.UtcNow);
        (await anonymous.GetAsync(expired, Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        // A link made for another tenant finds nothing of this one; nor one for another entity or a version that is not there.
        (await anonymous.GetAsync(links.Create("someone-else", Business, document.Id, 1).Url, Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await anonymous.GetAsync(links.Create("local", Personal, document.Id, 1).Url, Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await anonymous.GetAsync(links.Create("local", Business, document.Id, 9).Url, Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);

        // A deleted document is no longer served.
        (await _client.DeleteAsync($"/api/documents/vault/{document.Id}?entityId={Business}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await anonymous.GetAsync(link, Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task A_run_out_link_is_sent_again_once_then_the_document_could_not_be_read()
    {
        var (document, tracked) = await Upload(Business, Sample("LICENSE"), "License");
        var first = tracked.Sent.SingleMessage<IntakeRequested>();

        var retried = await Complete(Answer(first, IntakeOutcomes.LinkExpired, "The file link ran out."));
        var second = retried.Sent.SingleMessage<IntakeRequested>();
        second.DocumentId.ShouldBe(document.Id);
        second.RequestId.ShouldNotBe(first.RequestId);
        (await Get(document.Id)).IntakeStatus.ShouldBe(VaultIntakeStatus.Waiting);

        var gaveUp = await Complete(Answer(second, IntakeOutcomes.LinkExpired, "The file link ran out."));
        gaveUp.Sent.MessagesOf<IntakeRequested>().ShouldBeEmpty();
        var read = await Get(document.Id);
        read.IntakeStatus.ShouldBe(VaultIntakeStatus.CouldNotRead);
        read.IntakeNote.ShouldBe(VaultIntake.LinkRanOut);

        // Read again by hand starts over, with its own retry.
        var (response, again) = await ReadAgain(document.Id, Business);
        response.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        var third = again.Sent.SingleMessage<IntakeRequested>();
        (await Complete(Answer(third, IntakeOutcomes.LinkExpired))).Sent.MessagesOf<IntakeRequested>().ShouldHaveSingleItem();
    }

    [Fact]
    public async Task What_was_read_is_kept_masked_with_its_suggested_deadlines_until_read_again()
    {
        var (document, tracked) = await Upload(Business, Sample("CONTRACT"), "Contract");
        var request = tracked.Sent.SingleMessage<IntakeRequested>();
        var end = new DateOnly(2027, 12, 31);

        // The suggestion may come before the classification (#50).
        await Complete(Suggested(request, 0, "Contract ends: Sample Client", end, "The contract's end date."));
        await Complete(new DocumentClassified(request.RequestId, request.TenantId, request.EntityId, request.DocumentId, IntakeDocumentKinds.Contract, 0.9,
            [new ExtractedField("clientName", "Sample Client", 0.95), new ExtractedField("endDate", "2027-12-31", 0.9),
             new ExtractedField("amountCents", "250000", 0.8), new ExtractedField("renewalTerms", "Account 123456789012 renews", 0.5)],
            1, DateTimeOffset.UtcNow));

        var read = await Get(document.Id);
        read.IntakeStatus.ShouldBe(VaultIntakeStatus.NeedsReview);
        read.IntakeKind.ShouldBe("Contract");
        read.IntakeKindConfidence.ShouldBe(0.9);
        read.IntakeFields.Select(f => (f.Name, f.Value)).ShouldBe([
            ("clientName", "Sample Client"), ("endDate", "2027-12-31"),
            // An amount stays a number of cents; any other long number is masked, even if the worker let one through.
            ("amountCents", "250000"), ("renewalTerms", "Account ••••••••9012 renews"),
        ]);
        read.IntakeDeadlines.ShouldHaveSingleItem().ShouldBe(new VaultSuggestedDeadline(
            VaultReview.SuggestionId(request.RequestId, 0), "Contract ends: Sample Client", end, "The contract's end date.", IntakeDeadlineKinds.Renewal));

        // Reading again starts from nothing.
        var (_, again) = await ReadAgain(document.Id, Business);
        again.Sent.SingleMessage<IntakeRequested>();
        var waiting = await Get(document.Id);
        waiting.IntakeKind.ShouldBeNull();
        waiting.IntakeFields.ShouldBeEmpty();
        waiting.IntakeDeadlines.ShouldBeEmpty();
    }

    [Fact]
    public async Task An_ssn_or_account_number_a_worker_let_through_is_stored_masked()
    {
        // #49: the API masks again before it stores anything read, so a worker bug cannot store a whole number. Made-up numbers.
        var (document, tracked) = await Upload(Business, Sample("OTHER"), "Other");
        var request = tracked.Sent.SingleMessage<IntakeRequested>();

        await Complete(new DocumentClassified(request.RequestId, request.TenantId, request.EntityId, request.DocumentId, IntakeDocumentKinds.Other, 0.9,
            [new ExtractedField("title", "Letter for SSN 000-45-6789", 0.9), new ExtractedField("renewalTerms", "Pay to account 000 1234 5678 90, routing 011000015", 0.9),
             new ExtractedField("ssnCents", "000456789", 0.9), new ExtractedField("totalCents", "000 45 6789", 0.9),
             new ExtractedField("invoiceNumber", "INV-2027-0042", 0.9), new ExtractedField("amountCents", "125000", 0.9)],
            1, DateTimeOffset.UtcNow, "License A0B1C2D3E4 seen"));
        await Complete(Suggested(request, 0, "Card 4111 - 1111 - 1111 - 1111 expires", new DateOnly(2027, 12, 31), "Tax ID 00-1234567 on file"));

        var read = await Get(document.Id);
        read.IntakeStatus.ShouldBe(VaultIntakeStatus.NeedsReview);
        read.IntakeFields.Select(f => (f.Name, f.Value)).ShouldBe([
            ("title", "Letter for SSN •••-••-6789"),
            ("renewalTerms", "Pay to account ••• •••• ••78 90, routing •••••0015"),
            ("ssnCents", "•••••6789"),
            ("totalCents", "••• •• 6789"),
            // Ordinary numbers are kept: an invoice number and a plain amount of cents.
            ("invoiceNumber", "INV-2027-0042"),
            ("amountCents", "125000"),
        ]);
        read.IntakeDeadlines.ShouldHaveSingleItem().ShouldBe(new VaultSuggestedDeadline(VaultReview.SuggestionId(request.RequestId, 0),
            "Card •••• - •••• - •••• - 1111 expires", new DateOnly(2027, 12, 31), "Tax ID ••-•••4567 on file", IntakeDeadlineKinds.Renewal));
        read.IntakeNote.ShouldBe("License A•B1C2D3E4 seen");
    }

    [Fact]
    public async Task A_document_that_looks_like_a_personal_id_keeps_nothing_read()
    {
        var (document, tracked) = await Upload(Personal, Sample("SCAN"), "Other");
        var request = tracked.Sent.SingleMessage<IntakeRequested>();

        // Even if a worker sent fields along, none is kept.
        await Complete(new IntakeCompleted(request.RequestId, request.TenantId, request.EntityId, request.DocumentId, IntakeDocumentKinds.GovernmentId,
            [new ExtractedField("number", "X1234567", 1)], [new SuggestedDeadline("Expires", new DateOnly(2030, 1, 1), "")],
            DateTimeOffset.UtcNow, IntakeOutcomes.LooksLikePersonalId, "This looks like a personal ID. Enter its expiry date yourself.", 0.97));

        var read = await Get(document.Id, Personal);
        read.IntakeStatus.ShouldBe(VaultIntakeStatus.Skipped);
        read.IntakeNote.ShouldBe("This looks like a personal ID. Enter its expiry date yourself.");
        // Late messages a worker should never send for it keep nothing either.
        await Complete(Suggested(request, 0, "Expires", new DateOnly(2030, 1, 1), ""));
        await Complete(Classified(request, 2));
        read = await Get(document.Id, Personal);
        read.IntakeStatus.ShouldBe(VaultIntakeStatus.Skipped);
        read.IntakeKind.ShouldBeNull();
        read.IntakeFields.ShouldBeEmpty();
        read.IntakeDeadlines.ShouldBeEmpty();
    }

    [Fact]
    public async Task Read_again_refuses_other_players_and_unknown_documents()
    {
        var (document, _) = await Upload(Business, Sample("OTHER"), "Other");

        (await _client.PostAsync($"/api/documents/vault/{document.Id}/read-again?entityId={Guid.NewGuid()}", null, Ct))
            .StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await _client.PostAsync($"/api/documents/vault/{Guid.NewGuid()}/read-again?entityId={Business}", null, Ct))
            .StatusCode.ShouldBe(HttpStatusCode.NotFound);
        // Another player's document, asked for under this one.
        (await _client.PostAsync($"/api/documents/vault/{document.Id}/read-again?entityId={Personal}", null, Ct))
            .StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task A_classification_as_a_government_id_keeps_nothing_and_drops_its_suggestions()
    {
        // The worker never sends this (it answers LooksLikePersonalId), but the API keeps nothing if one came.
        var (document, tracked) = await Upload(Personal, Sample("SCAN 2"), "Other");
        var request = tracked.Sent.SingleMessage<IntakeRequested>();

        await Complete(Suggested(request, 0, "Expires", new DateOnly(2030, 1, 1), ""));
        await Complete(new DocumentClassified(request.RequestId, request.TenantId, request.EntityId, request.DocumentId, IntakeDocumentKinds.GovernmentId, 0.97,
            [new ExtractedField("number", "X1234567", 1)], 1, DateTimeOffset.UtcNow));

        var read = await Get(document.Id, Personal);
        read.IntakeStatus.ShouldBe(VaultIntakeStatus.Skipped);
        read.IntakeNote.ShouldBe(VaultIntake.LooksLikePersonalId);
        read.IntakeKind.ShouldBeNull();
        read.IntakeFields.ShouldBeEmpty();
        read.IntakeDeadlines.ShouldBeEmpty();
        (await _client.GetFromJsonAsync<List<ReviewItemResponse>>($"/api/documents/review?entityId={Personal}", Ct))!
            .ShouldNotContain(i => i.DocumentId == document.Id);
    }
}
