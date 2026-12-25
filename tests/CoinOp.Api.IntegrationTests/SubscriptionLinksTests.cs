using System.Net;
using System.Net.Http.Json;
using CoinOp.Contracts.Ledger;
using CoinOp.Ledger;
using CoinOp.Ledger.Statements;
using CoinOp.Ledger.Transactions;
using CoinOp.Subscriptions;
using Marten;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Wolverine;
using Wolverine.Tracking;

namespace CoinOp.Api.IntegrationTests;

// #15: link a ledger charge to a subscription, so its last-billed date comes from the bank.
[Collection(ApiCollection.Name)]
public sealed class SubscriptionLinksTests(ApiFactory factory)
{
    private static readonly Guid Business = Guid.Parse("0b9f6a52-3c1d-4b8e-9a51-0c0f1e7d2a01");
    private static readonly Guid Personal = Guid.Parse("0b9f6a52-3c1d-4b8e-9a51-0c0f1e7d2a02");
    private CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly HttpClient _client = factory.CreateClient();

    private static readonly CsvMapping Signed = CsvPresets.All.Single(p => p.Id == "signed-amount").Mapping;

    private const string Statement = """
        Date,Description,Amount
        05/03/2027,Sample Software Co,-20.00
        05/18/2027,Sample Diner,-12.50
        05/21/2027,Sample Client payment,900.00
        06/03/2027,Sample Software Co,-20.00
        """;

    private async Task<List<TransactionResponse>> Imported(Guid entity)
    {
        var last4 = Random.Shared.Next(0, 10_000).ToString("D4");
        var created = await _client.PostAsJsonAsync("/api/ledger/accounts",
            new CreateAccountRequest(entity, new AccountDetails($"Links {Guid.NewGuid():N}", AccountKind.CreditCard, "Sample Card", last4)), Ct);
        var account = (await created.Content.ReadFromJsonAsync<AccountResponse>(Ct))!;
        var import = await _client.PostAsJsonAsync($"/api/ledger/accounts/{account.Id}/statements",
            new StatementFileRequest("statement.csv", Statement, null, Signed), Ct);
        import.StatusCode.ShouldBe(HttpStatusCode.OK, await import.Content.ReadAsStringAsync(Ct));
        return (await _client.GetFromJsonAsync<List<TransactionResponse>>($"/api/ledger/transactions?entityId={entity}&accountId={account.Id}", Ct))!;
    }

    private async Task<SubscriptionResponse> CreateSubscription(Guid entity)
    {
        var details = new SubscriptionDetails($"Vendor {Guid.NewGuid():N}", null, 2_000, BillingCycle.Monthly, new DateOnly(2027, 7, 3), null);
        var response = await _client.PostAsJsonAsync("/api/subscriptions", new CreateSubscriptionRequest(entity, details), Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.Created);
        return (await response.Content.ReadFromJsonAsync<SubscriptionResponse>(Ct))!;
    }

    private async Task<SubscriptionResponse> Subscription(Guid id) =>
        (await _client.GetFromJsonAsync<SubscriptionResponse>($"/api/subscriptions/{id}", Ct))!;

    private Task<HttpResponseMessage> Link(Guid transaction, Guid subscription) =>
        _client.PutAsJsonAsync($"/api/ledger/transactions/{transaction}/subscription", new LinkSubscriptionRequest(subscription), Ct);

    private Task<ITrackedSession> Track(Func<Task> action) =>
        factory.Host.TrackActivity().Timeout(TimeSpan.FromSeconds(30)).ExecuteAndWaitAsync((IMessageContext _) => action());

    private async Task<(TransactionResponse Saved, ITrackedSession Tracked)> LinkOk(Guid transaction, Guid subscription)
    {
        TransactionResponse saved = null!;
        var tracked = await Track(async () =>
        {
            var response = await Link(transaction, subscription);
            response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
            saved = (await response.Content.ReadFromJsonAsync<TransactionResponse>(Ct))!;
        });
        return (saved, tracked);
    }

    private async Task<(TransactionResponse Saved, ITrackedSession Tracked)> UnlinkOk(Guid transaction)
    {
        TransactionResponse saved = null!;
        var tracked = await Track(async () =>
        {
            var response = await _client.DeleteAsync($"/api/ledger/transactions/{transaction}/subscription", Ct);
            response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
            saved = (await response.Content.ReadFromJsonAsync<TransactionResponse>(Ct))!;
        });
        return (saved, tracked);
    }

    private async Task<string> Title(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<ProblemDetails>(Ct))!.Title!;

