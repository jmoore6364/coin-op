using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using CoinOp.Contracts.Ledger;
using CoinOp.Documents;
using CoinOp.Ledger;
using CoinOp.Ledger.Statements;
using Marten;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Wolverine;
using Wolverine.Tracking;

namespace CoinOp.Api.IntegrationTests;

// PDF-only statements (#21). The intake worker is not running here: tests play its part by fetching through the read
// link and sending StatementPdfRead back. Never calls the Claude API. Made-up rows only.
[Collection(ApiCollection.Name)]
public sealed class PdfStatementsTests(ApiFactory factory)
{
    private static readonly Guid Business = Guid.Parse("0b9f6a52-3c1d-4b8e-9a51-0c0f1e7d2a01");
    private CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly HttpClient _client = factory.CreateClient();

    private static readonly byte[] Pdf = Encoding.ASCII.GetBytes("%PDF-1.7\n% sample statement\n");
    private static readonly CsvMapping Signed = CsvPresets.All.Single(p => p.Id == "signed-amount").Mapping;

    private static readonly List<StatementPdfRow> November =
    [
        new(new DateOnly(2026, 11, 3), "Sample Grocery", -4215),
        new(new DateOnly(2026, 11, 9), "Transfer to 99990000123456", -25000),
        new(new DateOnly(2026, 11, 15), "Sample Payroll Deposit", 180000),
    ];

    private async Task<AccountResponse> NewAccount(AccountKind kind = AccountKind.CreditCard)
    {
        var last4 = Random.Shared.Next(0, 10_000).ToString("D4");
        var response = await _client.PostAsJsonAsync("/api/ledger/accounts",
            new CreateAccountRequest(Business, new AccountDetails($"Pdf {Guid.NewGuid():N}"[..20], kind, "Sample Card", last4)), Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.Created);
        return (await response.Content.ReadFromJsonAsync<AccountResponse>(Ct))!;
    }

    private Task<HttpResponseMessage> Post(Guid account, byte[] bytes, string name)
    {
        var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(bytes);
        file.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
        form.Add(file, "file", name);
        return _client.PostAsync($"/api/ledger/accounts/{account}/pdf-statements", form, Ct);
    }

    private async Task<(PdfStatementResponse Statement, StatementPdfReceived Received)> Upload(Guid account, string name = "Statement_1234567890.pdf")
    {
        PdfStatementResponse statement = null!;
        var tracked = await factory.Host.TrackActivity().Timeout(TimeSpan.FromSeconds(30)).ExecuteAndWaitAsync((IMessageContext _) => Run());
        return (statement, tracked.FindSingleTrackedMessageOfType<StatementPdfReceived>());

        async Task Run()
        {
            var response = await Post(account, Pdf, name);
            response.StatusCode.ShouldBe(HttpStatusCode.Accepted, await response.Content.ReadAsStringAsync(Ct));
            statement = (await response.Content.ReadFromJsonAsync<PdfStatementResponse>(Ct))!;
        }
    }

    private Task Read(StatementPdfReceived received, string outcome, List<StatementPdfRow> rows, string? note = null, int dropped = 0) =>
        factory.Host.InvokeMessageAndWaitAsync(new StatementPdfRead(received.StatementId, received.TenantId, received.EntityId, received.AccountId,
            outcome, rows, note, dropped, DateTimeOffset.UtcNow));

    private async Task<PdfStatementResponse?> Get(Guid account, Guid id) =>
        (await _client.GetFromJsonAsync<List<PdfStatementResponse>>($"/api/ledger/accounts/{account}/pdf-statements", Ct))!.SingleOrDefault(s => s.Id == id);

    private static ApprovePdfStatementRequest All(PdfStatementResponse s) =>
        new(s.Rows.Select(r => new ReviewedRow(r.PostedOn, r.Description, r.AmountCents)).ToList());

    private async Task<(HttpResponseMessage Response, ITrackedSession Tracked)> Approve(Guid id, ApprovePdfStatementRequest request)
    {
        HttpResponseMessage response = null!;
        var tracked = await factory.Host.TrackActivity().Timeout(TimeSpan.FromSeconds(30))
            .ExecuteAndWaitAsync((IMessageContext _) => Run());
        return (response, tracked);

        async Task Run() => response = await _client.PostAsJsonAsync($"/api/ledger/pdf-statements/{id}/approve", request, Ct);
    }

