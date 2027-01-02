using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using CoinOp.Clients;
using CoinOp.Contracts.Documents;
using CoinOp.Contracts.Intake;
using CoinOp.Deadlines;
using CoinOp.Documents;
using Microsoft.AspNetCore.Http;
using Wolverine;
using Wolverine.Tracking;

namespace CoinOp.Api.IntegrationTests;

// The review queue (#50). The worker is not running here: tests play its part by sending DocumentClassified and
// DeadlineSuggested. Confirming publishes DocumentDeadlineConfirmed (Levels makes deadlines) and ContractDocumentConfirmed
// (Worlds drafts a contract), tracked until every handler has run. Made-up names, files and dates only; the dates are far
// off so the account-wide sweeps of other tests never see them.
[Collection(ApiCollection.Name)]
public sealed class ReviewQueueTests(ApiFactory factory)
{
    private static readonly Guid Business = Guid.Parse("0b9f6a52-3c1d-4b8e-9a51-0c0f1e7d2a01");
    private static readonly Guid Personal = Guid.Parse("0b9f6a52-3c1d-4b8e-9a51-0c0f1e7d2a02");
    private static readonly DateOnly Start = new(2171, 3, 1);
    private static readonly DateOnly End = new(2172, 2, 28);
    private static readonly DateOnly Notice = new(2172, 1, 29);
    private CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly HttpClient _client = factory.CreateClient();

    /// <summary>A unique tag of letters only: a run of digits in a title would be masked, as any number read is.</summary>
    private static string Tag() => new(Guid.NewGuid().ToString("N")[..10].Select(c => char.IsAsciiDigit(c) ? (char)('g' + (c - '0')) : c).ToArray());

    private static readonly ContractDocumentBilling Retainer = new("Retainer", AmountCents: 250_000, Every: "Monthly", DueDay: 1);

    private Task<ITrackedSession> Tracked(Func<Task> action) =>
        factory.Host.TrackActivity().Timeout(TimeSpan.FromSeconds(30)).ExecuteAndWaitAsync((IMessageContext _) => action());

    /// <summary>Delivers <paramref name="message"/> as the worker (or a redelivery) would, and waits for every handler.</summary>
    private Task<ITrackedSession> Deliver(object message) =>
        factory.Host.TrackActivity().Timeout(TimeSpan.FromSeconds(30))
            .ExecuteAndWaitAsync((IMessageContext context) => context.PublishAsync(message).AsTask());

    private async Task<(VaultDocumentResponse Document, IntakeRequested Request)> Upload(Guid entity, string type, string title)
    {
        var form = new MultipartFormDataContent
        {
            { new StringContent(type), "type" },
            { new StringContent(title), "title" },
        };
        var file = new ByteArrayContent(Encoding.ASCII.GetBytes($"%PDF-1.7\n% SAMPLE {title} for Acme LLC\n%%EOF\n"));
        file.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        file.Headers.ContentDisposition = new ContentDispositionHeaderValue("form-data") { Name = "\"file\"", FileNameStar = "sample.pdf" };
        form.Add(file);
        VaultDocumentResponse document = null!;
        var tracked = await Tracked(async () =>
        {
            var response = await _client.PostAsync($"/api/documents/vault?entityId={entity}", form, Ct);
            response.StatusCode.ShouldBe(HttpStatusCode.Created, await response.Content.ReadAsStringAsync(Ct));
            document = (await response.Content.ReadFromJsonAsync<VaultDocumentResponse>(Ct))!;
        });
        return (document, tracked.Sent.SingleMessage<IntakeRequested>());
    }

