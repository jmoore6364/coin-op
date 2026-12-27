using System.Net;
using System.Net.Http.Json;
using CoinOp.Ledger;
using CoinOp.Ledger.Statements;
using Marten;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;

namespace CoinOp.Api.IntegrationTests;

// Coins (#11): statement import onto account-period streams, skipping rows already imported. Made-up files only.
[Collection(ApiCollection.Name)]
public sealed class StatementImportTests(ApiFactory factory)
{
    private static readonly Guid Business = Guid.Parse("0b9f6a52-3c1d-4b8e-9a51-0c0f1e7d2a01");
    private CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly HttpClient _client = factory.CreateClient();

    private static readonly CsvMapping Signed = CsvPresets.All.Single(p => p.Id == "signed-amount").Mapping;

    private const string November = """
        Date,Description,Amount
        11/28/2026,Coffee Shop,-4.50
        11/28/2026,Coffee Shop,-4.50
        11/30/2026,Card 4111 1111 1111 1234 refund,10.00
        """;

    private const string NovemberAndDecember = """
        Date,Description,Amount
        11/30/2026,Card 4111 1111 1111 1234 refund,10.00
        12/01/2026,Sample Utility,-80.25
        12/02/2026,Deposit,1200.00
        """;

    private async Task<AccountResponse> NewAccount(AccountKind kind = AccountKind.Checking)
    {
        var last4 = Random.Shared.Next(0, 10_000).ToString("D4");
        var response = await _client.PostAsJsonAsync("/api/ledger/accounts",
            new CreateAccountRequest(Business, new AccountDetails($"Import {Guid.NewGuid():N}", kind, "Sample Bank", last4)), Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.Created);
        return (await response.Content.ReadFromJsonAsync<AccountResponse>(Ct))!;
    }

    private Task<HttpResponseMessage> Import(Guid account, string content, CsvMapping? csv = null, string? fileName = "statement.csv") =>
        _client.PostAsJsonAsync($"/api/ledger/accounts/{account}/statements", new StatementFileRequest(fileName, content, null, csv), Ct);

    private async Task<StatementImportResult> ImportOk(Guid account, string content, CsvMapping? csv = null, string? fileName = "statement.csv")
    {
        var response = await Import(account, content, csv, fileName);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        return (await response.Content.ReadFromJsonAsync<StatementImportResult>(Ct))!;
    }

