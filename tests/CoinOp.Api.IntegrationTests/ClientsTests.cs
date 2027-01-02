using System.Net;
using System.Net.Http.Json;
using System.Text.RegularExpressions;
using CoinOp.Clients;
using CoinOp.Contracts.Clients;
using CoinOp.Contracts.Documents;
using CoinOp.Deadlines;
using CoinOp.Contracts.Ledger;
using Marten;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Wolverine;
using Wolverine.Tracking;

namespace CoinOp.Api.IntegrationTests;

// Worlds (#38): clients per entity, and each contract as its own event stream. Made-up client names only.
[Collection(ApiCollection.Name)]
public sealed class ClientsTests(ApiFactory factory)
{
    private static readonly Guid Business = Guid.Parse("0b9f6a52-3c1d-4b8e-9a51-0c0f1e7d2a01");
    private static readonly Guid Personal = Guid.Parse("0b9f6a52-3c1d-4b8e-9a51-0c0f1e7d2a02");
    private CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly HttpClient _client = factory.CreateClient();

    private static readonly BillingTerms Retainer = BillingTerms.Retainer(250_000, RetainerPeriod.Monthly, 1);

    private static string Tag() => Guid.NewGuid().ToString("N")[..8];

    private async Task<ClientResponse> CreateClient(Guid entityId, string name, params string[] payers)
    {
        var response = await _client.PostAsJsonAsync($"/api/clients?entityId={entityId}", new ClientDetails(name, [.. payers], null), Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.Created);
        return (await response.Content.ReadFromJsonAsync<ClientResponse>(Ct))!;
    }

    private async Task<ContractResponse> Draft(ClientResponse client, string title, DateOnly start, DateOnly? end, BillingTerms terms)
    {
        var response = await _client.PostAsJsonAsync($"/api/clients/{client.Id}/contracts?entityId={client.EntityId}",
            new DraftContractRequest(title, start, end, terms), Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.Created);
        return (await response.Content.ReadFromJsonAsync<ContractResponse>(Ct))!;
    }

    private Task<HttpResponseMessage> Post(ContractResponse c, string action, object body, Guid? entityId = null) =>
        _client.PostAsJsonAsync($"/api/clients/contracts/{c.Id}/{action}?entityId={entityId ?? c.EntityId}", body, Ct);

    private async Task<ContractResponse> Ok(ContractResponse c, string action, object body)
    {
        var response = await Post(c, action, body);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        return (await response.Content.ReadFromJsonAsync<ContractResponse>(Ct))!;
    }

    private async Task<string> Conflict(ContractResponse c, string action, object body)
    {
        var response = await Post(c, action, body);
        response.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        return (await response.Content.ReadFromJsonAsync<ProblemDetails>(Ct))!.Title!;
    }

