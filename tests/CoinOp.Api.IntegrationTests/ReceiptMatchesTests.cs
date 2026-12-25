using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using CoinOp.Contracts.Ledger;
using CoinOp.Documents;
using CoinOp.Ledger;
using CoinOp.Ledger.Statements;
using CoinOp.Ledger.Transactions;
using Marten;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Wolverine;
using Wolverine.Tracking;

namespace CoinOp.Api.IntegrationTests;

// #20: suggest each receipt against charges of the same amount near its date; confirming records ReceiptMatched on the
// ledger and the Documents module marks the receipt matched. Made-up sample data only.
[Collection(ApiCollection.Name)]
public sealed class ReceiptMatchesTests(ApiFactory factory)
{
    private static readonly Guid Business = Guid.Parse("0b9f6a52-3c1d-4b8e-9a51-0c0f1e7d2a01");
    private static readonly Guid Personal = Guid.Parse("0b9f6a52-3c1d-4b8e-9a51-0c0f1e7d2a02");
    private CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly HttpClient _client = factory.CreateClient();

    private static readonly CsvMapping Signed = CsvPresets.All.Single(p => p.Id == "signed-amount").Mapping;

    /// <summary>An amount no other test uses, so suggestions from other tests' charges do not get in the way.</summary>
    private static long UniqueCents() => Random.Shared.NextInt64(100_000, 9_000_000);

    private static string Dollars(long cents) => (cents / 100m).ToString("0.00", CultureInfo.InvariantCulture);

    private async Task<List<TransactionResponse>> Imported(Guid entity, params (string Date, string Description, long Cents)[] rows)
    {
        var last4 = Random.Shared.Next(0, 10_000).ToString("D4");
        var created = await _client.PostAsJsonAsync("/api/ledger/accounts",
            new CreateAccountRequest(entity, new AccountDetails($"Receipts {Guid.NewGuid():N}", AccountKind.CreditCard, "Sample Card", last4)), Ct);
        var account = (await created.Content.ReadFromJsonAsync<AccountResponse>(Ct))!;
        var csv = "Date,Description,Amount\n" + string.Join("\n", rows.Select(r => $"{DateOnly.Parse(r.Date, CultureInfo.InvariantCulture).ToString("MM/dd/yyyy", CultureInfo.InvariantCulture)},{r.Description},{(r.Cents < 0 ? "-" : "")}{Dollars(Math.Abs(r.Cents))}"));
        var import = await _client.PostAsJsonAsync($"/api/ledger/accounts/{account.Id}/statements",
            new StatementFileRequest("statement.csv", csv, null, Signed), Ct);
        import.StatusCode.ShouldBe(HttpStatusCode.OK, await import.Content.ReadAsStringAsync(Ct));
        return (await _client.GetFromJsonAsync<List<TransactionResponse>>($"/api/ledger/transactions?entityId={entity}&accountId={account.Id}", Ct))!;
    }

    /// <summary>An uploaded receipt with confirmed figures.</summary>
    private async Task<ReceiptResponse> Receipt(Guid entity, DateOnly date, long cents, string merchant = "Sample Diner")
    {
        var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(ReceiptFilesTests.PngBytes);
        file.Headers.ContentType = new MediaTypeHeaderValue("image/png");
        form.Add(file, "file", $"{merchant}.png");
        var upload = await _client.PostAsync($"/api/documents/receipts?entityId={entity}", form, Ct);
        upload.StatusCode.ShouldBe(HttpStatusCode.Created);
        var receipt = (await upload.Content.ReadFromJsonAsync<ReceiptResponse>(Ct))!;

        var confirm = await _client.PostAsJsonAsync($"/api/documents/receipts/{receipt.Id}/confirm",
            new ConfirmReceiptRequest(merchant, date, cents, "USD"), Ct);
        confirm.StatusCode.ShouldBe(HttpStatusCode.OK, await confirm.Content.ReadAsStringAsync(Ct));
        return (await confirm.Content.ReadFromJsonAsync<ReceiptResponse>(Ct))!;
    }

    private async Task<ReceiptResponse> GetReceipt(Guid entity, Guid id) =>
        (await _client.GetFromJsonAsync<List<ReceiptResponse>>($"/api/documents/receipts?entityId={entity}", Ct))!.Single(r => r.Id == id);