    [Fact]
    public async Task Linking_a_charge_sets_the_last_billed_date_through_a_published_event()
    {
        var rows = await Imported(Business);
        var charge = rows.Single(t => t.PostedOn == new DateOnly(2027, 5, 3));
        var life = await CreateSubscription(Business);
        life.LastBilledOn.ShouldBeNull();

        var (saved, tracked) = await LinkOk(charge.Id, life.Id);

        saved.SubscriptionId.ShouldBe(life.Id);
        (await _client.GetFromJsonAsync<TransactionResponse>($"/api/ledger/transactions/{charge.Id}", Ct))!.SubscriptionId.ShouldBe(life.Id);
        // Sent once; the Subscriptions module handled it before the tracked session ended.
        tracked.Executed.MessagesOf<TransactionLinkedToSubscription>().ShouldContain(m => m.TransactionId == charge.Id);
        var published = tracked.Sent.MessagesOf<TransactionLinkedToSubscription>()
            .Where(m => m.TransactionId == charge.Id)
            .ShouldHaveSingleItem();
        published.SubscriptionId.ShouldBe(life.Id);
        published.TenantId.ShouldBe("local");
        published.EntityId.ShouldBe(Business);
        published.PostedOn.ShouldBe(charge.PostedOn);
        published.AmountCents.ShouldBe(-2000);
        (await Subscription(life.Id)).LastBilledOn.ShouldBe(new DateOnly(2027, 5, 3));

        // The link is an event on the account-period stream.
        await using var session = factory.Services.GetRequiredService<ILedgerStore>().QuerySession("local");
        var events = await session.Events.FetchStreamAsync(AccountPeriod.StreamId(charge.AccountId, "2027-05"), token: Ct);
        events.Select(e => e.Data).OfType<TransactionSubscriptionLinked>().ShouldHaveSingleItem().SubscriptionId.ShouldBe(life.Id);

        // Linking it again changes nothing and publishes nothing.
        var (_, again) = await LinkOk(charge.Id, life.Id);
        again.Sent.MessagesOf<TransactionLinkedToSubscription>().ShouldNotContain(m => m.TransactionId == charge.Id);
    }

    [Fact]
    public async Task Last_billed_is_the_latest_linked_charge_and_unlinking_takes_it_back()
    {
        var rows = await Imported(Business);
        var may = rows.Single(t => t.PostedOn == new DateOnly(2027, 5, 3));
        var june = rows.Single(t => t.PostedOn == new DateOnly(2027, 6, 3));
        var life = await CreateSubscription(Business);

        await LinkOk(june.Id, life.Id);
        await LinkOk(may.Id, life.Id);
        (await Subscription(life.Id)).LastBilledOn.ShouldBe(new DateOnly(2027, 6, 3));

        var (unlinked, tracked) = await UnlinkOk(june.Id);
        unlinked.SubscriptionId.ShouldBeNull();
        tracked.Sent.MessagesOf<TransactionUnlinkedFromSubscription>()
            .ShouldHaveSingleItem().SubscriptionId.ShouldBe(life.Id);
        (await Subscription(life.Id)).LastBilledOn.ShouldBe(new DateOnly(2027, 5, 3));

        await UnlinkOk(may.Id);
        (await Subscription(life.Id)).LastBilledOn.ShouldBeNull();

        // Unlinking a charge that is not linked is fine and does nothing.
        var (_, nothing) = await UnlinkOk(may.Id);
        nothing.Sent.MessagesOf<TransactionUnlinkedFromSubscription>().ShouldBeEmpty();
    }

    [Fact]
    public async Task Relinking_moves_the_charge_to_the_other_subscription()
    {
        var rows = await Imported(Business);
        var charge = rows.Single(t => t.PostedOn == new DateOnly(2027, 5, 3));
        var first = await CreateSubscription(Business);
        var second = await CreateSubscription(Business);

        await LinkOk(charge.Id, first.Id);
        var (saved, _) = await LinkOk(charge.Id, second.Id);

        saved.SubscriptionId.ShouldBe(second.Id);
        (await Subscription(first.Id)).LastBilledOn.ShouldBeNull();
        (await Subscription(second.Id)).LastBilledOn.ShouldBe(new DateOnly(2027, 5, 3));
    }

    [Fact]
    public async Task Only_a_charge_and_an_active_subscription_of_the_same_player_can_be_linked()
    {
        var rows = await Imported(Business);
        var charge = rows.Single(t => t.PostedOn == new DateOnly(2027, 5, 3));
        var payment = rows.Single(t => t.AmountCents > 0);

        var personal = await CreateSubscription(Personal);
        var otherPlayer = await Link(charge.Id, personal.Id);
        otherPlayer.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await Title(otherPlayer)).ShouldBe(SubscriptionLinkRules.OtherPlayer);

        var cancelled = await CreateSubscription(Business);
        (await _client.PostAsync($"/api/subscriptions/{cancelled.Id}/cancel", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        var notActive = await Link(charge.Id, cancelled.Id);
        notActive.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await Title(notActive)).ShouldBe(SubscriptionLinkRules.NotActive);

        var life = await CreateSubscription(Business);
        var moneyIn = await Link(payment.Id, life.Id);
        moneyIn.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await Title(moneyIn)).ShouldBe(SubscriptionLinkRules.NotACharge);

        (await Link(charge.Id, Guid.NewGuid())).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await Link(Guid.NewGuid(), life.Id)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await _client.DeleteAsync($"/api/ledger/transactions/{Guid.NewGuid()}/subscription", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);

        (await _client.GetFromJsonAsync<TransactionResponse>($"/api/ledger/transactions/{charge.Id}", Ct))!.SubscriptionId.ShouldBeNull();
        (await Subscription(personal.Id)).LastBilledOn.ShouldBeNull();
    }

    [Fact]
    public async Task A_linked_charge_cannot_move_to_another_player_until_it_is_unlinked()
    {
        var rows = await Imported(Business);
        var charge = rows.Single(t => t.PostedOn == new DateOnly(2027, 5, 18));
        var life = await CreateSubscription(Business);
        await LinkOk(charge.Id, life.Id);

        var move = await _client.PostAsJsonAsync($"/api/ledger/transactions/{charge.Id}/move", new MoveTransactionRequest(Personal), Ct);
        move.StatusCode.ShouldBe(HttpStatusCode.Conflict);

        await UnlinkOk(charge.Id);
        var moved = await _client.PostAsJsonAsync($"/api/ledger/transactions/{charge.Id}/move", new MoveTransactionRequest(Personal), Ct);
        moved.StatusCode.ShouldBe(HttpStatusCode.OK);
    }
}
