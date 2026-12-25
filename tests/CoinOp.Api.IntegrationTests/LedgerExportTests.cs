using System.Net;
using System.Net.Http.Json;
using System.Text;
using CoinOp.Ledger;
using CoinOp.Ledger.Statements;
using CoinOp.Ledger.Transactions;
using CoinOp.Ledger.Transfers;
using Marten;
using Microsoft.Extensions.DependencyInjection;

namespace CoinOp.Api.IntegrationTests;

// Coins (#22): the ledger export for the accountant. One entity, one month or date range, CSV from the projections.
// Works in 2036, a year no other test uses, so each export holds only this test's rows.
[Collection(ApiCollection.Name)]
public sealed class LedgerExportTests(ApiFactory factory)
{
    private static readonly Guid Business = Guid.Parse("0b9f6a52-3c1d-4b8e-9a51-0c0f1e7d2a01");
    private static readonly Guid Personal = Guid.Parse("0b9f6a52-3c1d-4b8e-9a51-0c0f1e7d2a02");
    private CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly HttpClient _client = factory.CreateClient();

    private static readonly CsvMapping Signed = CsvPresets.All.Single(p => p.Id == "signed-amount").Mapping;

    private const string Header = "Date,Account,Description,Category,Amount,Receipt matched,Transfer type";