    /// <summary>For calls that send nothing on.</summary>
    private Task<HttpResponseMessage> ApproveOnly(Guid id, ApprovePdfStatementRequest request) =>
        _client.PostAsJsonAsync($"/api/ledger/pdf-statements/{id}/approve", request, Ct);

    private async Task<AccountPeriod?> Period(Guid account, string period)
    {
        var store = factory.Services.GetRequiredService<ILedgerStore>();
        await using var session = store.QuerySession("local");
        return await session.LoadAsync<AccountPeriod>(AccountPeriod.StreamId(account, period), Ct);
    }

    private async Task<StatementPdf?> KeptFile(Guid id)
    {
        var store = factory.Services.GetRequiredService<IVaultStore>();
        await using var session = store.QuerySession("local");
        return await session.LoadAsync<StatementPdf>(id, Ct);
    }

    [Fact]
    public async Task An_upload_is_kept_by_documents_and_sent_to_the_worker_with_a_read_link()
    {
        var account = await NewAccount();
        var (statement, received) = await Upload(account.Id);

        statement.Status.ShouldBe(PdfStatementStatus.Reading);
        statement.AccountId.ShouldBe(account.Id);
        // A statement's file name often carries the account number.
        statement.FileName.ShouldBe("Statement_••••7890.pdf");
        statement.Rows.ShouldBeEmpty();

        received.StatementId.ShouldBe(statement.Id);
        received.AccountId.ShouldBe(account.Id);
        received.EntityId.ShouldBe(Business);
        received.AccountKind.ShouldBe("CreditCard");
        received.ReadLink.ShouldStartWith($"/api/documents/statement-pdfs/{statement.Id}/read-file?token=");

        var file = await _client.GetAsync(received.ReadLink, Ct);
        file.StatusCode.ShouldBe(HttpStatusCode.OK);
        file.Content.Headers.ContentType!.MediaType.ShouldBe("application/pdf");
        (await file.Content.ReadAsByteArrayAsync(Ct)).ShouldBe(Pdf);

        // A changed link, or no token, is refused.
        (await _client.GetAsync(received.ReadLink + "x", Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await _client.GetAsync($"/api/documents/statement-pdfs/{statement.Id}/read-file", Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        var links = factory.Services.GetRequiredService<StatementPdfReadLinks>();
        // Already run out when made: no waiting on the real clock.
        var expired = links.Create("local", statement.Id, TimeSpan.FromMinutes(-1));
        (await _client.GetAsync(expired, Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Only_a_pdf_can_be_uploaded()
    {
        var account = await NewAccount();

        var response = await Post(account.Id, Encoding.UTF8.GetBytes("Date,Description,Amount\n"), "statement.pdf");
        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await response.Content.ReadFromJsonAsync<ValidationProblemDetails>(Ct))!.Errors["file"].ShouldBe(["That file is not a PDF."]);

        (await Post(account.Id, [], "empty.pdf")).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await Post(Guid.NewGuid(), Pdf, "statement.pdf")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Pdf_statements_of_other_players_or_other_tenants_are_not_found()
    {
        var store = factory.Services.GetRequiredService<ILedgerStore>();
        var strangers = new List<(Guid Account, Guid Statement)>();
        // One on this account but under a player that is not on it; one under this player but in another tenant.
        foreach (var (tenant, entity) in new[] { ("local", Guid.NewGuid()), ("another-tenant", Business) })
        {
            await using var session = store.LightweightSession(tenant);
            var account = new Account { Id = Guid.NewGuid(), EntityId = entity, Name = "Not yours", Kind = AccountKind.Checking, Last4 = "4242" };
            var pdf = new PdfStatement
            {
                Id = Guid.NewGuid(), AccountId = account.Id, EntityId = entity, FileName = "statement.pdf",
                Status = PdfStatementStatus.NeedsReview, Rows = [new(new DateOnly(2026, 11, 3), "Sample Grocery", -4215)],
            };
            session.Store(account);
            session.Store(pdf);
            await session.SaveChangesAsync(Ct);
            strangers.Add((account.Id, pdf.Id));
        }

        foreach (var (account, statement) in strangers)
        {
            (await Post(account, Pdf, "statement.pdf")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
            (await _client.GetAsync($"/api/ledger/accounts/{account}/pdf-statements", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
            var approve = new ApprovePdfStatementRequest([new ReviewedRow(new DateOnly(2026, 11, 3), "Sample Grocery", -4215)]);
            (await _client.PostAsJsonAsync($"/api/ledger/pdf-statements/{statement}/approve", approve, Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
            (await _client.PostAsync($"/api/ledger/pdf-statements/{statement}/discard", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
            (await _client.PostAsync($"/api/ledger/pdf-statements/{statement}/read-again", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        }

        // Nothing was imported or changed.
        await using var check = store.QuerySession("local");
        (await check.LoadAsync<PdfStatement>(strangers[0].Statement, Ct))!.Status.ShouldBe(PdfStatementStatus.NeedsReview);
        (await check.LoadAsync<AccountPeriod>(AccountPeriod.StreamId(strangers[0].Account, "2026-11"), Ct)).ShouldBeNull();
    }

    [Fact]
    public async Task A_closed_account_takes_no_pdf()
    {
        var account = await NewAccount();
        (await _client.PostAsync($"/api/ledger/accounts/{account.Id}/close", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);

        (await Post(account.Id, Pdf, "statement.pdf")).StatusCode.ShouldBe(HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task Read_rows_wait_for_review_and_nothing_enters_the_ledger_before_approval()
    {
        var account = await NewAccount();
        var (statement, received) = await Upload(account.Id);

        // Even if the worker let a number through, it is masked before it is stored.
        await Read(received, StatementPdfRead.Read, November, "Page 2 was faint", dropped: 1);

        var read = (await Get(account.Id, statement.Id))!;
        read.Status.ShouldBe(PdfStatementStatus.NeedsReview);
        read.Rows.Select(r => r.Description).ShouldBe(["Sample Grocery", "Transfer to ••••3456", "Sample Payroll Deposit"]);
        read.Rows.ShouldAllBe(r => !r.AlreadyImported);
        read.NewCount.ShouldBe(3);
        read.Note.ShouldBe("Page 2 was faint");
        read.Dropped.ShouldBe(1);
        read.ReadAt.ShouldNotBeNull();

        (await Period(account.Id, "2026-11")).ShouldBeNull();
    }

    [Fact]
    public async Task Approved_rows_are_imported_like_a_csv_and_the_pdf_is_deleted()
    {
        var account = await NewAccount();
        var (statement, received) = await Upload(account.Id);
        await Read(received, StatementPdfRead.Read, November);
        var read = (await Get(account.Id, statement.Id))!;
        var key = (await KeptFile(statement.Id))!.FileKey;
        factory.Files.Read(key).ShouldNotBeNull();

        // The owner corrects one row and leaves one out.
        var request = new ApprovePdfStatementRequest(
        [
            new ReviewedRow(read.Rows[0].PostedOn, "Sample Grocery Store", -4215),
            new ReviewedRow(read.Rows[2].PostedOn, read.Rows[2].Description, read.Rows[2].AmountCents),
        ]);
        var (response, tracked) = await Approve(statement.Id, request);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        var result = (await response.Content.ReadFromJsonAsync<StatementImportResult>(Ct))!;
        result.Imported.ShouldBe(2);
        result.Skipped.ShouldBe(0);
        result.Periods.ShouldBe(["2026-11"]);
        tracked.FindSingleTrackedMessageOfType<StatementPdfFinished>().StatementId.ShouldBe(statement.Id);

        var period = (await Period(account.Id, "2026-11"))!;
        period.Rows.Select(r => (r.Description, r.AmountCents)).ShouldBe([("Sample Grocery Store", -4215L), ("Sample Payroll Deposit", 180000L)]);

        var store = factory.Services.GetRequiredService<ILedgerStore>();
        await using (var session = store.QuerySession("local"))
        {
            var events = await session.Events.FetchStreamAsync(AccountPeriod.StreamId(account.Id, "2026-11"), token: Ct);
            events.Select(e => e.Data).OfType<StatementImported>().Single().Source.ShouldBe(StatementFormat.Pdf);
        }

        var imported = (await Get(account.Id, statement.Id))!;
        imported.Status.ShouldBe(PdfStatementStatus.Imported);
        imported.ImportedCount.ShouldBe(2);
        imported.FinishedAt.ShouldNotBeNull();
        (await KeptFile(statement.Id)).ShouldBeNull();
        factory.Files.Read(key).ShouldBeNull();

        // Approving again changes nothing.
        var again = await ApproveOnly(statement.Id, request);
        again.StatusCode.ShouldBe(HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task Rows_already_imported_from_a_csv_are_shown_and_skipped()
    {
        var account = await NewAccount();
        var csv = await _client.PostAsJsonAsync($"/api/ledger/accounts/{account.Id}/statements",
            new StatementFileRequest("statement.csv", "Date,Description,Amount\n11/03/2026,Sample Grocery,-42.15\n", null, Signed), Ct);
        csv.StatusCode.ShouldBe(HttpStatusCode.OK);

        var (statement, received) = await Upload(account.Id);
        await Read(received, StatementPdfRead.Read, November);
        var read = (await Get(account.Id, statement.Id))!;
        read.Rows.Select(r => r.AlreadyImported).ShouldBe([true, false, false]);
        read.NewCount.ShouldBe(2);
        read.AlreadyImportedCount.ShouldBe(1);

        var (response, _) = await Approve(statement.Id, All(read));
        var result = (await response.Content.ReadFromJsonAsync<StatementImportResult>(Ct))!;
        result.Imported.ShouldBe(2);
        result.Skipped.ShouldBe(1);
        (await Period(account.Id, "2026-11"))!.Rows.Count.ShouldBe(3);
    }

    [Fact]
    public async Task Approved_rows_are_checked()
    {
        var account = await NewAccount();
        var (statement, received) = await Upload(account.Id);
        await Read(received, StatementPdfRead.Read, November);

        var response = await ApproveOnly(statement.Id, new ApprovePdfStatementRequest([new ReviewedRow(null, " ", 0)]));
        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await response.Content.ReadFromJsonAsync<ValidationProblemDetails>(Ct))!.Errors["rows[0]"]
            .ShouldBe(["Row 1: Enter the date. Enter the description. The amount cannot be zero."]);

        (await ApproveOnly(Guid.NewGuid(), All((await Get(account.Id, statement.Id))!))).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task A_statement_not_read_yet_cannot_be_approved()
    {
        var account = await NewAccount();
        var (statement, _) = await Upload(account.Id);

        var response = await ApproveOnly(statement.Id, new ApprovePdfStatementRequest([new ReviewedRow(new DateOnly(2026, 11, 3), "x", -1)]));
        response.StatusCode.ShouldBe(HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task A_closed_month_refuses_the_whole_statement()
    {
        var account = await NewAccount(AccountKind.Checking);
        var csv = await _client.PostAsJsonAsync($"/api/ledger/accounts/{account.Id}/statements",
            new StatementFileRequest("statement.csv", "Date,Description,Amount\n11/01/2026,Sample Fee,-1.00\n", null, Signed), Ct);
        csv.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await _client.PutAsJsonAsync($"/api/ledger/accounts/{account.Id}/periods/2026-11/balance", new StatementBalanceRequest(0, -100), Ct))
            .StatusCode.ShouldBe(HttpStatusCode.OK);
        (await _client.PostAsync($"/api/ledger/accounts/{account.Id}/periods/2026-11/reconcile", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await _client.PostAsync($"/api/ledger/accounts/{account.Id}/periods/2026-11/close", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);

        var (statement, received) = await Upload(account.Id);
        await Read(received, StatementPdfRead.Read,
            [new(new DateOnly(2026, 11, 3), "Sample Grocery", -4215), new(new DateOnly(2026, 12, 3), "Sample Diner", -1200)]);
        var response = await ApproveOnly(statement.Id, All((await Get(account.Id, statement.Id))!));

        response.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await response.Content.ReadFromJsonAsync<ProblemDetails>(Ct))!.Title.ShouldBe("November 2026 is closed for this account. Reopen it to make changes.");
        (await Period(account.Id, "2026-12")).ShouldBeNull();
        (await Get(account.Id, statement.Id))!.Status.ShouldBe(PdfStatementStatus.NeedsReview);
    }

    [Fact]
    public async Task Without_an_api_key_the_statement_says_pdf_reading_is_not_set_up()
    {
        var account = await NewAccount();
        var (statement, received) = await Upload(account.Id);

        await Read(received, StatementPdfRead.NotSetUp, [], "PDF reading is not set up (no Claude API key).");

        var notSetUp = (await Get(account.Id, statement.Id))!;
        notSetUp.Status.ShouldBe(PdfStatementStatus.NotSetUp);
        notSetUp.Note.ShouldBe("PDF reading is not set up (no Claude API key).");
        notSetUp.Rows.ShouldBeEmpty();
    }

    [Fact]
    public async Task An_unreadable_statement_can_be_read_again_with_a_fresh_link()
    {
        var account = await NewAccount();
        var (statement, received) = await Upload(account.Id);
        await Read(received, StatementPdfRead.Unreadable, [], "Scanned pages only");
        (await Get(account.Id, statement.Id))!.Status.ShouldBe(PdfStatementStatus.Unreadable);

        HttpResponseMessage response = null!;
        var tracked = await factory.Host.TrackActivity().Timeout(TimeSpan.FromSeconds(30)).ExecuteAndWaitAsync((IMessageContext _) => Send());
        response.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        (await response.Content.ReadFromJsonAsync<PdfStatementResponse>(Ct))!.Status.ShouldBe(PdfStatementStatus.Reading);

        var again = tracked.FindSingleTrackedMessageOfType<StatementPdfReceived>();
        again.StatementId.ShouldBe(statement.Id);
        (await _client.GetAsync(again.ReadLink, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);

        await Read(again, StatementPdfRead.Read, November);
        (await Get(account.Id, statement.Id))!.Status.ShouldBe(PdfStatementStatus.NeedsReview);

        async Task Send() => response = await _client.PostAsync($"/api/ledger/pdf-statements/{statement.Id}/read-again", null, Ct);
    }

    [Fact]
    public async Task A_late_result_never_overwrites_a_finished_review()
    {
        var account = await NewAccount();
        var (statement, received) = await Upload(account.Id);
        await Read(received, StatementPdfRead.Read, November);
        (await Approve(statement.Id, All((await Get(account.Id, statement.Id))!))).Response.StatusCode.ShouldBe(HttpStatusCode.OK);

        await Read(received, StatementPdfRead.Unreadable, []);

        (await Get(account.Id, statement.Id))!.Status.ShouldBe(PdfStatementStatus.Imported);
    }

    [Fact]
    public async Task Discarding_imports_nothing_and_deletes_the_pdf()
    {
        var account = await NewAccount();
        var (statement, received) = await Upload(account.Id);
        await Read(received, StatementPdfRead.Read, November);

        HttpResponseMessage response = null!;
        await factory.Host.TrackActivity().Timeout(TimeSpan.FromSeconds(30)).ExecuteAndWaitAsync((IMessageContext _) => Send());
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await response.Content.ReadFromJsonAsync<PdfStatementResponse>(Ct))!.Status.ShouldBe(PdfStatementStatus.Discarded);

        (await Get(account.Id, statement.Id)).ShouldBeNull();
        (await KeptFile(statement.Id)).ShouldBeNull();
        (await Period(account.Id, "2026-11")).ShouldBeNull();
        (await _client.PostAsync($"/api/ledger/pdf-statements/{statement.Id}/read-again", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.Conflict);

        async Task Send() => response = await _client.PostAsync($"/api/ledger/pdf-statements/{statement.Id}/discard", null, Ct);
    }

    [Fact]
    public async Task Text_imports_cannot_claim_to_be_pdf()
    {
        var account = await NewAccount();
        var response = await _client.PostAsJsonAsync($"/api/ledger/accounts/{account.Id}/statements",
            new StatementFileRequest("statement.pdf", "anything", StatementFormat.Pdf, null), Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }
}
