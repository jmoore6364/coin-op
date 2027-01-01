using System.Net;
using System.Net.Http.Json;
using CoinOp.Clients;
using CoinOp.Contracts.Clients;
using CoinOp.Contracts.Ledger;
using CoinOp.Ledger;
using CoinOp.Ledger.Statements;
using Marten;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Wolverine;
using Wolverine.Tracking;

namespace CoinOp.Api.IntegrationTests;

// Worlds (#40): the ledger publishes TransactionRecorded; Clients keeps its deposits (money in) and suggests which expected
// payment each one is. Confirming records PaymentReceived on the contract's stream and publishes it; unmatching records
// PaymentUnmatched. Each test pins the clock to its own year and uses its own payer names and amounts. Made-up names only.
[Collection(ApiCollection.Name)]
public sealed class PaymentMatchingTests(ApiFactory factory)
{
    private static readonly Guid Business = Guid.Parse("0b9f6a52-3c1d-4b8e-9a51-0c0f1e7d2a01");
    private static readonly Guid Personal = Guid.Parse("0b9f6a52-3c1d-4b8e-9a51-0c0f1e7d2a02");
    private static readonly Guid NotOnAccount = Guid.Parse("00000000-0000-0000-0000-0000000000ff");
    private static readonly CsvMapping Signed = CsvPresets.All.Single(p => p.Id == "signed-amount").Mapping;
    private const string Tenant = "local";
    private CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly HttpClient _client = factory.CreateClient();

    private static DateOnly D(int y, int m, int d) => new(y, m, d);
    /// <summary>Letters only: the ledger masks long digit runs in descriptions, and a payer name must survive that.</summary>
    private static string Tag() => new([.. Guid.NewGuid().ToString("N")[..10].Select(c => (char)('A' + Convert.ToInt32(c.ToString(), 16)))]);

    private IDisposable PinTo(DateOnly day)
    {
        var noon = day.ToDateTime(new TimeOnly(12, 0));
        return factory.Clock.Pin(new DateTimeOffset(noon, TimeZoneInfo.Local.GetUtcOffset(noon)));
    }

    private Task<ITrackedSession> Track(Func<Task> action) =>
        factory.Host.TrackActivity().Timeout(TimeSpan.FromSeconds(30)).ExecuteAndWaitAsync((IMessageContext _) => action());

    /// <summary>Delivers <paramref name="message"/> as if the ledger published it (again), and waits for it.</summary>
    private Task<ITrackedSession> Deliver(object message) =>
        factory.Host.TrackActivity().Timeout(TimeSpan.FromSeconds(30))
            .ExecuteAndWaitAsync((IMessageContext context) => context.PublishAsync(message).AsTask());

    private static List<T> Sent<T>(ITrackedSession tracked) =>
        tracked.FindEnvelopesWithMessageType<T>().Select(e => (T)e.Message!).Distinct().ToList();

    private Task<ITrackedSession> Deposit(Guid entity, long cents, DateOnly on, string description, Guid? id = null) =>
        Deliver(new TransactionRecorded(Tenant, entity, Guid.NewGuid(), id ?? Guid.NewGuid(), on, cents, description, DateTimeOffset.UtcNow));