    [Fact]
    public async Task Adds_clients_per_entity_with_payer_names_and_edits_them()
    {
        var tag = Tag();
        var business = await CreateClient(Business, $"Sample Client {tag}", " SAMPLE CLIENT INC ", "sample client inc", "", "SMPL CLNT");
        var personal = await CreateClient(Personal, $"Sample Client Two {tag}");

        business.PayerNames.ShouldBe(["SAMPLE CLIENT INC", "SMPL CLNT"]);
        business.ActiveContracts.ShouldBe(0);
        business.EntityId.ShouldBe(Business);

        var list = (await _client.GetFromJsonAsync<List<ClientResponse>>($"/api/clients?entityId={Business}", Ct))!;
        list.ShouldContain(c => c.Id == business.Id);
        list.ShouldNotContain(c => c.Id == personal.Id);

        var response = await _client.PutAsJsonAsync($"/api/clients/{business.Id}?entityId={Business}",
            new ClientDetails($"  Sample Client Renamed {tag} ", ["SAMPLE CLIENT LLC"], "  Pays by ACH  "), Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        var edited = (await response.Content.ReadFromJsonAsync<ClientResponse>(Ct))!;
        edited.Name.ShouldBe($"Sample Client Renamed {tag}");
        edited.PayerNames.ShouldBe(["SAMPLE CLIENT LLC"]);
        edited.ContactNotes.ShouldBe("Pays by ACH");

        var fetched = await _client.GetFromJsonAsync<ClientResponse>($"/api/clients/{business.Id}?entityId={Business}", Ct);
        fetched!.Name.ShouldBe(edited.Name);

        (await _client.DeleteAsync($"/api/clients/{business.Id}?entityId={Business}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await _client.GetAsync($"/api/clients/{business.Id}?entityId={Business}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await _client.DeleteAsync($"/api/clients/{personal.Id}?entityId={Personal}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task A_payer_name_belongs_to_one_client_of_the_entity()
    {
        var tag = Tag();
        var first = await CreateClient(Business, $"Sample Client {tag}", $"PAYER {tag}");

        var response = await _client.PostAsJsonAsync($"/api/clients?entityId={Business}",
            new ClientDetails($"Sample Client Two {tag}", [$"payer {tag}"], null), Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await response.Content.ReadFromJsonAsync<ValidationProblemDetails>(Ct))!.Errors.Keys.ShouldBe(["payerNames"]);

        // Another entity may use it, and the client itself keeps it through an edit.
        var other = await CreateClient(Personal, $"Sample Client Two {tag}", $"PAYER {tag}");
        (await _client.PutAsJsonAsync($"/api/clients/{first.Id}?entityId={Business}",
            new ClientDetails(first.Name, [$"PAYER {tag}"], "edited"), Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);

        await _client.DeleteAsync($"/api/clients/{first.Id}?entityId={Business}", Ct);
        await _client.DeleteAsync($"/api/clients/{other.Id}?entityId={Personal}", Ct);
    }

    [Fact]
    public async Task Clients_saved_at_the_same_moment_still_get_a_payer_name_only_once()
    {
        var tag = Tag();
        var responses = await Task.WhenAll(Enumerable.Range(1, 6).Select(i => _client.PostAsJsonAsync(
            $"/api/clients?entityId={Business}", new ClientDetails($"Sample Client {tag} {i}", [$"SAME PAYER {tag}"], null), Ct)));

        responses.Count(r => r.StatusCode == HttpStatusCode.Created).ShouldBe(1);
        responses.Count(r => r.StatusCode == HttpStatusCode.BadRequest).ShouldBe(5);

        var created = await responses.Single(r => r.StatusCode == HttpStatusCode.Created).Content.ReadFromJsonAsync<ClientResponse>(Ct);
        await _client.DeleteAsync($"/api/clients/{created!.Id}?entityId={Business}", Ct);
    }

    [Fact]
    public async Task Creates_and_edits_racing_for_one_payer_name_let_only_one_client_have_it()
    {
        var tag = Tag();
        var existing = await Task.WhenAll(Enumerable.Range(1, 4).Select(i => CreateClient(Business, $"Sample Client {tag} edit {i}")));
        // Creates and edits at the same moment, the name written with different case: one wins, the rest are refused.
        var creates = Enumerable.Range(1, 8).Select(i => _client.PostAsJsonAsync($"/api/clients?entityId={Business}",
            new ClientDetails($"Sample Client {tag} new {i}", [i % 2 == 0 ? $"race payer {tag}" : $"RACE PAYER {tag}"], null), Ct));
        var edits = existing.Select(c => _client.PutAsJsonAsync($"/api/clients/{c.Id}?entityId={Business}",
            new ClientDetails(c.Name, [$"Race Payer {tag}"], null), Ct));
        var responses = await Task.WhenAll(creates.Concat(edits));

        responses.Count(r => r.IsSuccessStatusCode).ShouldBe(1);
        responses.Count(r => r.StatusCode == HttpStatusCode.BadRequest).ShouldBe(responses.Length - 1);
        var all = (await _client.GetFromJsonAsync<List<ClientResponse>>($"/api/clients?entityId={Business}", Ct))!;
        all.Count(c => c.PayerNames.Contains($"RACE PAYER {tag}", StringComparer.OrdinalIgnoreCase)).ShouldBe(1);

        foreach (var c in all.Where(c => c.Name.StartsWith($"Sample Client {tag}", StringComparison.Ordinal)))
            await _client.DeleteAsync($"/api/clients/{c.Id}?entityId={Business}", Ct);
    }

    [Fact]
    public async Task A_contract_goes_from_draft_through_signed_rate_change_and_renewal_to_ended()
    {
        var client = await CreateClient(Business, $"Sample Client {Tag()}");
        var start = new DateOnly(2027, 1, 1);
        var drafted = await Draft(client, "  Monthly retainer ", start, new DateOnly(2027, 12, 31),
            Retainer with { HourlyRateCents = 999, Cadence = InvoiceCadence.BiWeekly });

        drafted.Status.ShouldBe(ContractStatus.Draft);
        drafted.Title.ShouldBe("Monthly retainer");
        drafted.ClientId.ShouldBe(client.Id);
        // Only the retainer's fields are kept.
        drafted.Terms.ShouldBe(Retainer);
        drafted.PeriodEstimateCents.ShouldBe(250_000);
        drafted.History.Select(h => h.Change).ShouldBe([ContractChange.Drafted]);

        var signed = await Ok(drafted, "sign", new SignContractRequest(new DateOnly(2026, 12, 20)));
        signed.Status.ShouldBe(ContractStatus.Active);
        signed.SignedOn.ShouldBe(new DateOnly(2026, 12, 20));

        var raise = BillingTerms.Retainer(300_000, RetainerPeriod.Monthly, 15);
        var changed = await Ok(signed, "rate", new ChangeRateRequest(new DateOnly(2027, 7, 1), raise));
        changed.Terms.ShouldBe(raise);
        changed.Rates.Select(r => r.From).ShouldBe([start, new DateOnly(2027, 7, 1)]);
        changed.Rates[0].Terms.ShouldBe(Retainer);

        var hourly = BillingTerms.Hourly(15_000, InvoiceCadence.Monthly, 20);
        var renewed = await Ok(changed, "renew", new RenewContractRequest(new DateOnly(2028, 12, 31), hourly));
        renewed.EndDate.ShouldBe(new DateOnly(2028, 12, 31));
        renewed.Terms.ShouldBe(hourly);
        renewed.PeriodEstimateCents.ShouldBe(300_000);
        renewed.Rates.Select(r => r.From).ShouldBe([start, new DateOnly(2027, 7, 1), new DateOnly(2028, 1, 1)]);

        var ended = await Ok(renewed, "end", new EndContractRequest(new DateOnly(2028, 6, 30), "  Project wrapped up "));
        ended.Status.ShouldBe(ContractStatus.Ended);
        ended.EndedOn.ShouldBe(new DateOnly(2028, 6, 30));
        ended.EndReason.ShouldBe("Project wrapped up");
        ended.History.Select(h => h.Change).ShouldBe(
            [ContractChange.Drafted, ContractChange.Signed, ContractChange.RateChanged, ContractChange.Renewed, ContractChange.Ended]);
        ended.History.Select(h => h.On).ShouldBe(
            [start, new DateOnly(2026, 12, 20), new DateOnly(2027, 7, 1), new DateOnly(2028, 12, 31), new DateOnly(2028, 6, 30)]);
        ended.History[^1].Note.ShouldBe("Project wrapped up");

        // The read model is what was stored with the events, and so are the events themselves.
        var fetched = await _client.GetFromJsonAsync<ContractResponse>($"/api/clients/contracts/{drafted.Id}?entityId={Business}", Ct);
        fetched!.History.Count.ShouldBe(5);
        await using (var session = factory.Services.GetRequiredService<IClientsStore>().QuerySession("local"))
        {
            var events = await session.Events.FetchStreamAsync(drafted.Id, token: Ct);
            events.Select(e => e.Data.GetType()).ShouldBe(
                [typeof(ContractDrafted), typeof(ContractSigned), typeof(RateChanged), typeof(ContractRenewed), typeof(ContractEnded)]);
        }

        // Ended is final.
        (await Conflict(ended, "sign", new SignContractRequest(new DateOnly(2028, 7, 1)))).ShouldContain("ended");
        await Conflict(ended, "rate", new ChangeRateRequest(new DateOnly(2028, 7, 1), raise));
        await Conflict(ended, "renew", new RenewContractRequest(new DateOnly(2029, 12, 31), null));
        (await Conflict(ended, "end", new EndContractRequest(new DateOnly(2028, 7, 1), "Again"))).ShouldContain("already ended");

        var listed = await _client.GetFromJsonAsync<List<ContractResponse>>($"/api/clients/{client.Id}/contracts?entityId={Business}", Ct);
        listed!.Select(c => c.Id).ShouldBe([drafted.Id]);

        // A client with contracts stays.
        (await _client.DeleteAsync($"/api/clients/{client.Id}?entityId={Business}", Ct)).StatusCode.ShouldBe(HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task Refuses_transitions_the_rules_do_not_allow()
    {
        var client = await CreateClient(Business, $"Sample Client {Tag()}");
        var openEnded = await Draft(client, "Open ended", new DateOnly(2027, 1, 1), null, Retainer);

        // A draft can't be renewed; its terms can change before it is signed.
        (await Conflict(openEnded, "renew", new RenewContractRequest(new DateOnly(2028, 1, 1), null))).ShouldContain("Sign it first");
        var revised = await Ok(openEnded, "rate", new ChangeRateRequest(new DateOnly(2027, 1, 1), BillingTerms.Retainer(1_000, RetainerPeriod.Quarterly, 31)));
        revised.Rates.Count.ShouldBe(1);
        revised.Terms.Every.ShouldBe(RetainerPeriod.Quarterly);

        var signed = await Ok(revised, "sign", new SignContractRequest(new DateOnly(2027, 1, 1)));
        (await Conflict(signed, "sign", new SignContractRequest(new DateOnly(2027, 1, 2)))).ShouldContain("already signed");
        (await Conflict(signed, "renew", new RenewContractRequest(new DateOnly(2028, 1, 1), null))).ShouldContain("no end date");

        // A draft can be ended without being signed.
        var abandoned = await Draft(client, "Never signed", new DateOnly(2027, 3, 1), new DateOnly(2027, 6, 30), Retainer);
        var ended = await Ok(abandoned, "end", new EndContractRequest(new DateOnly(2027, 2, 1), "Declined"));
        ended.Status.ShouldBe(ContractStatus.Ended);
        ended.SignedOn.ShouldBeNull();
    }

    [Fact]
    public async Task Rejects_bad_input_with_a_validation_problem()
    {
        var client = await CreateClient(Business, $"Sample Client {Tag()}");

        var response = await _client.PostAsJsonAsync($"/api/clients/{client.Id}/contracts?entityId={Business}",
            new DraftContractRequest(" ", new DateOnly(2027, 5, 1), new DateOnly(2027, 4, 1), new BillingTerms(BillingKind.Retainer, AmountCents: 0, DueDay: 32)), Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await response.Content.ReadFromJsonAsync<ValidationProblemDetails>(Ct))!.Errors.Keys.ShouldBe(
            ["title", "endDate", "terms.amountCents", "terms.every", "terms.dueDay"], ignoreOrder: true);

        response = await _client.PostAsJsonAsync($"/api/clients/{client.Id}/contracts?entityId={Business}",
            new DraftContractRequest("Hourly", new DateOnly(2027, 5, 1), null, new BillingTerms(BillingKind.Hourly, ExpectedHours: 0)), Ct);
        (await response.Content.ReadFromJsonAsync<ValidationProblemDetails>(Ct))!.Errors.Keys.ShouldBe(
            ["terms.hourlyRateCents", "terms.cadence", "terms.expectedHours"], ignoreOrder: true);

        response = await _client.PostAsJsonAsync($"/api/clients/{client.Id}/contracts?entityId={Business}",
            new DraftContractRequest("Milestones", new DateOnly(2027, 5, 1), null, BillingTerms.ByMilestone()), Ct);
        (await response.Content.ReadFromJsonAsync<ValidationProblemDetails>(Ct))!.Errors.Keys.ShouldBe(["terms.milestones"]);

        var contract = await Draft(client, "Valid", new DateOnly(2027, 5, 1), new DateOnly(2027, 12, 31), Retainer);
        // New terms never start before the contract or after its end.
        (await Post(contract, "rate", new ChangeRateRequest(new DateOnly(2027, 4, 30), Retainer))).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await Post(contract, "rate", new ChangeRateRequest(new DateOnly(2028, 1, 1), Retainer))).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        var signed = await Ok(contract, "sign", new SignContractRequest(new DateOnly(2027, 4, 15)));
        (await Post(signed, "renew", new RenewContractRequest(new DateOnly(2027, 12, 31), null))).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await Post(signed, "end", new EndContractRequest(new DateOnly(2027, 4, 1), "Too early"))).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await Post(signed, "end", new EndContractRequest(new DateOnly(2027, 6, 1), " "))).StatusCode.ShouldBe(HttpStatusCode.BadRequest);

        var bad = await _client.PostAsJsonAsync($"/api/clients?entityId={Business}", new ClientDetails("", null, new string('x', 2001)), Ct);
        (await bad.Content.ReadFromJsonAsync<ValidationProblemDetails>(Ct))!.Errors.Keys.ShouldBe(["name", "contactNotes"], ignoreOrder: true);
    }

    [Fact]
    public async Task Keeps_milestones_in_due_date_order_and_hourly_without_an_estimate()
    {
        var client = await CreateClient(Business, $"Sample Client {Tag()}");
        var milestones = await Draft(client, "Website build", new DateOnly(2027, 2, 1), null, BillingTerms.ByMilestone(
            new Milestone(" Launch ", 400_000, new DateOnly(2027, 6, 1)),
            new Milestone("Design", 200_000, new DateOnly(2027, 3, 1))));
        milestones.Terms.Milestones!.Select(m => m.Name).ShouldBe(["Design", "Launch"]);
        milestones.PeriodEstimateCents.ShouldBeNull();

        var hourly = await Draft(client, "Support", new DateOnly(2027, 2, 1), null, BillingTerms.Hourly(12_500, InvoiceCadence.BiWeekly));
        hourly.Terms.ExpectedHours.ShouldBeNull();
        hourly.PeriodEstimateCents.ShouldBeNull();

        var listed = await _client.GetFromJsonAsync<List<ClientResponse>>($"/api/clients?entityId={Business}", Ct);
        listed!.Single(c => c.Id == client.Id).DraftContracts.ShouldBe(2);
    }

    [Fact]
    public async Task Refuses_a_player_that_is_not_on_the_account()
    {
        var stranger = Guid.NewGuid();
        var client = await CreateClient(Business, $"Sample Client {Tag()}");
        var contract = await Draft(client, "Mine", new DateOnly(2027, 1, 1), new DateOnly(2027, 12, 31), Retainer);
        var details = new ClientDetails("Nope", null, null);

        (await _client.GetAsync($"/api/clients?entityId={stranger}", Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await _client.PostAsJsonAsync($"/api/clients?entityId={stranger}", details, Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await _client.GetAsync($"/api/clients/{client.Id}?entityId={stranger}", Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await _client.PutAsJsonAsync($"/api/clients/{client.Id}?entityId={stranger}", details, Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await _client.DeleteAsync($"/api/clients/{client.Id}?entityId={stranger}", Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await _client.GetAsync($"/api/clients/{client.Id}/contracts?entityId={stranger}", Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await _client.PostAsJsonAsync($"/api/clients/{client.Id}/contracts?entityId={stranger}",
            new DraftContractRequest("Nope", new DateOnly(2027, 1, 1), null, Retainer), Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await _client.GetAsync($"/api/clients/contracts/{contract.Id}?entityId={stranger}", Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        foreach (var (action, body) in Actions())
            (await Post(contract, action, body, stranger)).StatusCode.ShouldBe(HttpStatusCode.Forbidden, action);

        (await _client.GetFromJsonAsync<ContractResponse>($"/api/clients/contracts/{contract.Id}?entityId={Business}", Ct))!
            .History.Count.ShouldBe(1);
    }

    [Fact]
    public async Task Unknown_client_or_contract_or_one_of_another_player_is_not_found()
    {
        var client = await CreateClient(Business, $"Sample Client {Tag()}");
        var contract = await Draft(client, "Business only", new DateOnly(2027, 1, 1), new DateOnly(2027, 12, 31), Retainer);
        var details = new ClientDetails("X", null, null);

        foreach (var (id, entity) in new[] { (Guid.NewGuid(), Business), (client.Id, Personal) })
        {
            (await _client.GetAsync($"/api/clients/{id}?entityId={entity}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
            (await _client.PutAsJsonAsync($"/api/clients/{id}?entityId={entity}", details, Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
            (await _client.DeleteAsync($"/api/clients/{id}?entityId={entity}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
            (await _client.GetAsync($"/api/clients/{id}/contracts?entityId={entity}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
            (await _client.PostAsJsonAsync($"/api/clients/{id}/contracts?entityId={entity}",
                new DraftContractRequest("X", new DateOnly(2027, 1, 1), null, Retainer), Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        }
        foreach (var (id, entity) in new[] { (Guid.NewGuid(), Business), (contract.Id, Personal) })
        {
            (await _client.GetAsync($"/api/clients/contracts/{id}?entityId={entity}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
            foreach (var (action, body) in Actions())
                (await Post(contract with { Id = id }, action, body, entity)).StatusCode.ShouldBe(HttpStatusCode.NotFound, action);
        }

        (await _client.GetFromJsonAsync<ContractResponse>($"/api/clients/contracts/{contract.Id}?entityId={Business}", Ct))!
            .Status.ShouldBe(ContractStatus.Draft);
    }

    private static (string, object)[] Actions() =>
    [
        ("sign", new SignContractRequest(new DateOnly(2027, 1, 1))),
        ("rate", new ChangeRateRequest(new DateOnly(2027, 2, 1), Retainer)),
        ("renew", new RenewContractRequest(new DateOnly(2028, 12, 31), null)),
        ("end", new EndContractRequest(new DateOnly(2027, 3, 1), "Done")),
    ];

    /// <summary>
    /// Clients keeps to its own schema, like Deadlines (#33), expected payments (#39), payment matching (#40), progress (#41) and
    /// requirements and the deadline check (#42) included: everything its store maps is in "clients", and every SQL
    /// statement its sessions send while the routes run names no other schema. Its events and streams are there too.
    /// </summary>
    [Fact]
    public async Task Clients_only_touches_its_own_schema()
    {
        var store = factory.Services.GetRequiredService<IClientsStore>();
        store.Options.DatabaseSchemaName.ShouldBe("clients");
        store.Options.Events.DatabaseSchemaName.ShouldBe("clients");
        var tables = store.Storage.Database.AllObjects().Select(o => o.Identifier.Schema).Distinct().ToList();
        tables.ShouldNotBeEmpty();
        tables.ShouldAllBe(s => s == "clients");

        var capture = new SqlCapture();
        var options = store.Options.ShouldBeOfType<StoreOptions>();
        var original = options.Logger();
        options.Logger(capture);
        try
        {
            var client = await CreateClient(Business, $"Sample Client {Tag()}", $"SCHEMA {Tag()}");
            var contract = await Draft(client, "Schema check", new DateOnly(2027, 1, 1), new DateOnly(2027, 12, 31), Retainer);
            foreach (var (action, body) in Actions()) await Ok(contract, action, body);
            // Expected payments (#39): made on each change and by the sweep, listed, invoiced and waived.
            var other = await Draft(client, "Schema check two", new DateOnly(2027, 1, 1), null, Retainer);
            await Ok(other, "sign", new SignContractRequest(new DateOnly(2027, 1, 1)));
            await using (var scope = factory.Services.CreateAsyncScope())
                await scope.ServiceProvider.GetRequiredService<ExpectedPaymentSweep>().RunAsync(Ct);
            var payments = (await _client.GetFromJsonAsync<List<ExpectedPaymentResponse>>(
                $"/api/clients/expected-payments?entityId={Business}&contractId={other.Id}", Ct))!;
            (await _client.PostAsJsonAsync($"/api/clients/expected-payments/{payments[0].Id}/invoice?entityId={Business}",
                new SetInvoiceRequest(1_000, null), Ct)).EnsureSuccessStatusCode();
            (await _client.PostAsync($"/api/clients/expected-payments/{payments[1].Id}/waive?entityId={Business}", null, Ct))
                .EnsureSuccessStatusCode();
            // Payment matching (#40): a deposit from the ledger's event, suggested, rejected, matched, unmatched, moved.
            var open = payments[2];
            var deposit = Guid.NewGuid();
            await factory.Host.TrackActivity().Timeout(TimeSpan.FromSeconds(30)).ExecuteAndWaitAsync((IMessageContext context) => context.PublishAsync(
                new TransactionRecorded("local", Business, Guid.NewGuid(), deposit, open.DueDate, open.AmountCents, "Schema check", DateTimeOffset.UtcNow)).AsTask());
            (await _client.GetAsync($"/api/clients/payment-matches/suggestions?entityId={Business}", Ct)).EnsureSuccessStatusCode();
            (await _client.GetAsync($"/api/clients/deposits?entityId={Business}", Ct)).EnsureSuccessStatusCode();
            (await _client.PostAsJsonAsync($"/api/clients/payment-matches/reject?entityId={Business}", new RejectSuggestionRequest(deposit, open.Id), Ct))
                .EnsureSuccessStatusCode();
            (await _client.PostAsJsonAsync($"/api/clients/expected-payments/{open.Id}/match?entityId={Business}", new MatchPaymentRequest(deposit), Ct))
                .EnsureSuccessStatusCode();
            (await _client.GetAsync($"/api/clients/expected-payments?entityId={Business}&contractId={other.Id}", Ct)).EnsureSuccessStatusCode();
            (await _client.DeleteAsync($"/api/clients/payment-matches/{deposit}?entityId={Business}", Ct)).EnsureSuccessStatusCode();
            (await _client.PostAsJsonAsync($"/api/clients/expected-payments/{open.Id}/match?entityId={Business}", new MatchPaymentRequest(deposit), Ct))
                .EnsureSuccessStatusCode();
            await factory.Host.TrackActivity().Timeout(TimeSpan.FromSeconds(30)).ExecuteAndWaitAsync((IMessageContext context) => context.PublishAsync(
                new TransactionMovedToEntity("local", deposit, Business, Personal, DateTimeOffset.UtcNow)).AsTask());
            // Progress and the renewal calendar (#41).
            (await _client.GetAsync($"/api/clients/progress?entityId={Business}", Ct)).EnsureSuccessStatusCode();
            (await _client.GetAsync($"/api/clients/progress?entityId={Business}&clientId={client.Id}", Ct)).EnsureSuccessStatusCode();
            (await _client.GetAsync($"/api/clients/calendar?entityId={Business}", Ct)).EnsureSuccessStatusCode();
            // Requirements and the deadline check (#42): added, listed, edited, renewed, deleted; the sweep and Levels' check.
            var req = await _client.PostAsJsonAsync($"/api/clients/{client.Id}/requirements?entityId={Business}",
                new RequirementDetails(RequirementType.CertificateOfInsurance, null, new DateOnly(2198, 1, 31), RequirementRecurrence.Yearly, null, null), Ct);
            req.EnsureSuccessStatusCode();
            var requirement = (await req.Content.ReadFromJsonAsync<ClientRequirementResponse>(Ct))!;
            (await _client.GetAsync($"/api/clients/{client.Id}/requirements?entityId={Business}", Ct)).EnsureSuccessStatusCode();
            (await _client.PutAsJsonAsync($"/api/clients/requirements/{requirement.Id}?entityId={Business}",
                new RequirementDetails(RequirementType.W9, null, new DateOnly(2198, 1, 31), RequirementRecurrence.Yearly, null, null), Ct)).EnsureSuccessStatusCode();
            (await _client.PostAsJsonAsync($"/api/clients/requirements/{requirement.Id}/renew?entityId={Business}", new RenewRequirementRequest(null, null), Ct))
                .EnsureSuccessStatusCode();
            var today = factory.Clock.Today;
            var ending = await Draft(client, "Schema check ending", today.AddDays(-10), today.AddDays(10), Retainer);
            await Ok(ending, "sign", new SignContractRequest(today.AddDays(-10)));
            await factory.Host.TrackActivity().Timeout(TimeSpan.FromSeconds(30)).ExecuteAndWaitAsync(async Task (IMessageContext _) =>
            {
                await using var scope = factory.Services.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<ClientDeadlineSweep>().RunAsync(Ct);
            });
            var tenant = (await _client.GetFromJsonAsync<MeResponse>("/api/me", Ct))!.TenantId;
            await factory.Host.TrackActivity().Timeout(TimeSpan.FromSeconds(30)).ExecuteAndWaitAsync((IMessageContext context) =>
                context.InvokeForTenantAsync<ClientDeadlinesChecked>(tenant, new CheckClientDeadlines(tenant), Ct));
            (await _client.DeleteAsync($"/api/clients/requirements/{requirement.Id}?entityId={Business}", Ct)).EnsureSuccessStatusCode();
            await Ok(ending, "end", new EndContractRequest(today.AddDays(-10), "Schema check done"));
            foreach (var d in (await _client.GetFromJsonAsync<List<DeadlineResponse>>($"/api/deadlines?entityId={Business}", Ct))!.Where(d => d.SourceId == ending.Id.ToString()))
                (await _client.DeleteAsync($"/api/deadlines/{d.Id}?entityId={Business}", Ct)).EnsureSuccessStatusCode();
            // A contract confirmed in Inventory's review queue (#50) becomes a draft, under a new client of that name.
            await factory.Host.TrackActivity().Timeout(TimeSpan.FromSeconds(30)).ExecuteAndWaitAsync((IMessageContext context) => context.PublishAsync(
                new ContractDocumentConfirmed(tenant, Business, Guid.NewGuid(), Guid.CreateVersion7(), null, $"Sample Client {Tag()}", "Schema check from a document",
                    new DateOnly(2027, 1, 1), null, new ContractDocumentBilling("Hourly", HourlyRateCents: 15_000, Cadence: "Monthly"), DateTimeOffset.UtcNow)).AsTask());
            (await _client.GetAsync($"/api/clients?entityId={Business}", Ct)).EnsureSuccessStatusCode();
            (await _client.GetAsync($"/api/clients/{client.Id}/contracts?entityId={Business}", Ct)).EnsureSuccessStatusCode();
            (await _client.PutAsJsonAsync($"/api/clients/{client.Id}?entityId={Business}", new ClientDetails(client.Name, null, "x"), Ct))
                .EnsureSuccessStatusCode();
        }
        finally
        {
            options.Logger(original);
        }

        var statements = capture.Statements;
        statements.ShouldContain(s => s.Contains("clients.mt_doc_contract"));
        statements.ShouldContain(s => s.Contains("clients.mt_doc_expectedpayment"));
        statements.ShouldContain(s => s.Contains("clients.mt_doc_deposit"));
        statements.ShouldContain(s => s.Contains("clients.mt_doc_paymentmatch"));
        statements.ShouldContain(s => s.Contains("clients.mt_doc_clientrequirement"));
        statements.ShouldContain(s => s.Contains("clients.mt_doc_contractrenewalnotice") || s.Contains("clients.mt_upsert_contractrenewalnotice"));
        statements.ShouldContain(s => s.Contains("clients.mt_events") || s.Contains("clients.mt_quick_append_events") || s.Contains("clients.mt_streams"));
        var schemas = statements.SelectMany(s => MartenObject.Matches(s).Select(m => m.Groups["schema"].Value.ToLowerInvariant()))
            .Distinct().ToList();
        schemas.ShouldBe(["clients"], "Clients sent: " + string.Join(" | ", statements));
        foreach (var other in new[] { "documents", "subscriptions", "ledger", "deadlines", "payroll", "coinop", "wolverine", "public" })
            statements.ShouldNotContain(s => Regex.IsMatch(s, $@"(?<![\w.]){other}\s*\.", RegexOptions.IgnoreCase), $"a statement names {other}.*");
    }

    /// <summary>
    /// A Marten table or function, qualified with its schema: clients.mt_doc_client, clients.mt_upsert_client, and the event
    /// store's clients.mt_events, clients.mt_streams and clients.mt_quick_append_events. Not a column such as d.mt_version.
    /// </summary>
    private static readonly Regex MartenObject =
        new(@"(?<![\w.])""?(?<schema>[a-z_][a-z0-9_]*)""?\.""?mt_((doc|upsert|insert|update|overwrite)_[a-z0-9_]+|events|streams|event_progression|quick_append_events|append_event|mark_event_progression|archive_stream)\b",
            RegexOptions.IgnoreCase);
}