    private async Task<ReceiptToDoResponse> ToDo(Guid entity, string month)
    {
        var response = await _client.GetAsync($"/api/ledger/receipt-matches?entityId={entity}&month={month}", Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        return (await response.Content.ReadFromJsonAsync<ReceiptToDoResponse>(Ct))!;
    }

    private Task<HttpResponseMessage> Match(Guid transaction, Guid receipt) =>
        _client.PutAsJsonAsync($"/api/ledger/transactions/{transaction}/receipt", new MatchReceiptRequest(receipt), Ct);

    private Task<ITrackedSession> Track(Func<Task> action) =>
        factory.Host.TrackActivity().Timeout(TimeSpan.FromSeconds(30)).ExecuteAndWaitAsync((IMessageContext _) => action());

    private async Task<(TransactionResponse Saved, ITrackedSession Tracked)> MatchOk(Guid transaction, Guid receipt)
    {
        TransactionResponse saved = null!;
        var tracked = await Track(async () =>
        {
            var response = await Match(transaction, receipt);
            response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
            saved = (await response.Content.ReadFromJsonAsync<TransactionResponse>(Ct))!;
        });
        return (saved, tracked);
    }

    private async Task<(TransactionResponse Saved, ITrackedSession Tracked)> UnmatchOk(Guid transaction)
    {
        TransactionResponse saved = null!;
        var tracked = await Track(async () =>
        {
            var response = await _client.DeleteAsync($"/api/ledger/transactions/{transaction}/receipt", Ct);
            response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
            saved = (await response.Content.ReadFromJsonAsync<TransactionResponse>(Ct))!;
        });
        return (saved, tracked);
    }

    private async Task<string> Title(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<ProblemDetails>(Ct))!.Title!;

    [Fact]
    public async Task A_receipt_is_suggested_against_same_amount_charges_in_the_window_closest_first()
    {
        var cents = UniqueCents();
        var rows = await Imported(Business,
            ("2026-11-10", "Sample Diner early", -cents),      // the day before: outside the window
            ("2026-11-11", "Sample Diner same day", -cents),   // 0 days
            ("2026-11-14", "Sample Diner later", -cents),      // 3 days
            ("2026-11-17", "Sample Diner too late", -cents),   // 6 days: outside
            ("2026-11-12", "Sample Diner other amount", -(cents + 1)),
            ("2026-11-12", "Sample Diner refund", cents));      // money in
        var receipt = await Receipt(Business, new DateOnly(2026, 11, 11), cents);

        var todo = await ToDo(Business, "2026-11");

        todo.DaysBefore.ShouldBe(0);
        todo.DaysAfter.ShouldBe(5);
        var item = todo.Receipts.Single(r => r.ReceiptId == receipt.Id);
        item.TotalCents.ShouldBe(cents);
        item.PurchaseDate.ShouldBe(new DateOnly(2026, 11, 11));
        item.Suggestions.Select(s => s.Transaction.Description).ShouldBe(["Sample Diner same day", "Sample Diner later"]);
        item.Suggestions.Select(s => s.DaysAfter).ShouldBe([0, 3]);

        // The month's charges without a receipt: every charge of the account, not money in.
        var mine = rows.Select(r => r.Id).ToHashSet();
        todo.Charges.Where(c => mine.Contains(c.Id)).Select(c => c.Description).ShouldBe(
            ["Sample Diner early", "Sample Diner same day", "Sample Diner other amount", "Sample Diner later", "Sample Diner too late"]);
    }

    [Fact]
    public async Task Receipts_are_never_suggested_against_another_players_charges()
    {
        var cents = UniqueCents();
        var personal = await Imported(Personal, ("2026-11-03", "Sample Grocer", -cents));
        var receipt = await Receipt(Business, new DateOnly(2026, 11, 3), cents);

        var todo = await ToDo(Business, "2026-11");
        todo.Receipts.Single(r => r.ReceiptId == receipt.Id).Suggestions.ShouldBeEmpty();
        todo.Charges.ShouldNotContain(c => c.Id == personal[0].Id);
        // And Personal's to-do list does not show the business's receipt.
        (await ToDo(Personal, "2026-11")).Receipts.ShouldNotContain(r => r.ReceiptId == receipt.Id);

        var refused = await Match(personal[0].Id, receipt.Id);
        refused.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await Title(refused)).ShouldBe(ReceiptMatching.OtherPlayer);
    }