    /// <summary>A contract the worker read: its fields, then its notice and end dates as suggestions.</summary>
    private async Task<(VaultDocumentResponse Document, IntakeRequested Request)> ReadContract(Guid entity, string client, string title)
    {
        var (document, request) = await Upload(entity, "Other", $"scan {title}");
        await Deliver(new DocumentClassified(request.RequestId, request.TenantId, request.EntityId, request.DocumentId, IntakeDocumentKinds.Contract, 0.92,
            [new ExtractedField("clientName", client, 0.95), new ExtractedField("title", title, 0.9), new ExtractedField("startDate", "2171-03-01", 0.9),
             new ExtractedField("endDate", "2172-02-28", 0.9), new ExtractedField("billingKind", "Retainer", 0.85), new ExtractedField("amountCents", "250000", 0.85)],
            2, DateTimeOffset.UtcNow));
        await Deliver(Suggestion(request, 0, $"Give notice: {title}", Notice));
        await Deliver(Suggestion(request, 1, $"Contract ends: {title}", End));
        return (document, request);
    }

    private static DeadlineSuggested Suggestion(IntakeRequested request, int index, string title, DateOnly dueOn, string kind = IntakeDeadlineKinds.Renewal) =>
        new(request.RequestId, request.TenantId, request.EntityId, request.DocumentId, index, IntakeDocumentKinds.Contract, title, dueOn,
            "As the contract states it.", kind, DateTimeOffset.UtcNow);

    private async Task<List<ReviewItemResponse>> Queue(Guid entity) =>
        (await _client.GetFromJsonAsync<List<ReviewItemResponse>>($"/api/documents/review?entityId={entity}", Ct))!;

    private async Task<(HttpResponseMessage Response, ITrackedSession Tracked)> Confirm(Guid id, Guid entity, ConfirmReviewRequest body)
    {
        HttpResponseMessage response = null!;
        var tracked = await Tracked(async () => response = await _client.PostAsJsonAsync($"/api/documents/review/{id}/confirm?entityId={entity}", body, Ct));
        return (response, tracked);
    }

    private async Task<List<DeadlineResponse>> DeadlinesFrom(Guid entity, Guid documentId)
    {
        var all = new List<DeadlineResponse>();
        foreach (var status in new[] { DeadlineStatus.Open, DeadlineStatus.Done, DeadlineStatus.Skipped })
            all.AddRange((await _client.GetFromJsonAsync<List<DeadlineResponse>>($"/api/deadlines?entityId={entity}&status={status}", Ct))!);
        return all.Where(d => d.SourceId == documentId.ToString()).OrderBy(d => d.DueDate).ToList();
    }

    private async Task<ClientResponse?> ClientNamed(Guid entity, string name) =>
        (await _client.GetFromJsonAsync<List<ClientResponse>>($"/api/clients?entityId={entity}", Ct))!.SingleOrDefault(c => c.Name == name);

    private async Task<List<ContractResponse>> ContractsOf(Guid entity, Guid clientId) =>
        (await _client.GetFromJsonAsync<List<ContractResponse>>($"/api/clients/{clientId}/contracts?entityId={entity}", Ct))!;

    private static ConfirmReviewRequest ContractConfirm(string title, string client, IEnumerable<ConfirmReviewDeadline> deadlines, Guid? clientId = null) =>
        new(IntakeDocumentKinds.Contract, title, null, Start, [.. deadlines],
            new ConfirmReviewContract(clientId, client, title, Start, End, Retainer));

