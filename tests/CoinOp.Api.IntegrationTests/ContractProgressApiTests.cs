using System.Net;
using System.Net.Http.Json;
using CoinOp.Clients;
using CoinOp.Contracts.Ledger;
using Wolverine;
using Wolverine.Tracking;

namespace CoinOp.Api.IntegrationTests;

// Worlds (#41): the progress routes (received against expected, per client and contract) and the renewal calendar. Each test
// pins the clock to its own year and reads only its own clients. Made-up client names only.
[Collection(ApiCollection.Name)]
public sealed class ContractProgressApiTests(ApiFactory factory)
{
    private static readonly Guid Business = Guid.Parse("0b9f6a52-3c1d-4b8e-9a51-0c0f1e7d2a01");
    private static readonly Guid Personal = Guid.Parse("0b9f6a52-3c1d-4b8e-9a51-0c0f1e7d2a02");
    private static readonly Guid NotOnAccount = Guid.Parse("00000000-0000-0000-0000-0000000000ff");
    private CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly HttpClient _client = factory.CreateClient();

    private static DateOnly D(int y, int m, int d) => new(y, m, d);
    private static string Tag() => new([.. Guid.NewGuid().ToString("N")[..10].Select(c => (char)('A' + Convert.ToInt32(c.ToString(), 16)))]);

    private IDisposable PinTo(DateOnly day)
    {
        var noon = day.ToDateTime(new TimeOnly(12, 0));
        return factory.Clock.Pin(new DateTimeOffset(noon, TimeZoneInfo.Local.GetUtcOffset(noon)));
    }