    [Fact]
    public async Task Confirming_a_match_records_ReceiptMatched_and_marks_the_receipt_matched()
    {
        var cents = UniqueCents();
        var rows = await Imported(Business, ("2026-11-05", "Sample Hardware", -cents));
        var charge = rows.Single();
        var receipt = await Receipt(Business, new DateOnly(2026, 11, 4), cents, "Sample Hardware");

        var (saved, tracked) = await MatchOk(charge.Id, receipt.Id);

        saved.ReceiptId.ShouldBe(receipt.Id);
        var published = tracked.Sent.MessagesOf<ReceiptMatchedToTransaction>().Where(m => m.ReceiptId == receipt.Id).ShouldHaveSingleItem();
        published.TransactionId.ShouldBe(charge.Id);
        published.EntityId.ShouldBe(Business);
        published.TenantId.ShouldBe("local");
        published.AmountCents.ShouldBe(-cents);
        tracked.Executed.MessagesOf<ReceiptMatchedToTransaction>().ShouldContain(m => m.ReceiptId == receipt.Id);

        var matched = await GetReceipt(Business, receipt.Id);
        matched.MatchedTransactionId.ShouldBe(charge.Id);
        matched.MatchedPostedOn.ShouldBe(new DateOnly(2026, 11, 5));
        matched.MatchedDescription.ShouldBe("Sample Hardware");
        matched.MatchedAt.ShouldNotBeNull();

        // The match is an event on the account-period stream.
        await using (var session = factory.Services.GetRequiredService<ILedgerStore>().QuerySession("local"))
        {
            var events = await session.Events.FetchStreamAsync(AccountPeriod.StreamId(charge.AccountId, "2026-11"), token: Ct);
            events.Select(e => e.Data).OfType<ReceiptMatched>().ShouldHaveSingleItem().ReceiptId.ShouldBe(receipt.Id);
        }

        // Off both lists now.
        var todo = await ToDo(Business, "2026-11");
        todo.Receipts.ShouldNotContain(r => r.ReceiptId == receipt.Id);
        todo.Charges.ShouldNotContain(c => c.Id == charge.Id);

        // Matching it again changes nothing and publishes nothing.
        var (_, again) = await MatchOk(charge.Id, receipt.Id);
        again.Sent.MessagesOf<ReceiptMatchedToTransaction>().ShouldNotContain(m => m.ReceiptId == receipt.Id);

        // The matched figures are locked; the charge stays with its player.
        var edit = await _client.PostAsJsonAsync($"/api/documents/receipts/{receipt.Id}/confirm",
            new ConfirmReceiptRequest("Sample Hardware", new DateOnly(2026, 11, 4), cents + 100, "USD"), Ct);
        edit.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        var move = await _client.PostAsJsonAsync($"/api/ledger/transactions/{charge.Id}/move", new MoveTransactionRequest(Personal), Ct);
        move.StatusCode.ShouldBe(HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task Unmatching_puts_both_back_on_the_to_do_list()
    {
        var cents = UniqueCents();
        var charge = (await Imported(Business, ("2026-11-20", "Sample Courier", -cents))).Single();
        var receipt = await Receipt(Business, new DateOnly(2026, 11, 20), cents, "Sample Courier");
        await MatchOk(charge.Id, receipt.Id);

        var (unmatched, tracked) = await UnmatchOk(charge.Id);

        unmatched.ReceiptId.ShouldBeNull();
        tracked.Sent.MessagesOf<ReceiptUnmatchedFromTransaction>().ShouldHaveSingleItem().ReceiptId.ShouldBe(receipt.Id);
        var back = await GetReceipt(Business, receipt.Id);
        back.MatchedTransactionId.ShouldBeNull();
        back.MatchedDescription.ShouldBeNull();
        var todo = await ToDo(Business, "2026-11");
        todo.Receipts.Single(r => r.ReceiptId == receipt.Id).Suggestions.ShouldContain(s => s.Transaction.Id == charge.Id);
        todo.Charges.ShouldContain(c => c.Id == charge.Id);

        // Unmatching a charge without a receipt is fine and does nothing.
        var (_, nothing) = await UnmatchOk(charge.Id);
        nothing.Sent.MessagesOf<ReceiptUnmatchedFromTransaction>().ShouldBeEmpty();
    }

    [Fact]
    public async Task Only_a_confirmed_receipt_and_a_free_charge_of_the_same_amount_can_be_matched()
    {
        var cents = UniqueCents();
        var rows = await Imported(Business,
            ("2026-11-06", "Sample Print Shop", -cents),
            ("2026-11-07", "Sample Print Shop again", -cents),
            ("2026-11-07", "Sample Print Shop other", -(cents + 5)),
            ("2026-11-08", "Sample Client payment", cents));
        var first = rows.Single(r => r.Description == "Sample Print Shop");
        var second = rows.Single(r => r.Description == "Sample Print Shop again");
        var receipt = await Receipt(Business, new DateOnly(2026, 11, 6), cents, "Sample Print Shop");

        var moneyIn = await Match(rows.Single(r => r.AmountCents > 0).Id, receipt.Id);
        moneyIn.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await Title(moneyIn)).ShouldBe(ReceiptMatching.NotACharge);

        var otherAmount = await Match(rows.Single(r => r.Description == "Sample Print Shop other").Id, receipt.Id);
        otherAmount.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await Title(otherAmount)).ShouldBe(ReceiptMatching.DifferentAmount);

        // An uploaded receipt whose figures are not confirmed yet.
        var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(ReceiptFilesTests.PngBytes);
        file.Headers.ContentType = new MediaTypeHeaderValue("image/png");
        form.Add(file, "file", "unchecked.png");
        var unchecked_ = (await (await _client.PostAsync($"/api/documents/receipts?entityId={Business}", form, Ct)).Content.ReadFromJsonAsync<ReceiptResponse>(Ct))!;
        var notConfirmed = await Match(first.Id, unchecked_.Id);
        notConfirmed.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await Title(notConfirmed)).ShouldBe(ReceiptMatching.NotConfirmed);