    private async Task<StatementPreview> Preview(Guid account, string content, CsvMapping? csv, string fileName = "statement.csv")
    {
        var response = await _client.PostAsJsonAsync($"/api/ledger/accounts/{account}/statements/preview",
            new StatementFileRequest(fileName, content, null, csv), Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        return (await response.Content.ReadFromJsonAsync<StatementPreview>(Ct))!;
    }

    private async Task<AccountPeriod?> Period(Guid account, string period)
    {
        var store = factory.Services.GetRequiredService<ILedgerStore>();
        await using var session = store.QuerySession("local");
        return await session.LoadAsync<AccountPeriod>(AccountPeriod.StreamId(account, period), Ct);
    }

    [Fact]
    public async Task Imports_csv_rows_onto_one_stream_per_account_month()
    {
        var account = await NewAccount();

        var result = await ImportOk(account.Id, NovemberAndDecember, Signed);

        result.Imported.ShouldBe(3);
        result.Skipped.ShouldBe(0);
        result.Periods.ShouldBe(["2026-11", "2026-12"]);

        var store = factory.Services.GetRequiredService<ILedgerStore>();
        await using var session = store.QuerySession("local");
        var events = await session.Events.FetchStreamAsync(AccountPeriod.StreamId(account.Id, "2026-12"), token: Ct);
        var imported = events.ShouldHaveSingleItem().Data.ShouldBeOfType<StatementImported>();
        imported.AccountId.ShouldBe(account.Id);
        imported.EntityId.ShouldBe(Business);
        imported.Source.ShouldBe(StatementFormat.Csv);
        imported.Rows.Select(r => r.AmountCents).ShouldBe([-8_025L, 120_000L]);

        // Only the last four digits of a number in a description are kept.
        var november = (await Period(account.Id, "2026-11"))!;
        november.Rows.ShouldHaveSingleItem().Description.ShouldBe("Card ••••1234 refund");
    }

    [Fact]
    public async Task Re_importing_the_same_or_an_overlapping_file_skips_rows_already_there()
    {
        var account = await NewAccount();

        var first = await ImportOk(account.Id, November, Signed);
        first.Imported.ShouldBe(3); // the two identical coffees both count

        var again = await ImportOk(account.Id, November, Signed);
        again.Imported.ShouldBe(0);
        again.Skipped.ShouldBe(3);

        var preview = await Preview(account.Id, NovemberAndDecember, Signed);
        preview.NewCount.ShouldBe(2);
        preview.AlreadyImportedCount.ShouldBe(1);
        preview.Rows.Single(r => r.AlreadyImported).Description.ShouldBe("Card ••••1234 refund");

        var overlap = await ImportOk(account.Id, NovemberAndDecember, Signed);
        overlap.Imported.ShouldBe(2);
        overlap.Skipped.ShouldBe(1);
        overlap.Periods.ShouldBe(["2026-12"]);

        (await Period(account.Id, "2026-11"))!.Rows.Count.ShouldBe(3);
        (await Period(account.Id, "2026-12"))!.Rows.Count.ShouldBe(2);
    }

    [Fact]
    public async Task Imports_ofx_and_uses_the_transaction_id_to_skip_repeats()
    {
        var account = await NewAccount(AccountKind.CreditCard);
        const string ofx = """
            OFXHEADER:100
            DATA:OFXSGML

            <OFX><CREDITCARDMSGSRSV1><CCSTMTTRNRS><CCSTMTRS>
            <CCACCTFROM><ACCTID>99990000123456</CCACCTFROM>
            <BANKTRANLIST>
            <STMTTRN><TRNTYPE>DEBIT<DTPOSTED>20261010<TRNAMT>-15.00<FITID>S-1<NAME>Sample Diner</STMTTRN>
            <STMTTRN><TRNTYPE>DEBIT<DTPOSTED>20261011<TRNAMT>-15.00<FITID>S-2<NAME>Sample Diner</STMTTRN>
            </BANKTRANLIST></CCSTMTRS></CCSTMTTRNRS></CREDITCARDMSGSRSV1></OFX>
            """;

        var result = await ImportOk(account.Id, ofx, fileName: "card.qfx");
        result.Imported.ShouldBe(2);

        var renamed = ofx.Replace("Sample Diner", "SAMPLE DINER #2");
        (await ImportOk(account.Id, renamed, fileName: "card.qfx")).Skipped.ShouldBe(2);

        var period = (await Period(account.Id, "2026-10"))!;
        period.Rows.Count.ShouldBe(2);
        period.Rows.ShouldAllBe(r => r.AmountCents == -1_500);
    }

    [Fact]
    public async Task The_same_rows_from_csv_and_then_ofx_import_once()
    {
        var account = await NewAccount(AccountKind.CreditCard);
        const string csv = """
            Date,Description,Amount
            10/10/2026,Sample Diner,-15.00
            10/10/2026,Sample Diner,-15.00
            10/12/2026,Sample  Bookshop,-22.40
            """;
        (await ImportOk(account.Id, csv, Signed)).Imported.ShouldBe(3);

        // The same three charges downloaded again as OFX, with the bank's ids and its own capitals and spacing.
        const string ofx = """
            OFXHEADER:100
            DATA:OFXSGML

            <OFX><CREDITCARDMSGSRSV1><CCSTMTTRNRS><CCSTMTRS>
            <BANKTRANLIST>
            <STMTTRN><TRNTYPE>DEBIT<DTPOSTED>20261010<TRNAMT>-15.00<FITID>S-10<NAME>SAMPLE DINER</STMTTRN>
            <STMTTRN><TRNTYPE>DEBIT<DTPOSTED>20261010<TRNAMT>-15.00<FITID>S-11<NAME>Sample Diner</STMTTRN>
            <STMTTRN><TRNTYPE>DEBIT<DTPOSTED>20261012<TRNAMT>-22.40<FITID>S-12<NAME>Sample Bookshop</STMTTRN>
            <STMTTRN><TRNTYPE>DEBIT<DTPOSTED>20261013<TRNAMT>-3.00<FITID>S-13<NAME>Sample Parking</STMTTRN>
            </BANKTRANLIST></CCSTMTRS></CCSTMTTRNRS></CREDITCARDMSGSRSV1></OFX>
            """;
        var preview = await Preview(account.Id, ofx, null, "card.ofx");
        preview.AlreadyImportedCount.ShouldBe(3);
        preview.NewCount.ShouldBe(1);

        var result = await ImportOk(account.Id, ofx, fileName: "card.ofx");
        result.Imported.ShouldBe(1);
        result.Skipped.ShouldBe(3);
        (await Period(account.Id, "2026-10"))!.Rows.Count.ShouldBe(4);

        // And back: the CSV again adds nothing.
        (await ImportOk(account.Id, csv, Signed)).Skipped.ShouldBe(3);
    }

    [Fact]
    public async Task Accounts_of_other_players_or_other_tenants_are_not_found()
    {
        var store = factory.Services.GetRequiredService<ILedgerStore>();
        var strangers = new List<Guid>();
        // One on this account but under a player that is not on it; one under this player but in another tenant.
        foreach (var (tenant, entity) in new[] { ("local", Guid.NewGuid()), ("another-tenant", Business) })
        {
            await using var session = store.LightweightSession(tenant);
            var stranger = new Account { Id = Guid.NewGuid(), EntityId = entity, Name = "Not yours", Kind = AccountKind.Checking, Last4 = "4242" };
            session.Store(stranger);
            await session.SaveChangesAsync(Ct);
            strangers.Add(stranger.Id);
        }

        foreach (var id in strangers)
        {
            (await _client.GetAsync($"/api/ledger/accounts/{id}/import-settings", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
            (await _client.PostAsJsonAsync($"/api/ledger/accounts/{id}/statements/preview", new StatementFileRequest("s.csv", November, null, Signed), Ct))
                .StatusCode.ShouldBe(HttpStatusCode.NotFound);
            (await Import(id, November, Signed)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
            (await Period(id, "2026-11")).ShouldBeNull();
        }
    }

    [Fact]
    public async Task Remembers_the_csv_mapping_for_the_account()
    {
        var account = await NewAccount();
        var settings = await _client.GetFromJsonAsync<ImportSettingsResponse>($"/api/ledger/accounts/{account.Id}/import-settings", Ct);
        settings!.Csv.ShouldBeNull();

        var mapping = new CsvMapping("Posted", "yyyy-MM-dd", "Payee", CsvAmountStyle.DebitAndCredit, null, "Out", "In", false, 1, true, ";");
        await ImportOk(account.Id, "Sample Bank\nPosted;Payee;Out;In\n2026-09-01;Shop;5.00;\n", mapping);

        settings = await _client.GetFromJsonAsync<ImportSettingsResponse>($"/api/ledger/accounts/{account.Id}/import-settings", Ct);
        settings!.Csv.ShouldBe(mapping);
    }

    [Fact]
    public async Task Lists_the_built_in_presets()
    {
        var presets = await _client.GetFromJsonAsync<List<CsvPreset>>("/api/ledger/statement-presets", Ct);

        presets!.Select(p => p.Id).ShouldBe(["signed-amount", "signed-amount-charges-positive", "debit-credit"]);
    }

    [Fact]
    public async Task Refuses_bad_requests_unknown_accounts_and_closed_accounts()
    {
        var account = await NewAccount();

        // A CSV needs a mapping, and a file with nothing readable is refused.
        var noMapping = await Import(account.Id, November);
        noMapping.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await noMapping.Content.ReadFromJsonAsync<ValidationProblemDetails>(Ct))!.Errors.Keys.ShouldContain("csv");
        (await Import(account.Id, "", Signed)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await Import(account.Id, "Date,Description,Amount\nnot a date,x,y\n", Signed)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);

        (await Import(Guid.NewGuid(), November, Signed)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await _client.GetAsync($"/api/ledger/accounts/{Guid.NewGuid()}/import-settings", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);

        await _client.PostAsync($"/api/ledger/accounts/{account.Id}/close", null, Ct);
        (await Import(account.Id, November, Signed)).StatusCode.ShouldBe(HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task Preview_reports_unreadable_lines_and_import_counts_them()
    {
        var account = await NewAccount();
        const string csv = "Date,Description,Amount\n12/01/2026,Ok,-1.00\nEnding balance,,\n";

        var preview = await Preview(account.Id, csv, Signed);
        preview.Rows.Count.ShouldBe(1);
        preview.Problems.ShouldHaveSingleItem().Line.ShouldBe(3);

        var result = await ImportOk(account.Id, csv, Signed);
        result.Imported.ShouldBe(1);
        result.Unreadable.ShouldBe(1);
    }
}