    private async Task<ClientResponse> NewClient(Guid entity, string? payer = null)
    {
        var created = await _client.PostAsJsonAsync($"/api/clients?entityId={entity}",
            new ClientDetails($"Sample Client {Tag()}", payer is null ? null : [payer], null), Ct);
        created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync(Ct));
        return (await created.Content.ReadFromJsonAsync<ClientResponse>(Ct))!;
    }

    private async Task<ContractResponse> Contract(ClientResponse client, string title, DateOnly start, DateOnly? end, BillingTerms terms, bool sign = true)
    {
        var drafted = await _client.PostAsJsonAsync($"/api/clients/{client.Id}/contracts?entityId={client.EntityId}",
            new DraftContractRequest(title, start, end, terms), Ct);
        drafted.StatusCode.ShouldBe(HttpStatusCode.Created);
        var contract = (await drafted.Content.ReadFromJsonAsync<ContractResponse>(Ct))!;
        if (!sign) return contract;
        (await _client.PostAsJsonAsync($"/api/clients/contracts/{contract.Id}/sign?entityId={client.EntityId}", new SignContractRequest(start), Ct))
            .StatusCode.ShouldBe(HttpStatusCode.OK);
        return contract;
    }

    private async Task<List<ExpectedPaymentResponse>> Payments(ContractResponse c) =>
        (await _client.GetFromJsonAsync<List<ExpectedPaymentResponse>>($"/api/clients/expected-payments?entityId={c.EntityId}&contractId={c.Id}", Ct))!;

    private async Task<ClientProgressResponse> Progress(ClientResponse client) =>
        (await _client.GetFromJsonAsync<List<ClientProgressResponse>>($"/api/clients/progress?entityId={client.EntityId}&clientId={client.Id}", Ct))!
            .ShouldHaveSingleItem();

    private async Task<RenewalCalendarResponse> Calendar(Guid entity) =>
        (await _client.GetFromJsonAsync<RenewalCalendarResponse>($"/api/clients/calendar?entityId={entity}", Ct))!;

    private Task<ITrackedSession> Deposit(Guid entity, Guid id, long cents, DateOnly on, string description) =>
        factory.Host.TrackActivity().Timeout(TimeSpan.FromSeconds(30)).ExecuteAndWaitAsync((IMessageContext context) =>
            context.PublishAsync(new TransactionRecorded("local", entity, Guid.NewGuid(), id, on, cents, description, DateTimeOffset.UtcNow)).AsTask());

    [Fact]
    public async Task Progress_shows_received_against_expected_per_contract_and_the_client_totals()
    {
        using var _ = PinTo(D(2061, 4, 10));
        var payer = $"SAMPLE PAYER {Tag()}";
        var client = await NewClient(Business, payer);
        var retainer = await Contract(client, "Retainer", D(2061, 1, 1), D(2061, 12, 31), BillingTerms.Retainer(100_000, RetainerPeriod.Monthly, 1));
        var project = await Contract(client, "Project", D(2061, 2, 1), null,
            BillingTerms.ByMilestone(new Milestone("Kickoff", 50_000, D(2061, 3, 1)), new Milestone("Launch", 150_000, D(2061, 9, 1))));
        await Contract(client, "Not signed", D(2061, 1, 1), null, BillingTerms.Retainer(77_700, RetainerPeriod.Monthly, 1), sign: false);

        // January paid in full, February in part; March waived; April overdue.
        var payments = await Payments(retainer);
        var jan = Guid.NewGuid();
        var feb = Guid.NewGuid();
        await Deposit(Business, jan, 100_000, D(2061, 1, 2), $"ACH {payer}");
        await Deposit(Business, feb, 40_000, D(2061, 2, 2), $"ACH {payer}");
        (await _client.PostAsJsonAsync($"/api/clients/expected-payments/{payments[0].Id}/match?entityId={Business}", new MatchPaymentRequest(jan), Ct))
            .StatusCode.ShouldBe(HttpStatusCode.OK);
        (await _client.PostAsJsonAsync($"/api/clients/expected-payments/{payments[1].Id}/match?entityId={Business}", new MatchPaymentRequest(feb, true), Ct))
            .StatusCode.ShouldBe(HttpStatusCode.OK);
        (await _client.PostAsync($"/api/clients/expected-payments/{payments[2].Id}/waive?entityId={Business}", null, Ct))
            .StatusCode.ShouldBe(HttpStatusCode.OK);

        var progress = await Progress(client);

        progress.ClientName.ShouldBe(client.Name);
        progress.EntityId.ShouldBe(Business);
        progress.Contracts.Select(c => c.Title).ShouldBe(["Project", "Retainer"]); // signed only, newest start first
        var r = progress.Contracts.Single(c => c.ContractId == retainer.Id);
        r.ExpectedToDateCents.ShouldBe(300_000);
        r.ReceivedToDateCents.ShouldBe(140_000);
        r.TermExpectedCents.ShouldBe(1_100_000);
        r.TermEnd.ShouldBe(D(2061, 12, 31));
        r.OverdueCount.ShouldBe(2);
        r.OverdueCents.ShouldBe(160_000);
        var p = progress.Contracts.Single(c => c.ContractId == project.Id);
        p.ExpectedToDateCents.ShouldBe(50_000);
        p.ReceivedToDateCents.ShouldBe(0);
        p.TermExpectedCents.ShouldBe(200_000);
        p.TermEnd.ShouldBeNull();

        progress.ExpectedToDateCents.ShouldBe(350_000);
        progress.ReceivedToDateCents.ShouldBe(140_000);
        progress.ReceivedCents.ShouldBe(140_000);
        progress.OverdueCount.ShouldBe(3);
        progress.OverdueCents.ShouldBe(210_000);
        progress.Overdue.Select(o => (o.ContractTitle, o.Label, o.DaysOverdue)).ShouldBe([
            ("Retainer", "Retainer for February 2061", 68),
            ("Project", "Kickoff", 40),
            ("Retainer", "Retainer for April 2061", 9),
        ]);

        // The entity's whole list has it; another player's does not.
        (await _client.GetFromJsonAsync<List<ClientProgressResponse>>($"/api/clients/progress?entityId={Business}", Ct))!
            .ShouldContain(c => c.ClientId == client.Id);
        (await _client.GetFromJsonAsync<List<ClientProgressResponse>>($"/api/clients/progress?entityId={Personal}", Ct))!
            .ShouldNotContain(c => c.ClientId == client.Id);
    }

    [Fact]
    public async Task The_calendar_lists_the_players_contract_ends_and_open_milestones_for_the_next_twelve_months()
    {
        using var _ = PinTo(D(2062, 5, 10));
        var client = await NewClient(Business);
        var soon = await Contract(client, "Ends soon", D(2061, 6, 1), D(2062, 5, 31), BillingTerms.Retainer(100_000, RetainerPeriod.Monthly, 1));
        var tooFar = await Contract(client, "Too far", D(2062, 1, 1), D(2063, 5, 11), BillingTerms.Retainer(100_000, RetainerPeriod.Monthly, 1));
        var draft = await Contract(client, "Draft", D(2062, 1, 1), D(2062, 8, 1), BillingTerms.Retainer(100_000, RetainerPeriod.Monthly, 1), sign: false);
        var project = await Contract(client, "Project", D(2062, 1, 1), null, BillingTerms.ByMilestone(
            new Milestone("Overdue one", 10_000, D(2062, 5, 1)), new Milestone("Design", 30_000, D(2062, 7, 1))));
        var personal = await Contract(await NewClient(Personal), "Personal one", D(2062, 1, 1), D(2062, 6, 30),
            BillingTerms.Retainer(10_000, RetainerPeriod.Monthly, 1));

        var calendar = await Calendar(Business);

        calendar.From.ShouldBe(D(2062, 5, 10));
        calendar.To.ShouldBe(D(2063, 5, 10));
        var mine = calendar.Entries.Where(e => e.ClientId == client.Id).ToList();
        mine.Select(e => (e.Date, e.Kind, e.Label)).ShouldBe([
            (D(2062, 5, 31), CalendarEntryKind.ContractEnds, "Ends soon"),
            (D(2062, 7, 1), CalendarEntryKind.MilestoneDue, "Design"),
        ]);
        mine[0].DaysLeft.ShouldBe(21);
        mine[0].ClientName.ShouldBe(client.Name);
        mine[0].ContractId.ShouldBe(soon.Id);
        mine[1].AmountCents.ShouldBe(30_000);
        mine[1].ContractTitle.ShouldBe("Project");
        mine.ShouldNotContain(e => e.ContractId == tooFar.Id || e.ContractId == draft.Id);
        calendar.Entries.ShouldNotContain(e => e.ContractId == personal.Id);
        (await Calendar(Personal)).Entries.ShouldContain(e => e.ContractId == personal.Id && e.Kind == CalendarEntryKind.ContractEnds);
        project.Id.ShouldNotBe(Guid.Empty);
    }

    [Fact]
    public async Task A_player_not_on_the_account_is_403_and_a_client_of_another_player_or_unknown_is_404()
    {
        var client = await NewClient(Business);

        (await _client.GetAsync($"/api/clients/progress?entityId={NotOnAccount}", Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await _client.GetAsync($"/api/clients/progress?entityId={NotOnAccount}&clientId={client.Id}", Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await _client.GetAsync($"/api/clients/calendar?entityId={NotOnAccount}", Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await _client.GetAsync($"/api/clients/progress?entityId={Personal}&clientId={client.Id}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await _client.GetAsync($"/api/clients/progress?entityId={Business}&clientId={Guid.NewGuid()}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);

        // A client with no contracts has nothing expected.
        var empty = await Progress(client);
        empty.Contracts.ShouldBeEmpty();
        empty.ExpectedToDateCents.ShouldBe(0);
        empty.OverdueCount.ShouldBe(0);
    }
}