        await MatchOk(first.Id, receipt.Id);
        // One receipt, one charge.
        var taken = await Match(second.Id, receipt.Id);
        taken.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await Title(taken)).ShouldBe(ReceiptMatching.ReceiptTaken);
        var another = await Receipt(Business, new DateOnly(2026, 11, 6), cents, "Sample Print Shop copy");
        var chargeTaken = await Match(first.Id, another.Id);
        chargeTaken.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await Title(chargeTaken)).ShouldBe(ReceiptMatching.ChargeTaken);

        (await Match(first.Id, Guid.NewGuid())).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await Match(Guid.NewGuid(), receipt.Id)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await _client.DeleteAsync($"/api/ledger/transactions/{Guid.NewGuid()}/receipt", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task A_charge_that_needs_no_receipt_can_be_dismissed_and_brought_back()
    {
        var cents = UniqueCents();
        var rows = await Imported(Business, ("2026-10-02", "Sample Bank fee", -cents), ("2026-10-03", "Sample Interest", cents));
        var fee = rows.Single(r => r.AmountCents < 0);

        var dismissed = await _client.PutAsync($"/api/ledger/transactions/{fee.Id}/no-receipt-needed", null, Ct);
        dismissed.StatusCode.ShouldBe(HttpStatusCode.OK, await dismissed.Content.ReadAsStringAsync(Ct));
        (await dismissed.Content.ReadFromJsonAsync<TransactionResponse>(Ct))!.NoReceiptNeeded.ShouldBeTrue();
        (await ToDo(Business, "2026-10")).Charges.Single(c => c.Id == fee.Id).NoReceiptNeeded.ShouldBeTrue();

        var undone = await _client.DeleteAsync($"/api/ledger/transactions/{fee.Id}/no-receipt-needed", Ct);
        undone.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await ToDo(Business, "2026-10")).Charges.Single(c => c.Id == fee.Id).NoReceiptNeeded.ShouldBeFalse();

        var moneyIn = await _client.PutAsync($"/api/ledger/transactions/{rows.Single(r => r.AmountCents > 0).Id}/no-receipt-needed", null, Ct);
        moneyIn.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await _client.PutAsync($"/api/ledger/transactions/{Guid.NewGuid()}/no-receipt-needed", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);

        // Matching a receipt to a dismissed charge is fine: it has its receipt after all.
        await _client.PutAsync($"/api/ledger/transactions/{fee.Id}/no-receipt-needed", null, Ct);
        var receipt = await Receipt(Business, new DateOnly(2026, 10, 2), cents, "Sample Bank");
        var (saved, _) = await MatchOk(fee.Id, receipt.Id);
        saved.NoReceiptNeeded.ShouldBeFalse();
        var matched = await _client.PutAsync($"/api/ledger/transactions/{fee.Id}/no-receipt-needed", null, Ct);
        matched.StatusCode.ShouldBe(HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task The_to_do_list_is_for_one_player_on_the_account_with_a_valid_month()
    {
        (await _client.GetAsync($"/api/ledger/receipt-matches?entityId={Guid.NewGuid()}&month=2026-11", Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await _client.GetAsync($"/api/ledger/receipt-matches?entityId={Business}&month=2026-13", Ct)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        // No month: this month.
        var now = await _client.GetFromJsonAsync<ReceiptToDoResponse>($"/api/ledger/receipt-matches?entityId={Business}", Ct);
        now!.Month.ShouldMatch(@"^\d{4}-\d{2}$");
    }
}