    [Fact]
    public async Task A_read_contract_waits_in_the_queue_and_nothing_is_made_before_confirm()
    {
        var client = $"Sample Client {Tag()}";
        var title = $"Sample retainer {Tag()}";
        var (document, request) = await ReadContract(Business, client, title);

        var item = (await Queue(Business)).Single(i => i.DocumentId == document.Id);
        item.Kind.ShouldBe(IntakeDocumentKinds.Contract);
        item.KindConfidence.ShouldBe(0.92);
        item.Title.ShouldBe($"scan {title}");
        item.FileName.ShouldBe("sample.pdf");
        item.Fields.Select(f => f.Name).ShouldContain("clientName");
        item.Fields.Single(f => f.Name == "amountCents").Value.ShouldBe("250000");
        item.DeadlinesExpected.ShouldBe(2);
        item.Deadlines.Select(d => (d.Title, d.DueOn, d.Kind)).ShouldBe([
            ($"Give notice: {title}", Notice, IntakeDeadlineKinds.Renewal),
            ($"Contract ends: {title}", End, IntakeDeadlineKinds.Renewal),
        ]);
        item.Deadlines[0].Id.ShouldBe(VaultReview.SuggestionId(request.RequestId, 0));
        // Only that player's queue.
        (await Queue(Personal)).ShouldNotContain(i => i.DocumentId == document.Id);

        // Nothing is a record yet: no deadline, no client, no contract.
        (await DeadlinesFrom(Business, document.Id)).ShouldBeEmpty();
        (await ClientNamed(Business, client)).ShouldBeNull();

        // A redelivered suggestion is the same one, not a third.
        await Deliver(Suggestion(request, 1, $"Contract ends: {title}", End));
        (await Queue(Business)).Single(i => i.DocumentId == document.Id).Deadlines.Count.ShouldBe(2);
    }