    private async Task<(AccountResponse Account, List<TransactionResponse> Rows)> Imported(Guid entity, string name, string csv, string month)
    {
        var last4 = Random.Shared.Next(0, 10_000).ToString("D4");
        var created = await _client.PostAsJsonAsync("/api/ledger/accounts",
            new CreateAccountRequest(entity, new AccountDetails(name, AccountKind.CreditCard, "Sample Card", last4)), Ct);
        created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync(Ct));
        var account = (await created.Content.ReadFromJsonAsync<AccountResponse>(Ct))!;
        var import = await _client.PostAsJsonAsync($"/api/ledger/accounts/{account.Id}/statements",
            new StatementFileRequest("statement.csv", csv, null, Signed), Ct);
        import.StatusCode.ShouldBe(HttpStatusCode.OK, await import.Content.ReadAsStringAsync(Ct));
        var rows = (await _client.GetFromJsonAsync<List<TransactionResponse>>(
            $"/api/ledger/transactions?entityId={entity}&accountId={account.Id}&month={month}", Ct))!;
        return (account, rows);
    }

    private async Task<(HttpResponseMessage Response, string[] Lines)> Export(string query)
    {
        var response = await _client.GetAsync($"/api/ledger/export?{query}", Ct);
        var text = await response.Content.ReadAsStringAsync(Ct);
        return (response, text.Split("\r\n", StringSplitOptions.RemoveEmptyEntries));
    }

    [Fact]
    public async Task A_month_exports_the_entitys_transactions_split_lines_receipts_and_transfers_and_nothing_else()
    {
        var (card, rows) = await Imported(Business, "Export card", """
            Date,Description,Amount
            05/02/2036,Sample Office Supply,-100.00
            05/05/2036,Sample Diner,-45.10
            05/09/2036,Sample Client payment,2500.00
            06/01/2036,Sample Hosting,-30.00
            """, "2036-05");
        var office = rows.Single(r => r.Description == "Sample Office Supply");
        var diner = rows.Single(r => r.Description == "Sample Diner");
        var payment = rows.Single(r => r.Description == "Sample Client payment");

        var split = await _client.PutAsJsonAsync($"/api/ledger/transactions/{office.Id}/lines",
            new CategorizeRequest([new CategoryLine("Office", -7500), new CategoryLine("Software", -2500)]), Ct);
        split.StatusCode.ShouldBe(HttpStatusCode.OK, await split.Content.ReadAsStringAsync(Ct));
        (await _client.PutAsJsonAsync($"/api/ledger/transactions/{payment.Id}/lines",
            new CategorizeRequest([new CategoryLine("Income", 250000)]), Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);

        // A receipt matched to the diner charge (the Documents side of matching is covered in ReceiptMatchesTests).
        var store = factory.Services.GetRequiredService<ILedgerStore>();
        await using (var session = store.LightweightSession("local"))
        {
            session.Events.Append(AccountPeriod.StreamId(card.Id, "2036-05"),
                new ReceiptMatched(diner.Id, card.Id, Business, Guid.NewGuid(), DateTimeOffset.UtcNow));
            await session.SaveChangesAsync(Ct);
        }

        var transfer = await _client.PostAsJsonAsync("/api/ledger/transfers",
            new CreateTransferRequest(TransferKind.OwnerContribution, Business, Personal, new DateOnly(2036, 5, 20), 300000, null, "Sample start-up money"), Ct);
        transfer.StatusCode.ShouldBe(HttpStatusCode.Created, await transfer.Content.ReadAsStringAsync(Ct));

        // Personal's own charge in the same month never shows in the business's export.
        await Imported(Personal, "Personal export card", """
            Date,Description,Amount
            05/03/2036,Sample Grocer,-40.00
            """, "2036-05");

        var (response, lines) = await Export($"entityId={Business}&month=2036-05");

        response.StatusCode.ShouldBe(HttpStatusCode.OK, string.Join('\n', lines));
        response.Content.Headers.ContentType!.MediaType.ShouldBe("text/csv");
        response.Content.Headers.ContentDisposition!.FileNameStar.ShouldBe("Acme-LLC-2036-05.csv");
        (await response.Content.ReadAsByteArrayAsync(Ct)).Take(3).ShouldBe(Encoding.UTF8.GetPreamble());
        var account = $"Export card x{card.Last4}";
        lines.ShouldBe(
        [
            Header,
            $"2036-05-02,{account},Sample Office Supply,Office,-75.00,no,",
            $"2036-05-02,{account},Sample Office Supply,Software,-25.00,no,",
            $"2036-05-05,{account},Sample Diner,,-45.10,yes,",
            $"2036-05-09,{account},Sample Client payment,Income,2500.00,no,",
            "2036-05-20,,Sample start-up money,Owner contribution,3000.00,,Owner contribution",
        ]);

        // Personal's export: its own charge and its side of the transfer, and no business rows.
        var (_, personal) = await Export($"entityId={Personal}&month=2036-05");
        personal.Length.ShouldBe(3);
        personal[1].ShouldContain("Sample Grocer,,-40.00,no,");
        personal[2].ShouldBe("2036-05-20,,Sample start-up money,Owner contribution,-3000.00,,Owner contribution");
        personal.ShouldNotContain(l => l.Contains("Export card", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_date_range_takes_the_days_inclusive_across_months()
    {
        var (card, _) = await Imported(Business, "Range card", """
            Date,Description,Amount
            08/30/2036,Sample Before,-1.00
            08/31/2036,Sample First,-2.00
            09/15/2036,Sample Middle,-3.00
            10/01/2036,Sample Last,-4.00
            10/02/2036,Sample After,-5.00
            """, "2036-08");

        var (response, lines) = await Export($"entityId={Business}&from=2036-08-31&to=2036-10-01");

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        response.Content.Headers.ContentDisposition!.FileNameStar.ShouldBe("Acme-LLC-2036-08-31-to-2036-10-01.csv");
        lines.Skip(1).Where(l => l.Contains($"Range card x{card.Last4}", StringComparison.Ordinal)).Select(l => l.Split(',')[2])
            .ShouldBe(["Sample First", "Sample Middle", "Sample Last"]);
    }

    [Fact]
    public async Task An_empty_month_is_just_the_header()
    {
        var (response, lines) = await Export($"entityId={Personal}&month=2036-12");

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        lines.ShouldBe([Header]);
    }

    [Fact]
    public async Task Another_players_export_is_refused_and_a_bad_period_is_a_validation_problem()
    {
        (await _client.GetAsync($"/api/ledger/export?entityId={Guid.NewGuid()}&month=2036-05", Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await _client.GetAsync($"/api/ledger/export?entityId={Business}", Ct)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await _client.GetAsync($"/api/ledger/export?entityId={Business}&month=2036-13", Ct)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await _client.GetAsync($"/api/ledger/export?entityId={Business}&from=2036-05-02&to=2036-05-01", Ct)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await _client.GetAsync($"/api/ledger/export?entityId={Business}&from=2030-01-01&to=2036-05-01", Ct)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }
}