    /// <summary>A client with a payer name and a signed monthly retainer due on the 1st, from <paramref name="start"/>.</summary>
    private async Task<(ClientResponse Client, ContractResponse Contract, List<ExpectedPaymentResponse> Payments)> Retainer(
        Guid entity, string payer, long cents, DateOnly start, string? title = null)
    {
        var created = await _client.PostAsJsonAsync($"/api/clients?entityId={entity}", new ClientDetails($"Sample Client {Tag()}", [payer], null), Ct);
        created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync(Ct));
        var client = (await created.Content.ReadFromJsonAsync<ClientResponse>(Ct))!;
        var drafted = await _client.PostAsJsonAsync($"/api/clients/{client.Id}/contracts?entityId={entity}",
            new DraftContractRequest(title ?? "Sample retainer", start, null, BillingTerms.Retainer(cents, RetainerPeriod.Monthly, 1)), Ct);
        drafted.StatusCode.ShouldBe(HttpStatusCode.Created);
        var contract = (await drafted.Content.ReadFromJsonAsync<ContractResponse>(Ct))!;
        (await _client.PostAsJsonAsync($"/api/clients/contracts/{contract.Id}/sign?entityId={entity}", new SignContractRequest(start), Ct))
            .StatusCode.ShouldBe(HttpStatusCode.OK);
        return (client, contract, await Payments(contract));
    }

    private async Task<List<ExpectedPaymentResponse>> Payments(ContractResponse c) =>
        (await _client.GetFromJsonAsync<List<ExpectedPaymentResponse>>($"/api/clients/expected-payments?entityId={c.EntityId}&contractId={c.Id}", Ct))!;

    private async Task<ExpectedPaymentResponse> Payment(ContractResponse c, Guid id) => (await Payments(c)).Single(p => p.Id == id);

    private async Task<List<DepositSuggestions>> Suggestions(Guid entity) =>
        (await _client.GetFromJsonAsync<List<DepositSuggestions>>($"/api/clients/payment-matches/suggestions?entityId={entity}", Ct))!;

    private async Task<List<DepositResponse>> Deposits(Guid entity) =>
        (await _client.GetFromJsonAsync<List<DepositResponse>>($"/api/clients/deposits?entityId={entity}", Ct))!;

    private Task<HttpResponseMessage> Match(Guid paymentId, Guid entity, Guid transactionId, bool partial = false) =>
        _client.PostAsJsonAsync($"/api/clients/expected-payments/{paymentId}/match?entityId={entity}", new MatchPaymentRequest(transactionId, partial), Ct);

    private Task<HttpResponseMessage> Unmatch(Guid transactionId, Guid entity) =>
        _client.DeleteAsync($"/api/clients/payment-matches/{transactionId}?entityId={entity}", Ct);

    private Task<HttpResponseMessage> Reject(Guid entity, Guid transactionId, Guid paymentId) =>
        _client.PostAsJsonAsync($"/api/clients/payment-matches/reject?entityId={entity}", new RejectSuggestionRequest(transactionId, paymentId), Ct);

    private async Task<List<object>> ContractEvents(Guid contractId)
    {
        await using var session = factory.Services.GetRequiredService<IClientsStore>().QuerySession(Tenant);
        return [.. (await session.Events.FetchStreamAsync(contractId, token: Ct)).Select(e => e.Data)];
    }

    [Fact]
    public async Task The_ledger_publishes_each_new_transaction_once_and_Clients_keeps_only_money_in()
    {
        using var _ = PinTo(D(2041, 3, 10));
        var payer = $"SAMPLE PAYER {Tag()}";
        var (_, contract, payments) = await Retainer(Business, payer, 321_00, D(2041, 1, 1));
        var march = payments.Single(p => p.DueDate == D(2041, 3, 1));

        var account = await _client.PostAsJsonAsync("/api/ledger/accounts",
            new CreateAccountRequest(Business, new AccountDetails($"Matching {Tag()}", AccountKind.Checking, "Sample Bank", TestLast4.Next())), Ct);
        var accountId = (await account.Content.ReadFromJsonAsync<AccountResponse>(Ct))!.Id;
        var csv = $"Date,Description,Amount\n03/02/2041,ACH {payer},321.00\n03/03/2041,Sample Utility,-80.25\n";
        HttpResponseMessage imported = null!;
        var tracked = await Track(async () => imported = await _client.PostAsJsonAsync($"/api/ledger/accounts/{accountId}/statements",
            new StatementFileRequest("statement.csv", csv, null, Signed), Ct));
        imported.StatusCode.ShouldBe(HttpStatusCode.OK, await imported.Content.ReadAsStringAsync(Ct));

        var recorded = Sent<TransactionRecorded>(tracked);
        recorded.Count.ShouldBe(2);
        recorded.ShouldAllBe(r => r.TenantId == Tenant && r.EntityId == Business && r.AccountId == accountId);
        var deposit = recorded.Single(r => r.AmountCents == 321_00);
        deposit.PostedOn.ShouldBe(D(2041, 3, 2));
        deposit.Description.ShouldBe($"ACH {payer}");
        var ledgerIds = (await _client.GetFromJsonAsync<List<TransactionResponse>>($"/api/ledger/transactions?entityId={Business}&accountId={accountId}", Ct))!
            .Select(t => t.Id).ToList();
        recorded.Select(r => r.TransactionId).ShouldBe(ledgerIds, ignoreOrder: true);

        // Importing the same file again records nothing new, so nothing is published.
        var again = await Track(() => _client.PostAsJsonAsync($"/api/ledger/accounts/{accountId}/statements",
            new StatementFileRequest("statement.csv", csv, null, Signed), Ct));
        Sent<TransactionRecorded>(again).ShouldBeEmpty();

        // The charge (money out) is not kept; the deposit is, and is suggested for March: exact amount, payer name, a day late.
        var deposits = await Deposits(Business);
        deposits.ShouldContain(d => d.TransactionId == deposit.TransactionId);
        var charge = recorded.Single(r => r.AmountCents == -80_25);
        deposits.ShouldNotContain(d => d.TransactionId == charge.TransactionId);
        var suggestion = (await Suggestions(Business)).Single(s => s.Deposit.TransactionId == deposit.TransactionId);
        var best = suggestion.Suggestions[0];
        best.Payment.Id.ShouldBe(march.Id);
        best.ContractTitle.ShouldBe(contract.Title);
        best.Reasons.ShouldBe(["Exact amount", $"Payer name \"{payer}\" in the description", "1 day after the due date"]);
        best.Score.ShouldBe(PaymentMatching.ExactAmount + PaymentMatching.PayerName + PaymentMatching.WithinThreeDays);
        best.CloseToEstimate.ShouldBeFalse();
    }

    [Fact]
    public async Task A_redelivered_transaction_changes_nothing_and_money_out_is_ignored()
    {
        using var _ = PinTo(D(2042, 3, 10));
        var payer = $"SAMPLE PAYER {Tag()}";
        var (_, contract, payments) = await Retainer(Business, payer, 432_00, D(2042, 1, 1));
        var march = payments.Single(p => p.DueDate == D(2042, 3, 1));
        var id = Guid.NewGuid();
        await Deposit(Business, 432_00, D(2042, 3, 1), $"WIRE {payer}", id);
        (await Match(march.Id, Business, id)).StatusCode.ShouldBe(HttpStatusCode.OK);

        // The same event again, even with other figures: still one deposit, still matched.
        await Deposit(Business, 999_00, D(2042, 3, 9), "something else", id);
        await using (var session = factory.Services.GetRequiredService<IClientsStore>().QuerySession(Tenant))
        {
            var kept = (await session.LoadAsync<CoinOp.Clients.Deposit>(id, Ct)).ShouldNotBeNull();
            kept.AmountCents.ShouldBe(432_00);
            kept.EntityId.ShouldBe(Business);
            (await session.Query<CoinOp.Clients.Deposit>().Where(d => d.Id == id).CountAsync(Ct)).ShouldBe(1);
        }
        (await Payment(contract, march.Id)).Status.ShouldBe(ExpectedPaymentStatus.Received);
        (await Deposits(Business)).ShouldNotContain(d => d.TransactionId == id);

        // Money out, even with the exact amount and the payer name, is never kept or suggested.
        var charge = Guid.NewGuid();
        await Deposit(Business, -432_00, D(2042, 4, 1), $"REFUND {payer}", charge);
        (await Deposits(Business)).ShouldNotContain(d => d.TransactionId == charge);
        (await Suggestions(Business)).ShouldNotContain(s => s.Deposit.TransactionId == charge);
        (await Match(payments.Single(p => p.DueDate == D(2042, 4, 1)).Id, Business, charge)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Another_entitys_deposit_is_never_suggested_or_matched()
    {
        using var _ = PinTo(D(2043, 3, 10));
        var payer = $"SAMPLE PAYER {Tag()}";
        var (_, _, payments) = await Retainer(Business, payer, 543_00, D(2043, 1, 1));
        var march = payments.Single(p => p.DueDate == D(2043, 3, 1));
        var personal = Guid.NewGuid();
        await Deposit(Personal, 543_00, D(2043, 3, 1), $"ACH {payer}", personal);

        (await Suggestions(Business)).ShouldNotContain(s => s.Deposit.TransactionId == personal);
        (await Suggestions(Personal)).ShouldNotContain(s => s.Deposit.TransactionId == personal);
        (await Deposits(Business)).ShouldNotContain(d => d.TransactionId == personal);
        (await Deposits(Personal)).ShouldContain(d => d.TransactionId == personal);
        (await Match(march.Id, Business, personal)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await Match(march.Id, Personal, personal)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await Reject(Business, personal, march.Id)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Confirming_records_PaymentReceived_and_unmatching_puts_it_back()
    {
        using var _ = PinTo(D(2044, 3, 10));
        var payer = $"SAMPLE PAYER {Tag()}";
        var (client, contract, payments) = await Retainer(Business, payer, 654_00, D(2044, 1, 1));
        var march = payments.Single(p => p.DueDate == D(2044, 3, 1));
        var id = Guid.NewGuid();
        await Deposit(Business, 654_00, D(2044, 3, 3), $"ACH {payer}", id);
        (await Suggestions(Business)).Single(s => s.Deposit.TransactionId == id).Suggestions[0].Payment.Id.ShouldBe(march.Id);

        HttpResponseMessage response = null!;
        var tracked = await Track(async () => response = await Match(march.Id, Business, id));
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        var matched = (await response.Content.ReadFromJsonAsync<ExpectedPaymentResponse>(Ct))!;
        matched.Status.ShouldBe(ExpectedPaymentStatus.Received);
        matched.ReceivedCents.ShouldBe(654_00);
        matched.RemainingCents.ShouldBe(0);
        matched.ReceivedOn.ShouldBe(D(2044, 3, 3));
        var receipt = matched.Matches.ShouldHaveSingleItem();
        receipt.TransactionId.ShouldBe(id);
        receipt.Description.ShouldBe($"ACH {payer}");
        receipt.Partial.ShouldBeFalse();

        var published = Sent<PaymentReceived>(tracked).ShouldHaveSingleItem();
        published.ShouldBe(new PaymentReceived(Tenant, Business, client.Id, contract.Id, march.Id, id, 654_00, D(2044, 3, 3), false));
        (await ContractEvents(contract.Id)).OfType<PaymentReceived>().ShouldHaveSingleItem().ShouldBe(published);
        // The contract itself reads the same.
        (await _client.GetFromJsonAsync<ContractResponse>($"/api/clients/contracts/{contract.Id}?entityId={Business}", Ct))!
            .Status.ShouldBe(ContractStatus.Active);

        // No longer suggested or offered; it can't pay a second payment, and a received payment takes no other deposit.
        (await Suggestions(Business)).ShouldNotContain(s => s.Deposit.TransactionId == id);
        (await Deposits(Business)).ShouldNotContain(d => d.TransactionId == id);
        var april = payments.Single(p => p.DueDate == D(2044, 4, 1));
        (await Match(april.Id, Business, id)).StatusCode.ShouldBe(HttpStatusCode.Conflict);
        var other = Guid.NewGuid();
        await Deposit(Business, 654_00, D(2044, 3, 4), "ACH", other);
        (await Match(march.Id, Business, other)).StatusCode.ShouldBe(HttpStatusCode.Conflict);
        // A received payment is settled: it can't be waived.
        (await _client.PostAsync($"/api/clients/expected-payments/{march.Id}/waive?entityId={Business}", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.Conflict);

        // Unmatch: expected again (overdue by now), the deposit is offered again, PaymentUnmatched is recorded and published.
        var undone = await Track(async () => response = await Unmatch(id, Business));
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        var back = (await response.Content.ReadFromJsonAsync<ExpectedPaymentResponse>(Ct))!;
        back.Status.ShouldBe(ExpectedPaymentStatus.Overdue);
        back.ReceivedCents.ShouldBe(0);
        back.ReceivedOn.ShouldBeNull();
        back.Matches.ShouldBeEmpty();
        Sent<PaymentUnmatched>(undone).ShouldHaveSingleItem()
            .ShouldBe(new PaymentUnmatched(Tenant, Business, client.Id, contract.Id, march.Id, id, 654_00));
        (await ContractEvents(contract.Id)).OfType<PaymentUnmatched>().Count().ShouldBe(1);
        (await Deposits(Business)).ShouldContain(d => d.TransactionId == id);
        (await Unmatch(id, Business)).StatusCode.ShouldBe(HttpStatusCode.NotFound);

        // Matched by hand to April instead: one deposit, one payment.
        (await Match(april.Id, Business, id)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await Payment(contract, april.Id)).Status.ShouldBe(ExpectedPaymentStatus.Received);
        (await Payment(contract, march.Id)).Status.ShouldBe(ExpectedPaymentStatus.Overdue);
    }

    [Fact]
    public async Task A_partial_payment_leaves_the_rest_open_for_another_deposit()
    {
        using var _ = PinTo(D(2045, 3, 10));
        var payer = $"SAMPLE PAYER {Tag()}";
        var (_, contract, payments) = await Retainer(Business, payer, 1_000_00, D(2045, 1, 1));
        var march = payments.Single(p => p.DueDate == D(2045, 3, 1));
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        await Deposit(Business, 400_00, D(2045, 3, 1), $"ACH {payer}", first);
        await Deposit(Business, 600_00, D(2045, 3, 8), "ACH", second);

        var suggested = (await Suggestions(Business)).Single(s => s.Deposit.TransactionId == first).Suggestions.First(s => s.Payment.Id == march.Id);
        suggested.CanBePartial.ShouldBeTrue();
        // The second deposit is no exact amount yet, and has no name: not suggested.
        (await Suggestions(Business)).ShouldNotContain(s => s.Deposit.TransactionId == second);

        var response = await Match(march.Id, Business, first, partial: true);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        var part = (await response.Content.ReadFromJsonAsync<ExpectedPaymentResponse>(Ct))!;
        part.Status.ShouldBe(ExpectedPaymentStatus.Overdue);
        part.ReceivedCents.ShouldBe(400_00);
        part.RemainingCents.ShouldBe(600_00);
        part.Matches.ShouldHaveSingleItem().Partial.ShouldBeTrue();

        // Now the second is exactly what is still expected.
        var rest = (await Suggestions(Business)).Single(s => s.Deposit.TransactionId == second).Suggestions[0];
        rest.Payment.Id.ShouldBe(march.Id);
        rest.Reasons[0].ShouldBe("Exact amount still expected");
        rest.CanBePartial.ShouldBeFalse();
        var tooMuch = await Match(march.Id, Business, second, partial: true);
        tooMuch.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await tooMuch.Content.ReadFromJsonAsync<ValidationProblemDetails>(Ct))!.Errors.ShouldContainKey("partial");

        (await Match(march.Id, Business, second)).StatusCode.ShouldBe(HttpStatusCode.OK);
        var full = await Payment(contract, march.Id);
        full.Status.ShouldBe(ExpectedPaymentStatus.Received);
        full.ReceivedCents.ShouldBe(1_000_00);
        full.Matches.Select(m => m.TransactionId).ShouldBe([first, second]);

        // Taking the partial one off leaves it received by the full one, less that part.
        (await Unmatch(first, Business)).StatusCode.ShouldBe(HttpStatusCode.OK);
        var after = await Payment(contract, march.Id);
        after.Status.ShouldBe(ExpectedPaymentStatus.Received);
        after.ReceivedCents.ShouldBe(600_00);
    }

    [Fact]
    public async Task A_rejected_suggestion_is_not_shown_again()
    {
        using var _ = PinTo(D(2046, 3, 10));
        var payer = $"SAMPLE PAYER {Tag()}";
        var (_, _, payments) = await Retainer(Business, payer, 765_00, D(2046, 1, 1));
        var march = payments.Single(p => p.DueDate == D(2046, 3, 1));
        var id = Guid.NewGuid();
        await Deposit(Business, 765_00, D(2046, 3, 2), $"ACH {payer}", id);
        (await Suggestions(Business)).Single(s => s.Deposit.TransactionId == id).Suggestions.Select(s => s.Payment.Id).ShouldContain(march.Id);

        (await Reject(Business, id, march.Id)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await Reject(Business, id, march.Id)).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        var left = (await Suggestions(Business)).SingleOrDefault(s => s.Deposit.TransactionId == id)?.Suggestions ?? [];
        left.ShouldNotContain(s => s.Payment.Id == march.Id);
        // It can still be matched by hand.
        (await Deposits(Business)).ShouldContain(d => d.TransactionId == id);
        (await Match(march.Id, Business, id)).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_deposit_the_ledger_moves_to_another_entity_follows_it_and_its_match_is_undone()
    {
        using var _ = PinTo(D(2047, 3, 10));
        var payer = $"SAMPLE PAYER {Tag()}";
        var (_, contract, payments) = await Retainer(Business, payer, 876_00, D(2047, 1, 1));
        var march = payments.Single(p => p.DueDate == D(2047, 3, 1));
        var account = await _client.PostAsJsonAsync("/api/ledger/accounts",
            new CreateAccountRequest(Business, new AccountDetails($"Matching {Tag()}", AccountKind.Checking, "Sample Bank", TestLast4.Next())), Ct);
        var accountId = (await account.Content.ReadFromJsonAsync<AccountResponse>(Ct))!.Id;
        await Track(() => _client.PostAsJsonAsync($"/api/ledger/accounts/{accountId}/statements",
            new StatementFileRequest("statement.csv", $"Date,Description,Amount\n03/01/2047,ACH {payer},876.00\n", null, Signed), Ct));
        var id = (await _client.GetFromJsonAsync<List<TransactionResponse>>($"/api/ledger/transactions?entityId={Business}&accountId={accountId}", Ct))!
            .Single().Id;
        (await Match(march.Id, Business, id)).StatusCode.ShouldBe(HttpStatusCode.OK);

        HttpResponseMessage moved = null!;
        var tracked = await Track(async () => moved = await _client.PostAsJsonAsync($"/api/ledger/transactions/{id}/move",
            new MoveTransactionRequest(Personal), Ct));
        moved.StatusCode.ShouldBe(HttpStatusCode.OK, await moved.Content.ReadAsStringAsync(Ct));
        var move = Sent<TransactionMovedToEntity>(tracked).ShouldHaveSingleItem();
        (move.TenantId, move.TransactionId, move.FromEntityId, move.ToEntityId).ShouldBe((Tenant, id, Business, Personal));
        Sent<PaymentUnmatched>(tracked).ShouldHaveSingleItem().TransactionId.ShouldBe(id);

        (await Payment(contract, march.Id)).Status.ShouldBe(ExpectedPaymentStatus.Overdue);
        (await Deposits(Business)).ShouldNotContain(d => d.TransactionId == id);
        (await Deposits(Personal)).ShouldContain(d => d.TransactionId == id);
        (await Match(march.Id, Business, id)).StatusCode.ShouldBe(HttpStatusCode.NotFound);

        // Delivered again, the move finds nothing left to do.
        var again = await Deliver(new TransactionMovedToEntity(Tenant, id, Business, Personal, DateTimeOffset.UtcNow));
        Sent<PaymentUnmatched>(again).ShouldBeEmpty();
        (await Deposits(Personal)).ShouldContain(d => d.TransactionId == id);
    }

    [Fact]
    public async Task Every_route_is_403_for_a_player_not_on_the_account_and_404_for_another_players_ids()
    {
        using var _ = PinTo(D(2048, 3, 10));
        var payer = $"SAMPLE PAYER {Tag()}";
        var (_, _, payments) = await Retainer(Business, payer, 987_00, D(2048, 1, 1));
        var march = payments.Single(p => p.DueDate == D(2048, 3, 1));
        var id = Guid.NewGuid();
        await Deposit(Business, 987_00, D(2048, 3, 1), $"ACH {payer}", id);

        (await _client.GetAsync($"/api/clients/payment-matches/suggestions?entityId={NotOnAccount}", Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await _client.GetAsync($"/api/clients/deposits?entityId={NotOnAccount}", Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await Match(march.Id, NotOnAccount, id)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await Unmatch(id, NotOnAccount)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await Reject(NotOnAccount, id, march.Id)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);

        // Business's payment and deposit, asked for as Personal's; and unknown ids.
        (await Match(march.Id, Personal, id)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await Match(Guid.NewGuid(), Business, id)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await Match(march.Id, Business, Guid.NewGuid())).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await Reject(Personal, id, march.Id)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await Reject(Business, Guid.NewGuid(), march.Id)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await Reject(Business, id, Guid.NewGuid())).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await Unmatch(Guid.NewGuid(), Business)).StatusCode.ShouldBe(HttpStatusCode.NotFound);

        (await Match(march.Id, Business, id)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await Unmatch(id, Personal)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await Unmatch(id, Business)).StatusCode.ShouldBe(HttpStatusCode.OK);
    }
    [Fact]
    public async Task Deposits_already_in_the_ledger_are_published_once_by_the_backfill_under_their_current_entity()
    {
        using var _ = PinTo(D(2049, 3, 10));
        var payer = $"SAMPLE PAYER {Tag()}";
        var (_, contract, payments) = await Retainer(Business, payer, 555_00, D(2049, 1, 1));
        var march = payments.Single(p => p.DueDate == D(2049, 3, 1));
        var account = await _client.PostAsJsonAsync("/api/ledger/accounts",
            new CreateAccountRequest(Business, new AccountDetails($"Backfill {Tag()}", AccountKind.Checking, "Sample Bank", TestLast4.Next())), Ct);
        var accountId = (await account.Content.ReadFromJsonAsync<AccountResponse>(Ct))!.Id;
        var personalNote = $"SAMPLE REFUND {Tag()}";
        await Track(() => _client.PostAsJsonAsync($"/api/ledger/accounts/{accountId}/statements", new StatementFileRequest("statement.csv",
            $"Date,Description,Amount\n03/02/2049,ACH {payer},555.00\n03/04/2049,{personalNote},12.00\n03/05/2049,Sample Utility,-40.00\n", null, Signed), Ct));
        var rows = (await _client.GetFromJsonAsync<List<TransactionResponse>>($"/api/ledger/transactions?entityId={Business}&accountId={accountId}", Ct))!;
        var deposit = rows.Single(t => t.AmountCents == 555_00).Id;
        var refund = rows.Single(t => t.AmountCents == 12_00).Id;
        var charge = rows.Single(t => t.AmountCents == -40_00).Id;
        await Track(() => _client.PostAsJsonAsync($"/api/ledger/transactions/{refund}/move", new MoveTransactionRequest(Personal), Ct));

        // As if both were recorded before the ledger published TransactionRecorded: Clients never saw them.
        await using (var session = factory.Services.GetRequiredService<IClientsStore>().LightweightSession(Tenant))
        {
            session.Delete<CoinOp.Clients.Deposit>(deposit);
            session.Delete<CoinOp.Clients.Deposit>(refund);
            await session.SaveChangesAsync(Ct);
        }
        (await Deposits(Business)).ShouldNotContain(d => d.TransactionId == deposit);

        var published = 0;
        var tracked = await Track(async () =>
        {
            await using var scope = factory.Services.CreateAsyncScope();
            published = await scope.ServiceProvider.GetRequiredService<RecordedTransactionsBackfillSweep>().RunAsync(Ct);
        });
        var recorded = Sent<TransactionRecorded>(tracked);
        published.ShouldBe(recorded.Count);
        recorded.ShouldAllBe(r => r.TenantId == Tenant && r.AmountCents > 0);
        recorded.ShouldNotContain(r => r.TransactionId == charge);
        var again = recorded.Single(r => r.TransactionId == deposit);
        (again.EntityId, again.AccountId, again.PostedOn, again.Description).ShouldBe((Business, accountId, D(2049, 3, 2), $"ACH {payer}"));
        recorded.Single(r => r.TransactionId == refund).EntityId.ShouldBe(Personal);

        // Clients has them again, each under the entity it is under now, and the old deposit can be matched.
        (await Deposits(Business)).ShouldContain(d => d.TransactionId == deposit);
        (await Deposits(Personal)).ShouldContain(d => d.TransactionId == refund);
        (await Deposits(Business)).ShouldNotContain(d => d.TransactionId == refund);
        (await Suggestions(Business)).Single(s => s.Deposit.TransactionId == deposit).Suggestions[0].Payment.Id.ShouldBe(march.Id);

        // It runs once per account: run again, it publishes nothing.
        var second = await Track(async () =>
        {
            await using var scope = factory.Services.CreateAsyncScope();
            (await scope.ServiceProvider.GetRequiredService<RecordedTransactionsBackfillSweep>().RunAsync(Ct)).ShouldBe(0);
        });
        Sent<TransactionRecorded>(second).ShouldBeEmpty();
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var direct = await scope.ServiceProvider.GetRequiredService<IMessageBus>()
                .InvokeForTenantAsync<RecordedTransactionsBackfilled>(Tenant, new BackfillRecordedTransactions(), Ct);
            direct.AlreadyDone.ShouldBeTrue();
        }

        // A redelivery of a backfilled deposit changes nothing.
        (await Match(march.Id, Business, deposit)).StatusCode.ShouldBe(HttpStatusCode.OK);
        await Deliver(again);
        (await Payment(contract, march.Id)).Status.ShouldBe(ExpectedPaymentStatus.Received);
    }
}