    [Fact]
    public async Task Confirming_a_contract_files_it_adds_the_picked_deadlines_and_drafts_the_contract_under_a_new_client()
    {
        var client = $"Sample Client {Tag()}";
        var title = $"Sample retainer {Tag()}";
        var (document, request) = await ReadContract(Business, client, title);
        var item = (await Queue(Business)).Single(i => i.DocumentId == document.Id);

        // Only the end date is kept, with the title edited.
        var ends = item.Deadlines.Single(d => d.DueOn == End);
        var (response, tracked) = await Confirm(document.Id, Business,
            ContractConfirm(title, client, [new ConfirmReviewDeadline(ends.Id, $"Renew or wrap up {title}", End)]));

        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        var confirmed = (await response.Content.ReadFromJsonAsync<ReviewConfirmedResponse>(Ct))!;
        confirmed.DeadlinesSent.ShouldBe(1);
        confirmed.ContractDrafted.ShouldBeTrue();
        var filed = confirmed.Document.ShouldNotBeNull();
        filed.IntakeStatus.ShouldBe(VaultIntakeStatus.Filed);
        filed.Type.ShouldBe(VaultDocumentType.Contract);
        filed.Title.ShouldBe(title);
        filed.DocumentDate.ShouldBe(Start);
        filed.IntakeDeadlines.ShouldBeEmpty();
        (await Queue(Business)).ShouldNotContain(i => i.DocumentId == document.Id);

        // Levels: one deadline, from Inventory, of the suggestion's kind, with the owner's title.
        var sent = tracked.Sent.MessagesOf<DocumentDeadlineConfirmed>().ShouldHaveSingleItem();
        sent.SuggestionId.ShouldBe(ends.Id);
        var deadline = (await DeadlinesFrom(Business, document.Id)).ShouldHaveSingleItem();
        deadline.Title.ShouldBe($"Renew or wrap up {title}");
        deadline.DueDate.ShouldBe(End);
        deadline.Kind.ShouldBe(DeadlineKind.Renewal);
        deadline.SourceModule.ShouldBe("Documents");
        deadline.Notes.ShouldBe("As the contract states it.");
        (await DeadlinesFrom(Personal, document.Id)).ShouldBeEmpty();

        // Worlds: a draft, never signed, under a new client of that name, with the terms filled in.
        var drafted = tracked.Sent.MessagesOf<ContractDocumentConfirmed>().ShouldHaveSingleItem();
        drafted.DocumentId.ShouldBe(document.Id);
        var newClient = (await ClientNamed(Business, client)).ShouldNotBeNull();
        newClient.DraftContracts.ShouldBe(1);
        var contract = (await ContractsOf(Business, newClient.Id)).ShouldHaveSingleItem();
        contract.Id.ShouldBe(drafted.ContractId);
        contract.Status.ShouldBe(ContractStatus.Draft);
        contract.SignedOn.ShouldBeNull();
        contract.Title.ShouldBe(title);
        contract.StartDate.ShouldBe(Start);
        contract.EndDate.ShouldBe(End);
        contract.Terms.ShouldBe(BillingTerms.Retainer(250_000, RetainerPeriod.Monthly, 1));

        // Confirmed once: a second confirm is refused.
        var (again, nothing) = await Confirm(document.Id, Business, ContractConfirm(title, client, []));
        again.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        nothing.Sent.MessagesOf<ContractDocumentConfirmed>().ShouldBeEmpty();

        // Redelivered events add nothing; a deadline deleted since is not made again.
        await Deliver(sent);
        await Deliver(drafted);
        (await DeadlinesFrom(Business, document.Id)).ShouldHaveSingleItem().Id.ShouldBe(deadline.Id);
        (await ContractsOf(Business, newClient.Id)).ShouldHaveSingleItem();
        (await _client.GetFromJsonAsync<List<ClientResponse>>($"/api/clients?entityId={Business}", Ct))!.Count(c => c.Name == client).ShouldBe(1);
        (await _client.DeleteAsync($"/api/deadlines/{deadline.Id}?entityId={Business}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        await Deliver(sent);
        (await DeadlinesFrom(Business, document.Id)).ShouldBeEmpty();

        // And late worker messages for the same request change nothing now it is filed.
        await Deliver(Suggestion(request, 0, $"Give notice: {title}", Notice));
        await Deliver(new DocumentClassified(request.RequestId, request.TenantId, request.EntityId, request.DocumentId, IntakeDocumentKinds.Other, 0.5,
            [new ExtractedField("title", "x", 1)], 0, DateTimeOffset.UtcNow));
        var list = (await _client.GetFromJsonAsync<List<VaultDocumentResponse>>($"/api/documents/vault?entityId={Business}", Ct))!;
        list.Single(d => d.Id == document.Id).IntakeStatus.ShouldBe(VaultIntakeStatus.Filed);
        (await Queue(Business)).ShouldNotContain(i => i.DocumentId == document.Id);
    }

    [Fact]
    public async Task A_contract_goes_under_the_client_of_that_name_or_the_one_picked()
    {
        var name = $"Sample Client {Tag()}";
        var created = await _client.PostAsJsonAsync($"/api/clients?entityId={Business}", new ClientDetails(name, null, null), Ct);
        created.StatusCode.ShouldBe(HttpStatusCode.Created);
        var existing = (await created.Content.ReadFromJsonAsync<ClientResponse>(Ct))!;

        // The same name in other letters: that client, no new one.
        var title = $"Sample hourly {Tag()}";
        var (byName, _) = await ReadContract(Business, name.ToUpperInvariant(), title);
        var (response, _) = await Confirm(byName.Id, Business, ContractConfirm(title, name.ToUpperInvariant(), []));
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        (await ContractsOf(Business, existing.Id)).ShouldContain(c => c.Title == title && c.Status == ContractStatus.Draft);
        (await _client.GetFromJsonAsync<List<ClientResponse>>($"/api/clients?entityId={Business}", Ct))!
            .Count(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase)).ShouldBe(1);

        // Picked in the form: that client, whatever name was read.
        var picked = $"Sample picked {Tag()}";
        var (byId, _) = await ReadContract(Business, "Some other name", picked);
        (await Confirm(byId.Id, Business, ContractConfirm(picked, "Some other name", [], existing.Id))).Response.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await ContractsOf(Business, existing.Id)).ShouldContain(c => c.Title == picked);
        (await ClientNamed(Business, "Some other name")).ShouldBeNull();

        // A client of another player is not picked: a new one of that name is made instead.
        var otherName = $"Sample personal {Tag()}";
        var (personal, _) = await ReadContract(Personal, otherName, picked);
        (await Confirm(personal.Id, Personal, ContractConfirm(picked, otherName, [], existing.Id))).Response.StatusCode.ShouldBe(HttpStatusCode.OK);
        var made = (await ClientNamed(Personal, otherName)).ShouldNotBeNull();
        (await ContractsOf(Personal, made.Id)).ShouldHaveSingleItem().Title.ShouldBe(picked);
    }

