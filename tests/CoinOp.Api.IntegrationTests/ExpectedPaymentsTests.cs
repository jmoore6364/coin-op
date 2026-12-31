using System.Net;
using System.Net.Http.Json;
using CoinOp.Clients;
using CoinOp.Contracts.Clients;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Wolverine;
using Wolverine.Tracking;

namespace CoinOp.Api.IntegrationTests;

// Worlds (#39): expected payments made from the contract terms, again after every change and by the sweep, each new one
// published once as PaymentExpected. Each test pins the clock. Made-up client names only.
[Collection(ApiCollection.Name)]
public sealed class ExpectedPaymentsTests(ApiFactory factory)
{
    private static readonly Guid Business = Guid.Parse("0b9f6a52-3c1d-4b8e-9a51-0c0f1e7d2a01");
    private static readonly Guid Personal = Guid.Parse("0b9f6a52-3c1d-4b8e-9a51-0c0f1e7d2a02");
    private CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly HttpClient _client = factory.CreateClient();

    private static DateOnly D(int y, int m, int d) => new(y, m, d);

    private IDisposable PinTo(DateOnly day)
    {
        var noon = day.ToDateTime(new TimeOnly(12, 0));
        return factory.Clock.Pin(new DateTimeOffset(noon, TimeZoneInfo.Local.GetUtcOffset(noon)));
    }

    private Task<ITrackedSession> Track(Func<Task> action) =>
        factory.Host.TrackActivity().Timeout(TimeSpan.FromSeconds(30)).ExecuteAndWaitAsync((IMessageContext _) => action());

    private static List<PaymentExpected> Published(ITrackedSession tracked, Guid contractId) =>
        tracked.FindEnvelopesWithMessageType<PaymentExpected>().Select(e => (PaymentExpected)e.Message!)
            .Where(m => m.ContractId == contractId).DistinctBy(m => m.ExpectedPaymentId).ToList();

    private async Task RunSweep()
    {
        await using var scope = factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<ExpectedPaymentSweep>().RunAsync(Ct);
    }

    private async Task<ContractResponse> Draft(Guid entityId, DateOnly start, DateOnly? end, BillingTerms terms)
    {
        var tag = Guid.NewGuid().ToString("N")[..8];
        var created = await _client.PostAsJsonAsync($"/api/clients?entityId={entityId}", new ClientDetails($"Sample Client {tag}", null, null), Ct);
        created.StatusCode.ShouldBe(HttpStatusCode.Created);
        var client = (await created.Content.ReadFromJsonAsync<ClientResponse>(Ct))!;
        var response = await _client.PostAsJsonAsync($"/api/clients/{client.Id}/contracts?entityId={entityId}",
            new DraftContractRequest("Sample contract", start, end, terms), Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.Created);
        return (await response.Content.ReadFromJsonAsync<ContractResponse>(Ct))!;
    }

