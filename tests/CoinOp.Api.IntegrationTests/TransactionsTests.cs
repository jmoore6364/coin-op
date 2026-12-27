using System.Net;
using System.Net.Http.Json;
using CoinOp.Ledger;
using CoinOp.Ledger.Statements;
using CoinOp.Ledger.Transactions;
using Marten;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;

namespace CoinOp.Api.IntegrationTests;

// Coins (#12): the transaction stream (categorize, split, move between entities) and its projections.
[Collection(ApiCollection.Name)]
public sealed class TransactionsTests(ApiFactory factory)
{
    private static readonly Guid Business = Guid.Parse("0b9f6a52-3c1d-4b8e-9a51-0c0f1e7d2a01");
    private static readonly Guid Personal = Guid.Parse("0b9f6a52-3c1d-4b8e-9a51-0c0f1e7d2a02");
    private CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly HttpClient _client = factory.CreateClient();

    private static readonly CsvMapping Signed = CsvPresets.All.Single(p => p.Id == "signed-amount").Mapping;

    private const string March = """
        Date,Description,Amount
        03/02/2026,Sample Software Co,-120.00
        03/05/2026,Sample Diner,-45.10
        03/09/2026,Sample Client payment,2500.00
        04/01/2026,Sample Hosting,-30.00
        """;

    private async Task<(Guid Account, List<TransactionResponse> Rows)> Imported()
    {
        var last4 = Random.Shared.Next(0, 10_000).ToString("D4");
        var created = await _client.PostAsJsonAsync("/api/ledger/accounts",
            new CreateAccountRequest(Business, new AccountDetails($"Stream {Guid.NewGuid():N}", AccountKind.CreditCard, "Sample Card", last4)), Ct);
        var account = (await created.Content.ReadFromJsonAsync<AccountResponse>(Ct))!;
        var import = await _client.PostAsJsonAsync($"/api/ledger/accounts/{account.Id}/statements",
            new StatementFileRequest("march.csv", March, null, Signed), Ct);
        import.StatusCode.ShouldBe(HttpStatusCode.OK, await import.Content.ReadAsStringAsync(Ct));
        return (account.Id, await List(Business, account.Id, "2026-03"));
    }

    private async Task<List<TransactionResponse>> List(Guid entity, Guid? account, string? month)
    {
        var url = $"/api/ledger/transactions?entityId={entity}";
        if (account is { } a) url += $"&accountId={a}";
        if (month is not null) url += $"&month={month}";
        return (await _client.GetFromJsonAsync<List<TransactionResponse>>(url, Ct))!;
    }

    private async Task<CategoryTotalsResponse> Totals(Guid entity, Guid account, string month) =>
        (await _client.GetFromJsonAsync<CategoryTotalsResponse>($"/api/ledger/category-totals?entityId={entity}&month={month}&accountId={account}", Ct))!;

    private Task<HttpResponseMessage> Categorize(Guid id, params CategoryLine[] lines) =>
        _client.PutAsJsonAsync($"/api/ledger/transactions/{id}/lines", new CategorizeRequest([.. lines]), Ct);

    private async Task<TransactionResponse> CategorizeOk(Guid id, params CategoryLine[] lines)
    {
        var response = await Categorize(id, lines);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        return (await response.Content.ReadFromJsonAsync<TransactionResponse>(Ct))!;
    }

    private Task<HttpResponseMessage> Move(Guid id, Guid entity) =>
        _client.PostAsJsonAsync($"/api/ledger/transactions/{id}/move", new MoveTransactionRequest(entity), Ct);

    private static long Of(CategoryTotalsResponse totals, string? category) =>
        totals.Categories.SingleOrDefault(c => c.Category == category)?.Cents ?? 0;

    [Fact]
    public async Task Imported_rows_become_transactions_listed_per_month_and_account()
    {
        var (account, march) = await Imported();

        march.Count.ShouldBe(3);
        march.Select(t => t.PostedOn).ShouldBe([new DateOnly(2026, 3, 9), new DateOnly(2026, 3, 5), new DateOnly(2026, 3, 2)]);
        march.ShouldAllBe(t => t.Lines.Count == 0 && t.EntityId == Business && t.HomeEntityId == Business && t.AccountId == account);
        march.Single(t => t.Description == "Sample Diner").AmountCents.ShouldBe(-4510);

        (await List(Business, account, null)).Count.ShouldBe(4);
        (await _client.GetFromJsonAsync<List<string>>($"/api/ledger/transactions/months?entityId={Business}&accountId={account}", Ct))
            .ShouldBe(["2026-04", "2026-03"]);

        var totals = await Totals(Business, account, "2026-03");
        totals.Categories.Single().Category.ShouldBeNull();
        totals.Categories.Single().Cents.ShouldBe(250000 - 12000 - 4510);
        totals.Categories.Single().Lines.ShouldBe(3);
    }

