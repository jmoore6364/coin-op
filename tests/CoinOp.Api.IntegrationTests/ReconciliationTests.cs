using System.Net;
using System.Net.Http.Json;
using CoinOp.Ledger;
using CoinOp.Ledger.Reconciliation;
using CoinOp.Ledger.Statements;
using CoinOp.Ledger.Transactions;
using CoinOp.Ledger.Transfers;
using Microsoft.AspNetCore.Mvc;

namespace CoinOp.Api.IntegrationTests;

// Coins (#14): reconcile and close a month on an account; a closed month refuses changes until reopened.
[Collection(ApiCollection.Name)]
public sealed class ReconciliationTests(ApiFactory factory)
{
    private static readonly Guid Business = Guid.Parse("0b9f6a52-3c1d-4b8e-9a51-0c0f1e7d2a01");
    private static readonly Guid Personal = Guid.Parse("0b9f6a52-3c1d-4b8e-9a51-0c0f1e7d2a02");
    private CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly HttpClient _client = factory.CreateClient();

    private static readonly CsvMapping Signed = CsvPresets.All.Single(p => p.Id == "signed-amount").Mapping;

    // March: -120.00 - 45.10 + 2500.00 = +2334.90. April: -30.00.
    private const string Statement = """
        Date,Description,Amount
        03/02/2026,Sample Software Co,-120.00
        03/05/2026,Sample Diner,-45.10
        03/09/2026,Sample Client payment,2500.00
        04/01/2026,Sample Hosting,-30.00
        """;

