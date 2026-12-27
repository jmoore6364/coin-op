using System.Net;
using System.Net.Http.Json;
using CoinOp.Contracts.Subscriptions;
using CoinOp.Ledger;
using CoinOp.Ledger.Statements;
using CoinOp.Ledger.Transfers;
using CoinOp.Subscriptions;

namespace CoinOp.Api.IntegrationTests;

// Home screen (#16): one player's month (coins in, coins out, net) and lives at risk. Never across players.
[Collection(ApiCollection.Name)]
public sealed class HomeTests(ApiFactory factory) : IDisposable
{
    private static readonly Guid Business = Guid.Parse("0b9f6a52-3c1d-4b8e-9a51-0c0f1e7d2a01");
    private static readonly Guid Personal = Guid.Parse("0b9f6a52-3c1d-4b8e-9a51-0c0f1e7d2a02");
    // The app's clock stands still for each of these tests, so a run that crosses midnight (or a month end) can't
    // move "today" between the test and the server. It stops at the real time: the host's background work never
    // sees a jump.
    private readonly IDisposable _pinned = factory.Clock.Pin(TimeProvider.System.GetUtcNow());
    private DateOnly Today => factory.Clock.Today;
    private CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly HttpClient _client = factory.CreateClient();

    public void Dispose() => _pinned.Dispose();

    private static readonly CsvMapping Signed = CsvPresets.All.Single(p => p.Id == "signed-amount").Mapping;

    private async Task<MonthSummaryResponse> Summary(Guid entity, string? month)
    {
        var url = $"/api/ledger/month-summary?entityId={entity}";
        if (month is not null) url += $"&month={month}";
        return (await _client.GetFromJsonAsync<MonthSummaryResponse>(url, Ct))!;
    }