    [Fact]
    public async Task Categorize_recategorize_and_split_keep_the_totals_exact()
    {
        var (account, march) = await Imported();
        var software = march.Single(t => t.Description == "Sample Software Co");
        var diner = march.Single(t => t.Description == "Sample Diner");
        var income = march.Single(t => t.Description == "Sample Client payment");

        // Category names are matched ignoring case and stored as the set spells them.
        (await CategorizeOk(software.Id, new CategoryLine("software", -12000))).Lines.ShouldBe([new CategoryLine("Software", -12000)]);
        await CategorizeOk(income.Id, new CategoryLine("Income", 250000));
        await CategorizeOk(diner.Id, new CategoryLine("Travel", -4510));
        // Recategorize: the old category gives the amount back.
        await CategorizeOk(diner.Id, new CategoryLine("Meals", -4510));

        var totals = await Totals(Business, account, "2026-03");
        Of(totals, "Software").ShouldBe(-12000);
        Of(totals, "Meals").ShouldBe(-4510);
        Of(totals, "Income").ShouldBe(250000);
        totals.Categories.ShouldNotContain(c => c.Category == "Travel" || c.Category == null);
        totals.InCents.ShouldBe(250000);
        totals.OutCents.ShouldBe(-16510);

        // Split the software charge: the cents add up exactly.
        var split = await CategorizeOk(software.Id, new CategoryLine("Software", -8001), new CategoryLine("Office", -3999));
        split.Lines.Sum(l => l.AmountCents).ShouldBe(-12000);
        totals = await Totals(Business, account, "2026-03");
        Of(totals, "Software").ShouldBe(-8001);
        Of(totals, "Office").ShouldBe(-3999);

        // Clearing puts it back to uncategorized.
        await CategorizeOk(software.Id);
        totals = await Totals(Business, account, "2026-03");
        Of(totals, null).ShouldBe(-12000);
        totals.Categories.ShouldNotContain(c => c.Category == "Office");

        // The stream holds every change.
        var store = factory.Services.GetRequiredService<ILedgerStore>();
        await using var session = store.QuerySession("local");
        var events = await session.Events.FetchStreamAsync(AccountPeriod.StreamId(account, "2026-03"), token: Ct);
        events.Count(e => e.Data is TransactionCategorized).ShouldBe(6);
    }

    [Fact]
    public async Task A_refund_in_a_category_shows_as_money_in_without_hiding_the_charge()
    {
        var (account, march) = await Imported();
        var software = march.Single(t => t.Description == "Sample Software Co");
        var income = march.Single(t => t.Description == "Sample Client payment");
        await CategorizeOk(software.Id, new CategoryLine("Software", -12000));
        // Not a real refund, but a positive line under the same category does the same thing to the totals.
        await CategorizeOk(income.Id, new CategoryLine("Software", 2000), new CategoryLine("Income", 248000));

        var totals = await Totals(Business, account, "2026-03");
        var row = totals.Categories.Single(c => c.Category == "Software");
        row.Cents.ShouldBe(-10000);
        row.InCents.ShouldBe(2000);
        row.OutCents.ShouldBe(-12000);
        totals.InCents.ShouldBe(250000);
        totals.OutCents.ShouldBe(-16510);

        // Taking the positive line away leaves only the charge.
        await CategorizeOk(income.Id, new CategoryLine("Income", 250000));
        row = (await Totals(Business, account, "2026-03")).Categories.Single(c => c.Category == "Software");
        row.InCents.ShouldBe(0);
        row.OutCents.ShouldBe(-12000);
    }