    [Fact]
    public async Task Changing_the_kind_files_it_as_that_kind_with_no_contract()
    {
        var (document, request) = await Upload(Business, "Other", $"Sample scan {Tag()}");
        await Deliver(new DocumentClassified(request.RequestId, request.TenantId, request.EntityId, request.DocumentId, IntakeDocumentKinds.Other, 0.4,
            [new ExtractedField("title", "Sample certificate", 0.6), new ExtractedField("expiryDate", "2173-06-30", 0.6)], 1, DateTimeOffset.UtcNow));
        await Deliver(Suggestion(request, 0, "Expires: Sample certificate", new DateOnly(2173, 6, 30)));
        var suggestion = (await Queue(Business)).Single(i => i.DocumentId == document.Id).Deadlines.ShouldHaveSingleItem();

        var (response, tracked) = await Confirm(document.Id, Business, new ConfirmReviewRequest(IntakeDocumentKinds.CertificateOfInsurance,
            "Sample certificate of insurance", new DateOnly(2173, 6, 30), null, [new ConfirmReviewDeadline(suggestion.Id, suggestion.Title, suggestion.DueOn)],
            // Ignored for anything but a contract.
            new ConfirmReviewContract(null, "Sample Client", "x", Start, null, Retainer)));

        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        var filed = (await response.Content.ReadFromJsonAsync<ReviewConfirmedResponse>(Ct))!.Document!;
        filed.Type.ShouldBe(VaultDocumentType.CertificateOfInsurance);
        filed.IntakeKind.ShouldBe(IntakeDocumentKinds.CertificateOfInsurance);
        filed.ExpiresOn.ShouldBe(new DateOnly(2173, 6, 30));
        tracked.Sent.MessagesOf<ContractDocumentConfirmed>().ShouldBeEmpty();
        (await DeadlinesFrom(Business, document.Id)).ShouldHaveSingleItem().Title.ShouldBe("Expires: Sample certificate");
    }

    [Fact]
    public async Task A_statement_keeps_its_ending_balance_and_is_filed_with_its_date_and_no_deadline()
    {
        var (document, request) = await Upload(Business, "Other", $"Sample scan {Tag()}");
        await Deliver(new DocumentClassified(request.RequestId, request.TenantId, request.EntityId, request.DocumentId, IntakeDocumentKinds.BankStatement, 0.9,
            [new ExtractedField("issuer", "Sample Bank", 0.9), new ExtractedField("periodStart", "2026-11-01", 0.9),
             new ExtractedField("periodEnd", "2026-11-30", 0.9), new ExtractedField("closingBalanceCents", "883125", 0.85)],
            0, DateTimeOffset.UtcNow, "This looks like a bank statement. Import it under Coins to read its rows."));

        var item = (await Queue(Business)).Single(i => i.DocumentId == document.Id);
        item.Kind.ShouldBe(IntakeDocumentKinds.BankStatement);
        // An amount is a number of cents, not an account number: it is kept as it is.
        item.Fields.Single(f => f.Name == "closingBalanceCents").Value.ShouldBe("883125");
        item.Deadlines.ShouldBeEmpty();

        var (response, tracked) = await Confirm(document.Id, Business, new ConfirmReviewRequest(IntakeDocumentKinds.BankStatement,
            "Statement Sample Bank November 2026", null, new DateOnly(2026, 11, 30), [], null));

        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        var filed = (await response.Content.ReadFromJsonAsync<ReviewConfirmedResponse>(Ct))!.Document!;
        filed.Type.ShouldBe(VaultDocumentType.Other);
        filed.IntakeStatus.ShouldBe(VaultIntakeStatus.Filed);
        filed.IntakeKind.ShouldBe(IntakeDocumentKinds.BankStatement);
        filed.DocumentDate.ShouldBe(new DateOnly(2026, 11, 30));
        filed.IntakeFields.Single(f => f.Name == "closingBalanceCents").Value.ShouldBe("883125");
        tracked.Sent.MessagesOf<DocumentDeadlineConfirmed>().ShouldBeEmpty();
        tracked.Sent.MessagesOf<ContractDocumentConfirmed>().ShouldBeEmpty();
    }