    private async Task Import(Guid entity, string csv)
    {
        var last4 = Random.Shared.Next(0, 10_000).ToString("D4");
        var created = await _client.PostAsJsonAsync("/api/ledger/accounts",
            new CreateAccountRequest(entity, new AccountDetails($"Home {Guid.NewGuid():N}", AccountKind.Checking, "Sample Bank", last4)), Ct);
        created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync(Ct));
        var account = (await created.Content.ReadFromJsonAsync<AccountResponse>(Ct))!;
        var import = await _client.PostAsJsonAsync($"/api/ledger/accounts/{account.Id}/statements",
            new StatementFileRequest("home.csv", csv, null, Signed), Ct);
        import.StatusCode.ShouldBe(HttpStatusCode.OK, await import.Content.ReadAsStringAsync(Ct));
    }

    private async Task<SubscriptionResponse> CreateSubscription(Guid entity, DateOnly nextBill, DateOnly? lastUsedOn)
    {
        var details = new SubscriptionDetails($"Sample Vendor {Guid.NewGuid():N}", null, 1_500, BillingCycle.Monthly, nextBill, lastUsedOn);
        var response = await _client.PostAsJsonAsync("/api/subscriptions", new CreateSubscriptionRequest(entity, details), Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.Created);
        return (await response.Content.ReadFromJsonAsync<SubscriptionResponse>(Ct))!;
    }

    private async Task<LivesAtRiskResponse> AtRisk(Guid entity) =>
        (await _client.GetFromJsonAsync<LivesAtRiskResponse>($"/api/subscriptions/at-risk?entityId={entity}", Ct))!;

    [Fact]
    public async Task A_month_shows_coins_in_coins_out_and_net_for_one_player_only()
    {
        const string month = "2034-05";
        var businessBefore = await Summary(Business, month);
        var personalBefore = await Summary(Personal, month);

        await Import(Business, """
            Date,Description,Amount
            05/02/2034,Sample Client payment,1000.00
            05/03/2034,Sample Software Co,-120.00
            05/09/2034,Sample Hosting,-30.50
            """);

        var business = await Summary(Business, month);
        business.Month.ShouldBe(month);
        business.HasActivity.ShouldBeTrue();
        // In and out are kept apart: the payment and the charges don't cancel out, even uncategorized.
        (business.InCents - businessBefore.InCents).ShouldBe(100000);
        (business.OutCents - businessBefore.OutCents).ShouldBe(-15050);
        (business.NetCents - businessBefore.NetCents).ShouldBe(84950);
        business.NetCents.ShouldBe(business.InCents + business.OutCents);

        // Personal's month did not move: money never mixes between players.
        (await Summary(Personal, month)).ShouldBe(personalBefore);
    }

    [Fact]
    public async Task Transfers_count_on_each_side_only()
    {
        const string month = "2034-07";
        var businessBefore = await Summary(Business, month);
        var personalBefore = await Summary(Personal, month);

        var response = await _client.PostAsJsonAsync("/api/ledger/transfers",
            new CreateTransferRequest(TransferKind.OwnerContribution, Business, Personal, new DateOnly(2034, 7, 10), 250000, null, "Sample note"), Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.Created, await response.Content.ReadAsStringAsync(Ct));

        var business = await Summary(Business, month);
        var personal = await Summary(Personal, month);
        (business.NetCents - businessBefore.NetCents).ShouldBe(250000);
        (business.TransfersCents - businessBefore.TransfersCents).ShouldBe(250000);
        (personal.NetCents - personalBefore.NetCents).ShouldBe(-250000);
        (personal.TransfersCents - personalBefore.TransfersCents).ShouldBe(-250000);
        business.HasActivity.ShouldBeTrue();
        personal.HasActivity.ShouldBeTrue();
    }

    [Fact]
    public async Task With_no_month_it_is_this_month()
    {
        var summary = await Summary(Personal, null);
        summary.Month.ShouldBe(Today.ToString("yyyy-MM"));
        summary.EntityId.ShouldBe(Personal);
    }

    [Fact]
    public async Task An_empty_month_has_no_activity()
    {
        var summary = await Summary(Business, "1999-01");
        summary.ShouldBe(new MonthSummaryResponse(Business, "1999-01", 0, 0, 0, 0, false));
    }

    [Fact]
    public async Task Month_summary_refuses_other_players_and_bad_months()
    {
        (await _client.GetAsync($"/api/ledger/month-summary?entityId={Guid.NewGuid()}", Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await _client.GetAsync($"/api/ledger/month-summary?entityId={Business}&month=2034-13", Ct)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Lives_at_risk_are_drained_or_renewing_within_a_week_for_that_player()
    {
        var drained = await CreateSubscription(Personal, Today.AddDays(30), Today.AddDays(-SubscriptionRules.DrainedAfterDays));
        var renewing = await CreateSubscription(Personal, Today.AddDays(SubscriptionRules.RenewalNoticeDays), Today);
        var later = await CreateSubscription(Personal, Today.AddDays(SubscriptionRules.RenewalNoticeDays + 1), Today);
        var cancelled = await CreateSubscription(Personal, Today.AddDays(1), Today.AddDays(-90));
        (await _client.PostAsync($"/api/subscriptions/{cancelled.Id}/cancel", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        var businessLife = await CreateSubscription(Business, Today.AddDays(2), Today);

        var personal = await AtRisk(Personal);
        personal.Today.ShouldBe(Today);
        personal.RenewalWindowDays.ShouldBe(SubscriptionRules.RenewalNoticeDays);
        var ids = personal.Lives.Select(l => l.Id).ToList();
        ids.ShouldContain(drained.Id);
        ids.ShouldContain(renewing.Id);
        ids.ShouldNotContain(later.Id);
        ids.ShouldNotContain(cancelled.Id);
        ids.ShouldNotContain(businessLife.Id);
        personal.Lives.Single(l => l.Id == drained.Id).Drained.ShouldBeTrue();
        personal.Lives.Single(l => l.Id == renewing.Id).RenewsInDays.ShouldBe(SubscriptionRules.RenewalNoticeDays);
        personal.DrainedCount.ShouldBe(personal.Lives.Count(l => l.Drained));
        personal.RenewingCount.ShouldBe(personal.Lives.Count(l => l.RenewsInDays is not null));

        (await AtRisk(Business)).Lives.Select(l => l.Id).ShouldContain(businessLife.Id);
    }

    [Fact]
    public async Task Lives_at_risk_refuses_other_players()
    {
        (await _client.GetAsync($"/api/subscriptions/at-risk?entityId={Guid.NewGuid()}", Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }
}