    [Fact]
    public async Task Splits_that_do_not_add_up_or_unknown_categories_are_refused()
    {
        var (_, march) = await Imported();
        var software = march.Single(t => t.Description == "Sample Software Co");

        async Task<string> Refused(params CategoryLine[] lines)
        {
            var response = await Categorize(software.Id, lines);
            response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
            return (await response.Content.ReadFromJsonAsync<ValidationProblemDetails>(Ct))!.Errors["lines"][0];
        }

        (await Refused(new CategoryLine("Software", -8000), new CategoryLine("Office", -3999))).ShouldContain("add up to -119.99");
        (await Refused(new CategoryLine("Groceries", -12000))).ShouldContain("not one of this player's categories");
        (await Refused(new CategoryLine("Software", -12100), new CategoryLine("Office", 100))).ShouldContain("same sign");
        (await Refused(new CategoryLine("Software", -6000), new CategoryLine("software", -6000))).ShouldContain("more than one line");
        (await Categorize(Guid.NewGuid(), new CategoryLine("Software", 1))).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Moving_to_another_entity_moves_the_transaction_and_its_totals()
    {
        var (account, march) = await Imported();
        var diner = march.Single(t => t.Description == "Sample Diner");
        await CategorizeOk(diner.Id, new CategoryLine("Meals", -4510));

        var move = await Move(diner.Id, Personal);
        move.StatusCode.ShouldBe(HttpStatusCode.OK, await move.Content.ReadAsStringAsync(Ct));
        var moved = (await move.Content.ReadFromJsonAsync<TransactionResponse>(Ct))!;
        moved.EntityId.ShouldBe(Personal);
        moved.HomeEntityId.ShouldBe(Business);
        moved.Lines.ShouldBeEmpty();

        // It shows only under the new entity, and the totals follow it.
        (await List(Business, account, "2026-03")).ShouldNotContain(t => t.Id == diner.Id);
        (await List(Personal, account, "2026-03")).Single().Id.ShouldBe(diner.Id);
        Of(await Totals(Business, account, "2026-03"), "Meals").ShouldBe(0);
        var personal = await Totals(Personal, account, "2026-03");
        personal.Categories.ShouldBe([new CategoryTotal(null, -4510, 1, 0, -4510)]);

        // Under Personal it takes Personal's categories.
        (await Categorize(diner.Id, new CategoryLine("Meals", -4510))).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        await CategorizeOk(diner.Id, new CategoryLine("Dining", -4510));
        Of(await Totals(Personal, account, "2026-03"), "Dining").ShouldBe(-4510);

        (await Move(diner.Id, Personal)).StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await Move(diner.Id, Guid.NewGuid())).StatusCode.ShouldBe(HttpStatusCode.Forbidden);

        // And back again.
        (await Move(diner.Id, Business)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await Totals(Personal, account, "2026-03")).Categories.ShouldBeEmpty();
        Of(await Totals(Business, account, "2026-03"), null).ShouldBe(250000 - 12000 - 4510);
    }

    [Fact]
    public async Task Re_importing_after_a_move_does_not_duplicate_it()
    {
        var (account, march) = await Imported();
        var diner = march.Single(t => t.Description == "Sample Diner");
        (await Move(diner.Id, Personal)).StatusCode.ShouldBe(HttpStatusCode.OK);

        var again = await _client.PostAsJsonAsync($"/api/ledger/accounts/{account}/statements",
            new StatementFileRequest("march.csv", March, null, Signed), Ct);
        again.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await again.Content.ReadFromJsonAsync<StatementImportResult>(Ct))!.Imported.ShouldBe(0);
        (await List(Business, account, "2026-03")).Count.ShouldBe(2);
        (await List(Personal, account, "2026-03")).Count.ShouldBe(1);
    }

    [Fact]
    public async Task Category_sets_are_per_entity_and_editable()
    {
        var personal = (await _client.GetFromJsonAsync<CategorySetResponse>($"/api/ledger/categories/{Personal}", Ct))!;
        personal.Categories.ShouldContain("Groceries");

        var put = await _client.PutAsJsonAsync($"/api/ledger/categories/{Personal}",
            new UpdateCategoriesRequest([.. personal.Categories, " Pets "]), Ct);
        put.StatusCode.ShouldBe(HttpStatusCode.OK, await put.Content.ReadAsStringAsync(Ct));
        var saved = (await _client.GetFromJsonAsync<CategorySetResponse>($"/api/ledger/categories/{Personal}", Ct))!;
        saved.Categories.ShouldContain("Pets");
        saved.IsDefault.ShouldBeFalse();

        // The business set is untouched.
        (await _client.GetFromJsonAsync<CategorySetResponse>($"/api/ledger/categories/{Business}", Ct))!.Categories.ShouldNotContain("Pets");

        var dup = await _client.PutAsJsonAsync($"/api/ledger/categories/{Personal}", new UpdateCategoriesRequest(["Pets", "pets"]), Ct);
        dup.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await _client.PutAsJsonAsync($"/api/ledger/categories/{Personal}", new UpdateCategoriesRequest([]), Ct)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await _client.GetAsync($"/api/ledger/categories/{Guid.NewGuid()}", Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);

        // Put it back for the other tests.
        (await _client.PutAsJsonAsync($"/api/ledger/categories/{Personal}", new UpdateCategoriesRequest([.. personal.Categories]), Ct))
            .StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Lists_and_totals_are_refused_for_an_entity_not_on_the_account_and_need_a_valid_month()
    {
        (await _client.GetAsync($"/api/ledger/transactions?entityId={Guid.NewGuid()}", Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await _client.GetAsync($"/api/ledger/category-totals?entityId={Guid.NewGuid()}&month=2026-03", Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await _client.GetAsync($"/api/ledger/transactions?entityId={Business}&month=2026-13", Ct)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await _client.GetAsync($"/api/ledger/category-totals?entityId={Business}&month=March", Ct)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await _client.GetAsync($"/api/ledger/transactions/{Guid.NewGuid()}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }
}