    [Fact]
    public async Task Rejecting_files_nothing_and_takes_it_out_of_the_queue()
    {
        var title = $"Sample retainer {Tag()}";
        var client = $"Sample Client {Tag()}";
        var (document, _) = await ReadContract(Business, client, title);

        HttpResponseMessage response = null!;
        var tracked = await Tracked(async () => response = await _client.PostAsync($"/api/documents/review/{document.Id}/reject?entityId={Business}", null, Ct));

        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        var rejected = (await response.Content.ReadFromJsonAsync<VaultDocumentResponse>(Ct))!;
        rejected.IntakeStatus.ShouldBe(VaultIntakeStatus.Rejected);
        rejected.IntakeFields.ShouldBeEmpty();
        rejected.IntakeKind.ShouldBeNull();
        // The document itself stays as it was uploaded.
        rejected.Type.ShouldBe(VaultDocumentType.Other);
        rejected.Title.ShouldBe($"scan {title}");
        tracked.Sent.MessagesOf<DocumentDeadlineConfirmed>().ShouldBeEmpty();
        tracked.Sent.MessagesOf<ContractDocumentConfirmed>().ShouldBeEmpty();
        (await Queue(Business)).ShouldNotContain(i => i.DocumentId == document.Id);
        (await DeadlinesFrom(Business, document.Id)).ShouldBeEmpty();
        (await ClientNamed(Business, client)).ShouldBeNull();

        // Nothing left to confirm or reject.
        (await Confirm(document.Id, Business, ContractConfirm(title, client, []))).Response.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await _client.PostAsync($"/api/documents/review/{document.Id}/reject?entityId={Business}", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.Conflict);

        // Read again puts it back in the queue once the worker answers.
        HttpResponseMessage readAgain = null!;
        var again = await Tracked(async () => readAgain = await _client.PostAsync($"/api/documents/vault/{document.Id}/read-again?entityId={Business}", null, Ct));
        readAgain.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        var fresh = again.Sent.SingleMessage<IntakeRequested>();
        await Deliver(new DocumentClassified(fresh.RequestId, fresh.TenantId, fresh.EntityId, fresh.DocumentId, IntakeDocumentKinds.Other, 0.5,
            [new ExtractedField("title", "Sample", 1)], 0, DateTimeOffset.UtcNow));
        (await Queue(Business)).ShouldContain(i => i.DocumentId == document.Id && i.Deadlines.Count == 0);
    }

