using System.Net;
using System.Net.Http.Json;
using CoinOp.Ledger;
using CoinOp.Ledger.Statements;
using CoinOp.Ledger.Transfers;
using Marten;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;

namespace CoinOp.Api.IntegrationTests;

// Coins (#13): typed transfers between a business and Personal. Both sides in one event; each side's totals its own.
[Collection(ApiCollection.Name)]
public sealed class TransfersTests(ApiFactory factory)
{
    private static readonly Guid Business = Guid.Parse("0b9f6a52-3c1d-4b8e-9a51-0c0f1e7d2a01");
    private static readonly Guid Personal = Guid.Parse("0b9f6a52-3c1d-4b8e-9a51-0c0f1e7d2a02");
    private CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly HttpClient _client = factory.CreateClient();

    private static readonly CsvMapping Signed = CsvPresets.All.Single(p => p.Id == "signed-amount").Mapping;

    // Each test works in its own month far from the other tests' months, so totals can be compared as deltas.
    private static DateOnly Day(int month, int day) => new(2031, month, day);

    private async Task<long> TransferTotal(Guid entity, DateOnly day, string category)
    {
        var totals = (await _client.GetFromJsonAsync<CategoryTotalsResponse>(
            $"/api/ledger/category-totals?entityId={entity}&month={day:yyyy-MM}&accountId={LedgerModule.TransferAccountId}", Ct))!;
        return totals.Categories.SingleOrDefault(c => c.Category == category)?.Cents ?? 0;
    }

    private Task<HttpResponseMessage> Create(TransferKind kind, DateOnly on, long? cents = null, decimal? miles = null, Guid? business = null, Guid? personal = null) =>
        _client.PostAsJsonAsync("/api/ledger/transfers",
            new CreateTransferRequest(kind, business ?? Business, personal ?? Personal, on, cents, miles, "Sample note"), Ct);

    private async Task<TransferResponse> CreateOk(TransferKind kind, DateOnly on, long? cents = null, decimal? miles = null)
    {
        var response = await Create(kind, on, cents, miles);
        response.StatusCode.ShouldBe(HttpStatusCode.Created, await response.Content.ReadAsStringAsync(Ct));
        return (await response.Content.ReadFromJsonAsync<TransferResponse>(Ct))!;
    }

    private async Task<List<TransferResponse>> List(Guid entity, bool owedOnly = false) =>
        (await _client.GetFromJsonAsync<List<TransferResponse>>($"/api/ledger/transfers?entityId={entity}&owedOnly={owedOnly}", Ct))!;

    [Fact]
    public async Task A_contribution_posts_both_sides_in_one_event_and_each_entity_sees_its_own_side()
    {
        var on = Day(1, 15);
        var businessBefore = await TransferTotal(Business, on, "Owner contribution");
        var personalBefore = await TransferTotal(Personal, on, "Owner contribution");

        var t = await CreateOk(TransferKind.OwnerContribution, on, 500000);
        t.Status.ShouldBe(TransferStatus.Posted);
        t.BusinessCents.ShouldBe(500000);
        t.PersonalCents.ShouldBe(-500000);

        (await TransferTotal(Business, on, "Owner contribution")).ShouldBe(businessBefore + 500000);
        (await TransferTotal(Personal, on, "Owner contribution")).ShouldBe(personalBefore - 500000);
        (await List(Business)).ShouldContain(x => x.Id == t.Id);
        (await List(Personal)).ShouldContain(x => x.Id == t.Id);
        // A month with only transfers is still a month with totals to show.
        (await _client.GetFromJsonAsync<List<string>>($"/api/ledger/transactions/months?entityId={Business}", Ct))!.ShouldContain("2031-01");

        // One stream, one event, both entities.
        var store = factory.Services.GetRequiredService<ILedgerStore>();
        await using var session = store.QuerySession("local");
        var events = await session.Events.FetchStreamAsync(t.Id, token: Ct);
        var recorded = events.ShouldHaveSingleItem().Data.ShouldBeOfType<TransferRecorded>();
        recorded.BusinessEntityId.ShouldBe(Business);
        recorded.PersonalEntityId.ShouldBe(Personal);

        (await _client.GetFromJsonAsync<TransferResponse>($"/api/ledger/transfers/{t.Id}", Ct))!.AmountCents.ShouldBe(500000);
    }