    private async Task<Guid> Account(Guid? entity = null)
    {
        var last4 = Random.Shared.Next(0, 10_000).ToString("D4");
        var created = await _client.PostAsJsonAsync("/api/ledger/accounts",
            new CreateAccountRequest(entity ?? Business, new AccountDetails($"Rec {Guid.NewGuid():N}"[..20], AccountKind.Checking, "Sample Bank", last4)), Ct);
        created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync(Ct));
        return (await created.Content.ReadFromJsonAsync<AccountResponse>(Ct))!.Id;
    }

    private Task<HttpResponseMessage> Import(Guid account, string content) =>
        _client.PostAsJsonAsync($"/api/ledger/accounts/{account}/statements", new StatementFileRequest("statement.csv", content, null, Signed), Ct);

    private async Task<Guid> Imported(Guid? entity = null)
    {
        var account = await Account(entity);
        var import = await Import(account, Statement);
        import.StatusCode.ShouldBe(HttpStatusCode.OK, await import.Content.ReadAsStringAsync(Ct));
        return account;
    }

    private async Task<List<AccountPeriodResponse>> Periods(Guid account) =>
        (await _client.GetFromJsonAsync<List<AccountPeriodResponse>>($"/api/ledger/accounts/{account}/periods", Ct))!;

    private Task<HttpResponseMessage> Balance(Guid account, string month, long ending, long? opening = null) =>
        _client.PutAsJsonAsync($"/api/ledger/accounts/{account}/periods/{month}/balance", new StatementBalanceRequest(opening, ending), Ct);

    private async Task<AccountPeriodResponse> Ok(Task<HttpResponseMessage> call)
    {
        var response = await call;
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        return (await response.Content.ReadFromJsonAsync<AccountPeriodResponse>(Ct))!;
    }

    private async Task<string> Conflict(Task<HttpResponseMessage> call)
    {
        var response = await call;
        response.StatusCode.ShouldBe(HttpStatusCode.Conflict, await response.Content.ReadAsStringAsync(Ct));
        return (await response.Content.ReadFromJsonAsync<ProblemDetails>(Ct))!.Title!;
    }

    private Task<HttpResponseMessage> Post(Guid account, string month, string action, object? body = null) =>
        _client.PostAsJsonAsync($"/api/ledger/accounts/{account}/periods/{month}/{action}", body ?? new { }, Ct);

    private Task<HttpResponseMessage> Reopen(Guid account, string month, string reason) =>
        Post(account, month, "reopen", new ReopenPeriodRequest(reason));

    private async Task<List<TransactionResponse>> Transactions(Guid account, string month, Guid? entity = null) =>
        (await _client.GetFromJsonAsync<List<TransactionResponse>>($"/api/ledger/transactions?entityId={entity ?? Business}&accountId={account}&month={month}", Ct))!;

    [Fact]
    public async Task Shows_each_month_with_its_cash_balance_carried_from_the_opening_balance()
    {
        var account = await Imported();

        var periods = await Periods(account);
        periods.Select(p => p.Period).ShouldBe(["2026-04", "2026-03"]);
        periods.ShouldAllBe(p => p.Status == PeriodStatus.Open && p.OpeningCents == null && p.ClosingCents == null);
        periods.Single(p => p.Period == "2026-03").ActivityCents.ShouldBe(233490);
        periods.Single(p => p.Period == "2026-03").RowCount.ShouldBe(3);

        // The first month needs its opening balance entered.
        var noOpening = await Balance(account, "2026-03", 100);
        noOpening.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await noOpening.Content.ReadFromJsonAsync<ValidationProblemDetails>(Ct))!.Errors.ShouldContainKey("openingCents");

        var march = await Ok(Balance(account, "2026-03", ending: 1_233_490, opening: 1_000_000));
        march.OpeningCents.ShouldBe(1_000_000);
        march.OpeningEntered.ShouldBeTrue();
        march.ClosingCents.ShouldBe(1_233_490);
        march.DifferenceCents.ShouldBe(0);
        march.Status.ShouldBe(PeriodStatus.OutOfBalance); // balances, but not marked yet

        // April opens where March closed, so no opening is asked for.
        var april = await Ok(Balance(account, "2026-04", ending: 1_200_000));
        april.OpeningCents.ShouldBe(1_233_490);
        april.OpeningEntered.ShouldBeFalse();
        april.ClosingCents.ShouldBe(1_230_490);
        april.DifferenceCents.ShouldBe(1_200_000 - 1_230_490);
    }

    [Fact]
    public async Task Reconciles_only_when_the_difference_is_zero_then_closes_and_reopens()
    {
        var account = await Imported();
        await Ok(Balance(account, "2026-03", ending: 1_233_000, opening: 1_000_000));

        (await Conflict(Post(account, "2026-03", "close"))).ShouldContain("Reconcile");
        (await Conflict(Post(account, "2026-03", "reconcile"))).ShouldContain("off by -$4.90");

        // The right ending balance reconciles.
        await Ok(Balance(account, "2026-03", ending: 1_233_490));
        var reconciled = await Ok(Post(account, "2026-03", "reconcile"));
        reconciled.Status.ShouldBe(PeriodStatus.Reconciled);
        reconciled.ReconciledAt.ShouldNotBeNull();

        var closed = await Ok(Post(account, "2026-03", "close"));
        closed.Status.ShouldBe(PeriodStatus.Closed);
        closed.ClosedAt.ShouldNotBeNull();
        (await Conflict(Post(account, "2026-03", "close"))).ShouldContain("already closed");
        (await Conflict(Balance(account, "2026-03", ending: 1))).ShouldContain("closed");

        // Reopening needs a reason, and leaves the month reconciled.
        (await Reopen(account, "2026-03", " ")).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        var reopened = await Ok(Reopen(account, "2026-03", "Late fee to add"));
        reopened.Status.ShouldBe(PeriodStatus.Reconciled);
        reopened.ReopenReason.ShouldBe("Late fee to add");
        reopened.ClosedAt.ShouldBeNull();
        (await Conflict(Reopen(account, "2026-03", "Again"))).ShouldContain("not closed");

        // A new row in the month undoes the reconciliation.
        (await Import(account, "Date,Description,Amount\n03/20/2026,Sample Bank fee,-4.90")).StatusCode.ShouldBe(HttpStatusCode.OK);
        var march = (await Periods(account)).Single(p => p.Period == "2026-03");
        march.Status.ShouldBe(PeriodStatus.OutOfBalance);
        march.DifferenceCents.ShouldBe(490);
    }

    [Fact]
    public async Task A_closed_month_refuses_imports_categorizing_and_moves_until_reopened()
    {
        var account = await Imported();
        await Ok(Balance(account, "2026-03", ending: 1_233_490, opening: 1_000_000));
        await Ok(Post(account, "2026-03", "reconcile"));
        await Ok(Post(account, "2026-03", "close"));
        var diner = (await Transactions(account, "2026-03")).Single(t => t.Description == "Sample Diner");

        // A new row for March is refused, and nothing in the file is imported, April's row included.
        (await Conflict(Import(account, "Date,Description,Amount\n03/21/2026,Sample Late fee,-5.00\n04/02/2026,Sample Coffee,-3.00")))
            .ShouldContain("March 2026 is closed");
        (await Transactions(account, "2026-04")).ShouldNotContain(t => t.Description == "Sample Coffee");
        // Re-importing rows already there is fine: nothing new lands in March.
        (await Import(account, Statement)).StatusCode.ShouldBe(HttpStatusCode.OK);

        (await Conflict(_client.PutAsJsonAsync($"/api/ledger/transactions/{diner.Id}/lines",
            new CategorizeRequest([new CategoryLine("Meals", -4510)]), Ct))).ShouldContain("closed");
        (await Conflict(_client.PostAsJsonAsync($"/api/ledger/transactions/{diner.Id}/move", new MoveTransactionRequest(Personal), Ct)))
            .ShouldContain("closed");

        // April is still open.
        var hosting = (await Transactions(account, "2026-04")).Single();
        (await _client.PutAsJsonAsync($"/api/ledger/transactions/{hosting.Id}/lines",
            new CategorizeRequest([new CategoryLine("Software", -3000)]), Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);

        await Ok(Reopen(account, "2026-03", "Recategorize the diner"));
        (await _client.PutAsJsonAsync($"/api/ledger/transactions/{diner.Id}/lines",
            new CategorizeRequest([new CategoryLine("Meals", -4510)]), Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        // Categorizing doesn't move the balance: March stays reconciled.
        (await Periods(account)).Single(p => p.Period == "2026-03").Status.ShouldBe(PeriodStatus.Reconciled);
    }

    [Fact]
    public async Task A_closed_month_refuses_marking_a_business_charge()
    {
        var account = await Imported(Personal);
        await Ok(Balance(account, "2026-03", ending: 233_490, opening: 0));
        await Ok(Post(account, "2026-03", "reconcile"));
        await Ok(Post(account, "2026-03", "close"));
        var diner = (await Transactions(account, "2026-03", Personal)).Single(t => t.Description == "Sample Diner");

        (await Conflict(_client.PostAsJsonAsync($"/api/ledger/transactions/{diner.Id}/business-charge",
            new BusinessChargeRequest(Business, null), Ct))).ShouldContain("closed");
    }

    [Fact]
    public async Task A_change_in_an_earlier_month_puts_a_reconciled_month_out_of_balance()
    {
        var account = await Imported();
        await Ok(Balance(account, "2026-03", ending: 1_233_490, opening: 1_000_000));
        await Ok(Balance(account, "2026-04", ending: 1_230_490));
        (await Ok(Post(account, "2026-04", "reconcile"))).Status.ShouldBe(PeriodStatus.Reconciled);

        // March gets a new opening balance: April's carried opening moves with it.
        await Ok(Balance(account, "2026-03", ending: 1_233_590, opening: 1_000_100));
        var april = (await Periods(account)).Single(p => p.Period == "2026-04");
        april.OpeningCents.ShouldBe(1_233_590);
        april.Status.ShouldBe(PeriodStatus.OutOfBalance);
        (await Conflict(Post(account, "2026-04", "close"))).ShouldContain("Reconcile");
    }

    [Fact]
    public async Task Unknown_accounts_and_bad_months_are_refused()
    {
        var account = await Imported();

        (await _client.GetAsync($"/api/ledger/accounts/{Guid.NewGuid()}/periods", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await Balance(Guid.NewGuid(), "2026-03", 1, 1)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await Balance(account, "2026-13", 1, 1)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await Balance(account, "2026-03", PeriodBalances.MaxBalanceCents + 1, 0)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await Post(account, "march", "close")).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await Conflict(Post(account, "2026-05", "reconcile"))).ShouldContain("ending balance");
        (await Reopen(account, "2026-03", new string('x', PeriodBalances.MaxReasonLength + 1))).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }
}