    [Fact]
    public async Task A_bad_confirmation_is_a_validation_problem_and_files_nothing()
    {
        var title = $"Sample retainer {Tag()}";
        var (document, _) = await ReadContract(Business, "Sample Client", title);
        var item = (await Queue(Business)).Single(i => i.DocumentId == document.Id);

        async Task<IDictionary<string, string[]>> Problems(ConfirmReviewRequest body)
        {
            var (response, tracked) = await Confirm(document.Id, Business, body);
            response.StatusCode.ShouldBe(HttpStatusCode.BadRequest, await response.Content.ReadAsStringAsync(Ct));
            tracked.Sent.MessagesOf<DocumentDeadlineConfirmed>().ShouldBeEmpty();
            return (await response.Content.ReadFromJsonAsync<HttpValidationProblemDetails>(Ct))!.Errors;
        }

        (await Problems(ContractConfirm(title, "Sample Client", []) with { Kind = IntakeDocumentKinds.GovernmentId })).Keys.ShouldContain("kind");
        (await Problems(ContractConfirm(title, "Sample Client", []) with { Kind = "Spaceship" })).Keys.ShouldContain("kind");
        (await Problems(ContractConfirm(" ", "Sample Client", []))).Keys.ShouldContain("title");
        (await Problems(ContractConfirm(title, "Sample Client", []) with { Contract = null })).Keys.ShouldContain("contract");
        (await Problems(ContractConfirm(title, " ", []))).Keys.ShouldContain("contract.clientName");
        var noRate = ContractConfirm(title, "Sample Client", []);
        (await Problems(noRate with { Contract = noRate.Contract! with { Billing = new ContractDocumentBilling("Hourly", Cadence: "Monthly") } }))
            .Keys.ShouldContain("contract.billing.hourlyRateCents");
        (await Problems(noRate with { Contract = noRate.Contract! with { EndDate = Start.AddDays(-1) } })).Keys.ShouldContain("contract.endDate");
        (await Problems(ContractConfirm(title, "Sample Client", [new ConfirmReviewDeadline(Guid.NewGuid(), "x", End)]))).Keys.ShouldContain("deadlines");
        var first = item.Deadlines[0];
        (await Problems(ContractConfirm(title, "Sample Client", [new ConfirmReviewDeadline(first.Id, "x", End), new ConfirmReviewDeadline(first.Id, "y", End)])))
            .Keys.ShouldContain("deadlines");
        (await Problems(ContractConfirm(title, "Sample Client", [new ConfirmReviewDeadline(first.Id, " ", End)]))).Keys.ShouldContain("deadlines");

        (await Queue(Business)).ShouldContain(i => i.DocumentId == document.Id);
        (await DeadlinesFrom(Business, document.Id)).ShouldBeEmpty();
    }

    [Fact]
    public async Task The_queue_refuses_other_players_and_unknown_documents()
    {
        var (document, _) = await ReadContract(Business, "Sample Client", $"Sample retainer {Tag()}");
        var body = ContractConfirm("Sample", "Sample Client", []);

        // A player not on the account: 403.
        (await _client.GetAsync($"/api/documents/review?entityId={Guid.NewGuid()}", Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await _client.PostAsJsonAsync($"/api/documents/review/{document.Id}/confirm?entityId={Guid.NewGuid()}", body, Ct))
            .StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await _client.PostAsync($"/api/documents/review/{document.Id}/reject?entityId={Guid.NewGuid()}", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);

        // A document that is not there, or not this player's: 404.
        (await _client.PostAsJsonAsync($"/api/documents/review/{Guid.NewGuid()}/confirm?entityId={Business}", body, Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await _client.PostAsync($"/api/documents/review/{Guid.NewGuid()}/reject?entityId={Business}", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await _client.PostAsJsonAsync($"/api/documents/review/{document.Id}/confirm?entityId={Personal}", body, Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await _client.PostAsync($"/api/documents/review/{document.Id}/reject?entityId={Personal}", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);

        // A document that was never read is not in the queue.
        var (unread, _) = await Upload(Business, "Other", $"Sample unread {Tag()}");
        (await Confirm(unread.Id, Business, body with { Kind = IntakeDocumentKinds.Other })).Response.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await Queue(Business)).ShouldNotContain(i => i.DocumentId == unread.Id);
    }

    [Fact]
    public async Task A_suggestion_for_an_older_request_or_another_player_is_not_kept()
    {
        var (document, request) = await Upload(Business, "Other", $"Sample scan {Tag()}");
        await Deliver(Suggestion(request with { RequestId = Guid.NewGuid() }, 0, "Older", End));
        await Deliver(Suggestion(request with { EntityId = Personal }, 1, "Wrong player", End));
        await Deliver(Suggestion(request, 99, "Too many", End));
        await Deliver(new DocumentClassified(request.RequestId, request.TenantId, request.EntityId, request.DocumentId, IntakeDocumentKinds.Other, 0.5,
            [new ExtractedField("title", "Sample", 1)], 3, DateTimeOffset.UtcNow));

        var item = (await Queue(Business)).Single(i => i.DocumentId == document.Id);
        item.Deadlines.ShouldBeEmpty();
        item.DeadlinesExpected.ShouldBe(3);
    }
}