    [Fact]
    public async Task A_distribution_takes_from_the_business_and_gives_to_personal()
    {
        var on = Day(2, 3);
        var businessBefore = await TransferTotal(Business, on, "Owner distribution");
        var personalBefore = await TransferTotal(Personal, on, "Owner distribution");

        var t = await CreateOk(TransferKind.OwnerDistribution, on, 120050);

        t.BusinessCents.ShouldBe(-120050);
        t.PersonalCents.ShouldBe(120050);
        (await TransferTotal(Business, on, "Owner distribution")).ShouldBe(businessBefore - 120050);
        (await TransferTotal(Personal, on, "Owner distribution")).ShouldBe(personalBefore + 120050);

        // Paying is only for what is owed.
        (await _client.PostAsJsonAsync($"/api/ledger/transfers/{t.Id}/paid", new MarkPaidRequest(null), Ct)).StatusCode.ShouldBe(HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task A_reimbursement_is_owed_until_marked_paid()
    {
        var on = Day(3, 9);
        var t = await CreateOk(TransferKind.Reimbursement, on, 4599);
        t.Status.ShouldBe(TransferStatus.Owed);
        t.BusinessCents.ShouldBe(-4599);
        (await List(Business, owedOnly: true)).ShouldContain(x => x.Id == t.Id);

        // Never paid before the day it was owed.
        var early = await _client.PostAsJsonAsync($"/api/ledger/transfers/{t.Id}/paid", new MarkPaidRequest(Day(3, 8)), Ct);
        early.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await early.Content.ReadFromJsonAsync<ValidationProblemDetails>(Ct))!.Errors.Keys.ShouldContain("paidOn");
        (await _client.GetFromJsonAsync<TransferResponse>($"/api/ledger/transfers/{t.Id}", Ct))!.Status.ShouldBe(TransferStatus.Owed);

        var paid = await _client.PostAsJsonAsync($"/api/ledger/transfers/{t.Id}/paid", new MarkPaidRequest(Day(3, 20)), Ct);
        paid.StatusCode.ShouldBe(HttpStatusCode.OK, await paid.Content.ReadAsStringAsync(Ct));
        var after = (await paid.Content.ReadFromJsonAsync<TransferResponse>(Ct))!;
        after.Status.ShouldBe(TransferStatus.Paid);
        after.PaidOn.ShouldBe(Day(3, 20));

        (await List(Business, owedOnly: true)).ShouldNotContain(x => x.Id == t.Id);
        (await List(Personal)).Single(x => x.Id == t.Id).Status.ShouldBe(TransferStatus.Paid);
        (await _client.PostAsJsonAsync($"/api/ledger/transfers/{t.Id}/paid", new MarkPaidRequest(null), Ct)).StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await _client.PostAsJsonAsync($"/api/ledger/transfers/{Guid.NewGuid()}/paid", new MarkPaidRequest(null), Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Mileage_is_miles_times_the_rate_that_applies_on_the_day()
    {
        var original = (await _client.GetFromJsonAsync<MileageRatesResponse>("/api/ledger/mileage-rates", Ct))!;
        try
        {
            var put = await _client.PutAsJsonAsync("/api/ledger/mileage-rates",
                new MileageRatesRequest([new MileageRate(Day(4, 1), 75), new MileageRate(new DateOnly(2000, 1, 1), 60)]), Ct);
            put.StatusCode.ShouldBe(HttpStatusCode.OK, await put.Content.ReadAsStringAsync(Ct));
            (await put.Content.ReadFromJsonAsync<MileageRatesResponse>(Ct))!.Rates.First().From.ShouldBe(new DateOnly(2000, 1, 1));

            var before = await CreateOk(TransferKind.Mileage, Day(3, 31), miles: 10.5m);
            before.CentsPerMile.ShouldBe(60);
            before.AmountCents.ShouldBe(630);

            var on = Day(4, 2);
            var personalBefore = await TransferTotal(Personal, on, "Mileage");
            var trip = await CreateOk(TransferKind.Mileage, on, miles: 12.3m);
            trip.CentsPerMile.ShouldBe(75);
            trip.Miles.ShouldBe(12.3m);
            trip.AmountCents.ShouldBe(923); // 922.5 rounds up
            trip.Status.ShouldBe(TransferStatus.Owed);
            (await TransferTotal(Personal, on, "Mileage")).ShouldBe(personalBefore + 923);

            var bad = await Create(TransferKind.Mileage, on, miles: 1.25m);
            bad.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
            (await bad.Content.ReadFromJsonAsync<ValidationProblemDetails>(Ct))!.Errors.ShouldContainKey("miles");

            (await _client.PutAsJsonAsync("/api/ledger/mileage-rates", new MileageRatesRequest([]), Ct)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
            (await _client.PutAsJsonAsync("/api/ledger/mileage-rates", new MileageRatesRequest([new MileageRate(Day(4, 1), 0)]), Ct)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);

            // Before the first rate, no mileage can be worked out.
            await _client.PutAsJsonAsync("/api/ledger/mileage-rates", new MileageRatesRequest([new MileageRate(Day(4, 1), 75)]), Ct);
            (await Create(TransferKind.Mileage, Day(3, 1), miles: 5)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        }
        finally
        {
            if (!original.IsDefault)
                await _client.PutAsJsonAsync("/api/ledger/mileage-rates", new MileageRatesRequest(original.Rates), Ct);
            else
                await _client.PutAsJsonAsync("/api/ledger/mileage-rates", new MileageRatesRequest([TransferRules.PlaceholderRate]), Ct);
        }
    }

    [Fact]
    public async Task Bad_transfers_are_refused()
    {
        var on = Day(5, 1);
        async Task<string> Refused(HttpResponseMessage r)
        {
            r.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
            return string.Join(",", (await r.Content.ReadFromJsonAsync<ValidationProblemDetails>(Ct))!.Errors.Keys);
        }

        (await Refused(await Create(TransferKind.OwnerContribution, on, 0))).ShouldContain("amountCents");
        (await Refused(await Create(TransferKind.OwnerContribution, on, -100))).ShouldContain("amountCents");
        // The sides must be a business and Personal, not the same entity twice.
        (await Refused(await Create(TransferKind.OwnerContribution, on, 100, business: Personal))).ShouldContain("businessEntityId");
        (await Refused(await Create(TransferKind.OwnerContribution, on, 100, personal: Business))).ShouldContain("personalEntityId");
        (await Create(TransferKind.OwnerContribution, on, 100, business: Guid.NewGuid())).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await _client.GetAsync($"/api/ledger/transfers?entityId={Guid.NewGuid()}", Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await _client.GetAsync($"/api/ledger/transfers/{Guid.NewGuid()}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task A_business_charge_on_a_personal_card_becomes_a_reimbursement_owed_by_the_business()
    {
        var created = await _client.PostAsJsonAsync("/api/ledger/accounts",
            new CreateAccountRequest(Personal, new AccountDetails($"Card {Guid.NewGuid():N}"[..20], AccountKind.CreditCard, "Sample Card",
                Random.Shared.Next(0, 10_000).ToString("D4"))), Ct);
        var card = (await created.Content.ReadFromJsonAsync<AccountResponse>(Ct))!;
        const string june = """
            Date,Description,Amount
            06/04/2031,Sample Office Supply,-89.99
            06/09/2031,Sample Refund,15.00
            """;
        (await _client.PostAsJsonAsync($"/api/ledger/accounts/{card.Id}/statements", new StatementFileRequest("june.csv", june, null, Signed), Ct))
            .StatusCode.ShouldBe(HttpStatusCode.OK);
        var rows = (await _client.GetFromJsonAsync<List<TransactionResponse>>($"/api/ledger/transactions?entityId={Personal}&accountId={card.Id}", Ct))!;
        var charge = rows.Single(r => r.Description == "Sample Office Supply");
        var refund = rows.Single(r => r.Description == "Sample Refund");
        charge.ReimbursementId.ShouldBeNull();

        var on = Day(6, 4);
        var businessBefore = await TransferTotal(Business, on, "Reimbursement");
        var personalBefore = await TransferTotal(Personal, on, "Reimbursement");

        var mark = await _client.PostAsJsonAsync($"/api/ledger/transactions/{charge.Id}/business-charge", new BusinessChargeRequest(Business, null), Ct);
        mark.StatusCode.ShouldBe(HttpStatusCode.Created, await mark.Content.ReadAsStringAsync(Ct));
        var r = (await mark.Content.ReadFromJsonAsync<TransferResponse>(Ct))!;
        r.Kind.ShouldBe(TransferKind.Reimbursement);
        r.Status.ShouldBe(TransferStatus.Owed);
        r.AmountCents.ShouldBe(8999);
        r.On.ShouldBe(on);
        r.Memo.ShouldBe("Sample Office Supply");
        r.SourceTransactionId.ShouldBe(charge.Id);

        // The charge stays on Personal's card; Personal is owed it back, and the business carries the cost.
        var after = (await _client.GetFromJsonAsync<TransactionResponse>($"/api/ledger/transactions/{charge.Id}", Ct))!;
        after.EntityId.ShouldBe(Personal);
        after.ReimbursementId.ShouldBe(r.Id);
        after.ReimbursementStatus.ShouldBe(TransferStatus.Owed);
        (await TransferTotal(Personal, on, "Reimbursement")).ShouldBe(personalBefore + 8999);
        (await TransferTotal(Business, on, "Reimbursement")).ShouldBe(businessBefore - 8999);
        (await List(Business, owedOnly: true)).ShouldContain(x => x.Id == r.Id);

        // Once only; and only for a charge, to a business.
        (await _client.PostAsJsonAsync($"/api/ledger/transactions/{charge.Id}/business-charge", new BusinessChargeRequest(Business, null), Ct))
            .StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await _client.PostAsJsonAsync($"/api/ledger/transactions/{refund.Id}/business-charge", new BusinessChargeRequest(Business, null), Ct))
            .StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await _client.PostAsJsonAsync($"/api/ledger/transactions/{refund.Id}/business-charge", new BusinessChargeRequest(Personal, null), Ct))
            .StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await _client.PostAsJsonAsync($"/api/ledger/transactions/{Guid.NewGuid()}/business-charge", new BusinessChargeRequest(Business, null), Ct))
            .StatusCode.ShouldBe(HttpStatusCode.NotFound);

        // Paid: shows on the transaction too. Left out, the day paid is today, or the charge's own day while that is ahead.
        var paid = await _client.PostAsJsonAsync($"/api/ledger/transfers/{r.Id}/paid", new MarkPaidRequest(null), Ct);
        paid.StatusCode.ShouldBe(HttpStatusCode.OK);
        var today = DateOnly.FromDateTime(TimeProvider.System.GetLocalNow().DateTime);
        (await paid.Content.ReadFromJsonAsync<TransferResponse>(Ct))!.PaidOn.ShouldBe(today < on ? on : today);
        (await _client.GetFromJsonAsync<TransactionResponse>($"/api/ledger/transactions/{charge.Id}", Ct))!.ReimbursementStatus.ShouldBe(TransferStatus.Paid);
    }

    [Fact]
    public async Task A_charge_on_a_business_account_cannot_be_a_business_charge()
    {
        var created = await _client.PostAsJsonAsync("/api/ledger/accounts",
            new CreateAccountRequest(Business, new AccountDetails($"Biz {Guid.NewGuid():N}"[..20], AccountKind.CreditCard, "Sample Card",
                Random.Shared.Next(0, 10_000).ToString("D4"))), Ct);
        var card = (await created.Content.ReadFromJsonAsync<AccountResponse>(Ct))!;
        (await _client.PostAsJsonAsync($"/api/ledger/accounts/{card.Id}/statements",
            new StatementFileRequest("j.csv", "Date,Description,Amount\n07/01/2031,Sample Lunch,-20.00\n", null, Signed), Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        var lunch = (await _client.GetFromJsonAsync<List<TransactionResponse>>($"/api/ledger/transactions?entityId={Business}&accountId={card.Id}", Ct))!.Single();

        (await _client.PostAsJsonAsync($"/api/ledger/transactions/{lunch.Id}/business-charge", new BusinessChargeRequest(Business, null), Ct))
            .StatusCode.ShouldBe(HttpStatusCode.BadRequest);

        // Moved to Personal it is still on the business card: a personal charge on the business card, not a reimbursement.
        (await _client.PostAsJsonAsync($"/api/ledger/transactions/{lunch.Id}/move", new MoveTransactionRequest(Personal), Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await _client.PostAsJsonAsync($"/api/ledger/transactions/{lunch.Id}/business-charge", new BusinessChargeRequest(Business, null), Ct))
            .StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task A_business_charge_cannot_also_be_moved_to_the_business()
    {
        var created = await _client.PostAsJsonAsync("/api/ledger/accounts",
            new CreateAccountRequest(Personal, new AccountDetails($"Card {Guid.NewGuid():N}"[..20], AccountKind.CreditCard, "Sample Card",
                Random.Shared.Next(0, 10_000).ToString("D4"))), Ct);
        var card = (await created.Content.ReadFromJsonAsync<AccountResponse>(Ct))!;
        (await _client.PostAsJsonAsync($"/api/ledger/accounts/{card.Id}/statements",
            new StatementFileRequest("m.csv", "Date,Description,Amount\n05/02/2031,Sample Printer Ink,-30.00\n", null, Signed), Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        var ink = (await _client.GetFromJsonAsync<List<TransactionResponse>>($"/api/ledger/transactions?entityId={Personal}&accountId={card.Id}", Ct))!.Single();

        (await _client.PostAsJsonAsync($"/api/ledger/transactions/{ink.Id}/business-charge", new BusinessChargeRequest(Business, null), Ct))
            .StatusCode.ShouldBe(HttpStatusCode.Created);

        // The business already carries the cost through the reimbursement: moving the charge too would count it twice.
        (await _client.PostAsJsonAsync($"/api/ledger/transactions/{ink.Id}/move", new MoveTransactionRequest(Business), Ct))
            .StatusCode.ShouldBe(HttpStatusCode.Conflict);
        var after = (await _client.GetFromJsonAsync<TransactionResponse>($"/api/ledger/transactions/{ink.Id}", Ct))!;
        after.EntityId.ShouldBe(Personal);
        after.ReimbursementStatus.ShouldBe(TransferStatus.Owed);
    }

    [Fact]
    public async Task A_moved_charge_loses_its_no_receipt_needed_mark()
    {
        var created = await _client.PostAsJsonAsync("/api/ledger/accounts",
            new CreateAccountRequest(Personal, new AccountDetails($"Card {Guid.NewGuid():N}"[..20], AccountKind.CreditCard, "Sample Card",
                Random.Shared.Next(0, 10_000).ToString("D4"))), Ct);
        var card = (await created.Content.ReadFromJsonAsync<AccountResponse>(Ct))!;
        (await _client.PostAsJsonAsync($"/api/ledger/accounts/{card.Id}/statements",
            new StatementFileRequest("n.csv", "Date,Description,Amount\n08/02/2031,Sample Parking,-6.00\n", null, Signed), Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        var parking = (await _client.GetFromJsonAsync<List<TransactionResponse>>($"/api/ledger/transactions?entityId={Personal}&accountId={card.Id}", Ct))!.Single();

        var marked = await _client.PutAsync($"/api/ledger/transactions/{parking.Id}/no-receipt-needed", null, Ct);
        marked.StatusCode.ShouldBe(HttpStatusCode.OK, await marked.Content.ReadAsStringAsync(Ct));
        (await marked.Content.ReadFromJsonAsync<TransactionResponse>(Ct))!.NoReceiptNeeded.ShouldBeTrue();

        // Personal said it needs no receipt; the business decides that for itself.
        var moved = await _client.PostAsJsonAsync($"/api/ledger/transactions/{parking.Id}/move", new MoveTransactionRequest(Business), Ct);
        moved.StatusCode.ShouldBe(HttpStatusCode.OK, await moved.Content.ReadAsStringAsync(Ct));
        var after = (await moved.Content.ReadFromJsonAsync<TransactionResponse>(Ct))!;
        after.EntityId.ShouldBe(Business);
        after.NoReceiptNeeded.ShouldBeFalse();
    }
}