    private async Task<ContractResponse> Act(ContractResponse c, string action, object body)
    {
        var response = await _client.PostAsJsonAsync($"/api/clients/contracts/{c.Id}/{action}?entityId={c.EntityId}", body, Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        return (await response.Content.ReadFromJsonAsync<ContractResponse>(Ct))!;
    }

    private async Task<List<ExpectedPaymentResponse>> List(ContractResponse c, string? status = null) =>
        (await _client.GetFromJsonAsync<List<ExpectedPaymentResponse>>(
            $"/api/clients/expected-payments?entityId={c.EntityId}&contractId={c.Id}{(status is null ? "" : $"&status={status}")}", Ct))!;

    private Task<HttpResponseMessage> Invoice(Guid id, Guid entityId, long cents, string? number = null) =>
        _client.PostAsJsonAsync($"/api/clients/expected-payments/{id}/invoice?entityId={entityId}", new SetInvoiceRequest(cents, number), Ct);

    private Task<HttpResponseMessage> Waive(Guid id, Guid entityId) =>
        _client.PostAsync($"/api/clients/expected-payments/{id}/waive?entityId={entityId}", null, Ct);

    [Fact]
    public async Task Signing_a_retainer_makes_its_payments_and_publishes_each_once()
    {
        using var _ = PinTo(D(2027, 2, 10));
        var draft = await Draft(Business, D(2027, 1, 1), D(2027, 12, 31), BillingTerms.Retainer(250_000, RetainerPeriod.Monthly, 1));
        (await List(draft)).ShouldBeEmpty();

        var tracked = await Track(() => Act(draft, "sign", new SignContractRequest(D(2027, 1, 1))));

        var list = await List(draft);
        list.Select(p => p.DueDate).ShouldBe([D(2027, 1, 1), D(2027, 2, 1), D(2027, 3, 1), D(2027, 4, 1), D(2027, 5, 1)]);
        list.Select(p => p.Status).ShouldBe([ExpectedPaymentStatus.Overdue, ExpectedPaymentStatus.Overdue,
            ExpectedPaymentStatus.Expected, ExpectedPaymentStatus.Expected, ExpectedPaymentStatus.Expected]);
        list.ShouldAllBe(p => p.AmountCents == 250_000 && !p.IsEstimate && p.ClientId == draft.ClientId && p.EntityId == Business);

        var published = Published(tracked, draft.Id);
        published.Count.ShouldBe(5);
        published.Select(m => m.ExpectedPaymentId).ShouldBe(list.Select(p => p.Id), ignoreOrder: true);
        var march = published.Single(m => m.DueDate == D(2027, 3, 1));
        march.TenantId.ShouldBe("local");
        march.EntityId.ShouldBe(Business);
        march.ClientId.ShouldBe(draft.ClientId);
        march.AmountCents.ShouldBe(250_000);
        march.IsEstimate.ShouldBeFalse();

        (await List(draft, "Overdue")).Count.ShouldBe(2);
        (await List(draft, "Expected")).Count.ShouldBe(3);
        (await List(draft, "Waived")).ShouldBeEmpty();
        // The entity's list has them too; another player's does not.
        (await _client.GetFromJsonAsync<List<ExpectedPaymentResponse>>($"/api/clients/expected-payments?entityId={Business}", Ct))!
            .Count(p => p.ContractId == draft.Id).ShouldBe(5);
        (await _client.GetFromJsonAsync<List<ExpectedPaymentResponse>>($"/api/clients/expected-payments?entityId={Personal}", Ct))!
            .ShouldNotContain(p => p.ContractId == draft.Id);
    }

    [Fact]
    public async Task Making_them_again_never_duplicates_and_the_sweep_moves_the_horizon_on()
    {
        ContractResponse contract;
        using (PinTo(D(2031, 1, 15)))
        {
            contract = await Act(await Draft(Business, D(2031, 1, 1), null, BillingTerms.Retainer(100_000, RetainerPeriod.Monthly, 20)),
                "sign", new SignContractRequest(D(2031, 1, 1)));
            (await List(contract)).Count.ShouldBe(3); // Jan 20 to Mar 20: Apr 20 is past the horizon (Apr 15)

            var again = await Track(RunSweep);
            Published(again, contract.Id).ShouldBeEmpty();
            var twice = await Track(RunSweep);
            Published(twice, contract.Id).ShouldBeEmpty();
            (await List(contract)).Count.ShouldBe(3);
        }

        using (PinTo(D(2031, 2, 15)))
        {
            var later = await Track(RunSweep);
            Published(later, contract.Id).ShouldHaveSingleItem().DueDate.ShouldBe(D(2031, 4, 20));
            (await List(contract)).Count.ShouldBe(4);
        }
    }

    [Fact]
    public async Task Hourly_estimates_take_the_invoiced_amount_and_new_terms_change_only_unsettled_ones()
    {
        using var _ = PinTo(D(2032, 1, 5));
        var contract = await Act(await Draft(Business, D(2032, 1, 1), D(2032, 12, 31), BillingTerms.Hourly(15_000, InvoiceCadence.Monthly, 20)),
            "sign", new SignContractRequest(D(2032, 1, 1)));
        var list = await List(contract);
        list.Select(p => p.DueDate).ShouldBe([D(2032, 1, 31), D(2032, 2, 29), D(2032, 3, 31)]);
        list.ShouldAllBe(p => p.IsEstimate && p.AmountCents == 300_000 && p.Kind == BillingKind.Hourly);
        list[0].PeriodStart.ShouldBe(D(2032, 1, 1));
        list[0].Label.ShouldBe("Hours Jan 1 – Jan 31, 2032");

        var invoiced = await Invoice(list[0].Id, Business, 287_500, "  INV-0001 ");
        invoiced.StatusCode.ShouldBe(HttpStatusCode.OK);
        var january = (await invoiced.Content.ReadFromJsonAsync<ExpectedPaymentResponse>(Ct))!;
        january.AmountCents.ShouldBe(287_500);
        january.IsEstimate.ShouldBeFalse();
        january.Invoiced.ShouldBeTrue();
        january.InvoiceNumber.ShouldBe("INV-0001");
        january.ScheduledCents.ShouldBe(300_000);

        // A higher rate from January: the invoiced January stays, February and March follow the new rate.
        var tracked = await Track(() => Act(contract, "rate", new ChangeRateRequest(D(2032, 1, 1), BillingTerms.Hourly(20_000, InvoiceCadence.Monthly, 20))));
        Published(tracked, contract.Id).ShouldBeEmpty();
        // The two that changed are published as changes, with their new amount; the invoiced one is not.
        var changes = tracked.FindEnvelopesWithMessageType<PaymentExpectationChanged>().Select(e => (PaymentExpectationChanged)e.Message!)
            .Where(m => m.ContractId == contract.Id).DistinctBy(m => m.ExpectedPaymentId).ToList();
        changes.Select(m => m.ExpectedPaymentId).ShouldBe([list[1].Id, list[2].Id], ignoreOrder: true);
        changes.ShouldAllBe(m => m.AmountCents == 400_000 && m.IsEstimate && m.TenantId == "local");
        var after = await List(contract);
        after.Select(p => p.Id).ShouldBe(list.Select(p => p.Id));
        after[0].AmountCents.ShouldBe(287_500);
        after[1].AmountCents.ShouldBe(400_000);
        after[2].AmountCents.ShouldBe(400_000);
        after[1].IsEstimate.ShouldBeTrue();
    }

    [Fact]
    public async Task A_rate_change_mid_stream_applies_from_its_date()
    {
        using var _ = PinTo(D(2033, 1, 10));
        var contract = await Act(await Draft(Business, D(2033, 1, 1), null, BillingTerms.Retainer(100_000, RetainerPeriod.Monthly, 1)),
            "sign", new SignContractRequest(D(2033, 1, 1)));

        await Act(contract, "rate", new ChangeRateRequest(D(2033, 3, 1), BillingTerms.Retainer(130_000, RetainerPeriod.Monthly, 1)));

        (await List(contract)).Select(p => (p.DueDate, p.AmountCents)).ShouldBe([
            (D(2033, 1, 1), 100_000L), (D(2033, 2, 1), 100_000L), (D(2033, 3, 1), 130_000L), (D(2033, 4, 1), 130_000L)]);
    }

    [Fact]
    public async Task Milestones_are_one_each_and_ending_removes_unsettled_ones_after_the_end()
    {
        using var _ = PinTo(D(2034, 1, 10));
        var contract = await Act(await Draft(Business, D(2034, 1, 1), D(2034, 12, 31), BillingTerms.ByMilestone(
                new Milestone("Design", 200_000, D(2034, 2, 1)),
                new Milestone("Build", 300_000, D(2034, 6, 1)),
                new Milestone("Launch", 400_000, D(2034, 11, 1)))),
            "sign", new SignContractRequest(D(2034, 1, 1)));
        var list = await List(contract);
        list.Select(p => (p.Label, p.AmountCents)).ShouldBe([("Design", 200_000L), ("Build", 300_000L), ("Launch", 400_000L)]);

        (await Waive(list[1].Id, Business)).StatusCode.ShouldBe(HttpStatusCode.OK);
        var tracked = await Track(() => Act(contract, "end", new EndContractRequest(D(2034, 3, 1), "Project stopped")));

        // Launch is removed and published as withdrawn; the waived Build stays and is not.
        tracked.FindEnvelopesWithMessageType<PaymentExpectationWithdrawn>().Select(e => (PaymentExpectationWithdrawn)e.Message!)
            .Where(m => m.ContractId == contract.Id).Select(m => m.ExpectedPaymentId).Distinct().ShouldBe([list[2].Id]);

        var after = await List(contract);
        after.Select(p => (p.Label, p.Status)).ShouldBe([("Design", ExpectedPaymentStatus.Expected), ("Build", ExpectedPaymentStatus.Waived)]);
    }

    [Fact]
    public async Task A_contract_ended_without_being_signed_has_no_payments_and_publishes_none()
    {
        using var _ = PinTo(D(2038, 12, 31));
        var draft = await Draft(Business, D(2038, 1, 1), null, BillingTerms.Retainer(100_000, RetainerPeriod.Monthly, 1));

        var tracked = await Track(() => Act(draft, "end", new EndContractRequest(D(2038, 12, 31), "Never went ahead")));

        Published(tracked, draft.Id).ShouldBeEmpty();
        (await List(draft)).ShouldBeEmpty();
        await RunSweep();
        (await List(draft)).ShouldBeEmpty();
    }

    [Fact]
    public async Task A_renewal_extends_the_payments()
    {
        using var _ = PinTo(D(2035, 1, 10));
        var contract = await Act(await Draft(Business, D(2035, 1, 1), D(2035, 2, 28), BillingTerms.Retainer(100_000, RetainerPeriod.Monthly, 15)),
            "sign", new SignContractRequest(D(2035, 1, 1)));
        (await List(contract)).Select(p => p.DueDate).ShouldBe([D(2035, 1, 15), D(2035, 2, 15)]);

        var tracked = await Track(() => Act(contract, "renew", new RenewContractRequest(D(2035, 12, 31), null)));

        // Up to the horizon (Apr 10).
        (await List(contract)).Select(p => p.DueDate).ShouldBe([D(2035, 1, 15), D(2035, 2, 15), D(2035, 3, 15)]);
        Published(tracked, contract.Id).ShouldHaveSingleItem().DueDate.ShouldBe(D(2035, 3, 15));
    }

    [Fact]
    public async Task Waived_or_received_ones_refuse_changes_and_bad_input_is_a_validation_problem()
    {
        using var _ = PinTo(D(2036, 1, 10));
        var contract = await Act(await Draft(Business, D(2036, 1, 1), null, BillingTerms.Retainer(100_000, RetainerPeriod.Monthly, 1)),
            "sign", new SignContractRequest(D(2036, 1, 1)));
        var first = (await List(contract))[0];

        var bad = await Invoice(first.Id, Business, 0);
        bad.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await bad.Content.ReadFromJsonAsync<ValidationProblemDetails>(Ct))!.Errors.Keys.ShouldBe(["amountCents"]);
        (await Invoice(first.Id, Business, 100, new string('1', 41))).StatusCode.ShouldBe(HttpStatusCode.BadRequest);

        var waived = await Waive(first.Id, Business);
        waived.StatusCode.ShouldBe(HttpStatusCode.OK);
        var w = (await waived.Content.ReadFromJsonAsync<ExpectedPaymentResponse>(Ct))!;
        w.Status.ShouldBe(ExpectedPaymentStatus.Waived);
        w.WaivedAt.ShouldNotBeNull();

        (await Waive(first.Id, Business)).StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await Invoice(first.Id, Business, 100)).StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await List(contract, "Waived")).ShouldHaveSingleItem().Id.ShouldBe(first.Id);
    }

    [Fact]
    public async Task Refuses_a_player_not_on_the_account_and_hides_another_players_payments()
    {
        using var _ = PinTo(D(2037, 1, 10));
        var contract = await Act(await Draft(Business, D(2037, 1, 1), null, BillingTerms.Retainer(100_000, RetainerPeriod.Monthly, 1)),
            "sign", new SignContractRequest(D(2037, 1, 1)));
        var first = (await List(contract))[0];
        var stranger = Guid.NewGuid();

        (await _client.GetAsync($"/api/clients/expected-payments?entityId={stranger}", Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await Invoice(first.Id, stranger, 100)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await Waive(first.Id, stranger)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);

        (await _client.GetAsync($"/api/clients/expected-payments?entityId={Personal}&contractId={contract.Id}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await _client.GetAsync($"/api/clients/expected-payments?entityId={Business}&contractId={Guid.NewGuid()}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        foreach (var (id, entity) in new[] { (first.Id, Personal), (Guid.NewGuid(), Business) })
        {
            (await Invoice(id, entity, 100)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
            (await Waive(id, entity)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        }
        (await _client.GetAsync($"/api/clients/expected-payments?entityId={Business}&status=Nope", Ct)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);

        (await List(contract))[0].Status.ShouldBe(ExpectedPaymentStatus.Overdue);
    }
}
