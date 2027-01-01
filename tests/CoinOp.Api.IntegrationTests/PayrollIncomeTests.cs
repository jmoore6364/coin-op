using System.Net;
using System.Net.Http.Json;
using System.Text.RegularExpressions;
using CoinOp.Clients;
using CoinOp.Contracts.Clients;
using CoinOp.Contracts.Ledger;
using CoinOp.Payroll;
using Marten;
using Microsoft.Extensions.DependencyInjection;
using Wolverine;
using Wolverine.Tracking;

namespace CoinOp.Api.IntegrationTests;

// Payroll (#44): where each contract coin goes. Payroll keeps its own copy of the contract income Worlds confirms (from
// PaymentReceived and PaymentUnmatched, never from Clients' schema) and sets it against the pay runs' cost, by month and for the
// year to date, one entity at a time. Each test pins the clock to a year of its own. Made-up names and figures only.
[Collection(ApiCollection.Name)]
public sealed class PayrollIncomeTests(ApiFactory factory)
{
    private static readonly Guid Business = Guid.Parse("0b9f6a52-3c1d-4b8e-9a51-0c0f1e7d2a01");
    private static readonly Guid Personal = Guid.Parse("0b9f6a52-3c1d-4b8e-9a51-0c0f1e7d2a02");
    private static readonly Guid NotOnAccount = Guid.Parse("00000000-0000-0000-0000-0000000000ff");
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

    /// <summary>Delivers <paramref name="message"/> as if its module published it (again), and waits for it to be handled.</summary>
    private Task<ITrackedSession> Deliver(object message) =>
        factory.Host.TrackActivity().Timeout(TimeSpan.FromSeconds(30))
            .ExecuteAndWaitAsync((IMessageContext context) => context.PublishAsync(message).AsTask());

    private async Task<IncomeVersusPayroll> Income(Guid entity, int? year = null)
    {
        var response = await _client.GetAsync($"/api/payroll/income?entityId={entity}{(year is { } y ? $"&year={y}" : "")}", Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        return (await response.Content.ReadFromJsonAsync<IncomeVersusPayroll>(Ct))!;
    }

    private async Task<List<ContractIncome>> Stored(Guid transactionId)
    {
        await using var session = factory.Services.GetRequiredService<IPayrollStore>().QuerySession(Tenant);
        return [.. await session.Query<ContractIncome>().Where(i => i.Id == transactionId).ToListAsync(Ct)];
    }

    private async Task PayRun(Guid entity, string label, DateOnly pay, long gross, long employer, long fees)
    {
        var details = new PayRunDetails(pay, pay.AddDays(-14), pay, label, gross, 0, employer, fees, 0, gross);
        var response = await _client.PostAsJsonAsync($"/api/payroll/pay-runs?entityId={entity}", details, Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.Created, await response.Content.ReadAsStringAsync(Ct));
    }

    /// <summary>A client with a payer name and a signed monthly retainer due on the 1st, from <paramref name="start"/>.</summary>
    private async Task<(ClientResponse Client, ContractResponse Contract, List<ExpectedPaymentResponse> Payments)> Retainer(
        Guid entity, long cents, DateOnly start)
    {
        var created = await _client.PostAsJsonAsync($"/api/clients?entityId={entity}", new ClientDetails($"Sample Client {Tag()}", [$"SAMPLE PAYER {Tag()}"], null), Ct);
        created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync(Ct));
        var client = (await created.Content.ReadFromJsonAsync<ClientResponse>(Ct))!;
        var drafted = await _client.PostAsJsonAsync($"/api/clients/{client.Id}/contracts?entityId={entity}",
            new DraftContractRequest($"Sample retainer {Tag()}", start, null, BillingTerms.Retainer(cents, RetainerPeriod.Monthly, 1)), Ct);
        drafted.StatusCode.ShouldBe(HttpStatusCode.Created);
        var contract = (await drafted.Content.ReadFromJsonAsync<ContractResponse>(Ct))!;
        (await _client.PostAsJsonAsync($"/api/clients/contracts/{contract.Id}/sign?entityId={entity}", new SignContractRequest(start), Ct))
            .StatusCode.ShouldBe(HttpStatusCode.OK);
        var payments = (await _client.GetFromJsonAsync<List<ExpectedPaymentResponse>>(
            $"/api/clients/expected-payments?entityId={entity}&contractId={contract.Id}", Ct))!;
        return (client, contract, payments);
    }

    private Task<ITrackedSession> Deposit(Guid entity, Guid id, long cents, DateOnly on) =>
        Deliver(new TransactionRecorded(Tenant, entity, Guid.NewGuid(), id, on, cents, $"ACH SAMPLE {Tag()}", DateTimeOffset.UtcNow));

    [Fact]
    public async Task Income_confirmed_in_Worlds_is_set_against_payroll_and_an_unmatch_takes_it_off()
    {
        using var _ = PinTo(D(2071, 3, 20));
        var (client, contract, payments) = await Retainer(Business, 4_000_00, D(2071, 1, 1));
        var (_, other, otherPayments) = await Retainer(Business, 1_000_00, D(2071, 1, 1));
        var january = payments.Single(p => p.DueDate == D(2071, 1, 1));
        var february = payments.Single(p => p.DueDate == D(2071, 2, 1));
        var otherJanuary = otherPayments.Single(p => p.DueDate == D(2071, 1, 1));
        Guid d1 = Guid.NewGuid(), d2 = Guid.NewGuid(), d3 = Guid.NewGuid();
        await Deposit(Business, d1, 4_000_00, D(2071, 1, 3));
        await Deposit(Business, d2, 4_000_00, D(2071, 2, 2));
        await Deposit(Business, d3, 1_000_00, D(2071, 1, 5));

        async Task Match(ExpectedPaymentResponse p, Guid transaction)
        {
            HttpResponseMessage matched = null!;
            var tracked = await Track(async () => matched = await _client.PostAsJsonAsync(
                $"/api/clients/expected-payments/{p.Id}/match?entityId={Business}", new MatchPaymentRequest(transaction, false), Ct));
            matched.StatusCode.ShouldBe(HttpStatusCode.OK, await matched.Content.ReadAsStringAsync(Ct));
            tracked.FindEnvelopesWithMessageType<PaymentReceived>().Select(e => (PaymentReceived)e.Message!).ShouldContain(m => m.TransactionId == transaction);
        }
        await Match(january, d1);
        await Match(february, d2);
        await Match(otherJanuary, d3);

        // Payroll learned each one, by the deposit's id, with the contract's ids and the deposit's amount and day.
        var stored = (await Stored(d1)).Single();
        stored.EntityId.ShouldBe(Business);
        stored.ClientId.ShouldBe(client.Id);
        stored.ContractId.ShouldBe(contract.Id);
        stored.ExpectedPaymentId.ShouldBe(january.Id);
        stored.AmountCents.ShouldBe(4_000_00);
        stored.ReceivedOn.ShouldBe(D(2071, 1, 3));

        var label = $"Owner {Tag()}";
        await PayRun(Business, label, D(2071, 1, 15), 2_000_00, 153_00, 45_00);
        await PayRun(Business, label, D(2071, 2, 15), 2_000_00, 153_00, 45_00);
        // After today: not in the year to date.
        await PayRun(Business, label, D(2071, 4, 15), 2_000_00, 153_00, 45_00);

        var view = await Income(Business, 2071);
        view.EntityId.ShouldBe(Business);
        view.Through.ShouldBe(D(2071, 3, 20));
        view.Months.Select(m => m.Month).ShouldBe(["2071-01", "2071-02", "2071-03"]);
        var jan = view.Months[0];
        jan.IncomeCents.ShouldBe(5_000_00);
        jan.Payments.ShouldBe(2);
        jan.PayRuns.ShouldBe(1);
        jan.GrossCents.ShouldBe(2_000_00);
        jan.EmployerTaxesCents.ShouldBe(153_00);
        jan.FeesCents.ShouldBe(45_00);
        jan.PayrollCostCents.ShouldBe(2_198_00);
        jan.LeftCents.ShouldBe(2_802_00);
        view.Months[1].IncomeCents.ShouldBe(4_000_00);
        view.Months[1].LeftCents.ShouldBe(1_802_00);
        view.Months[2].ShouldBe(new IncomeMonth("2071-03", 0, 0, 0, 0, 0, 0, 0, 0));
        view.ToDate.ShouldBe(new IncomeMonth("2071", 3, 9_000_00, 2, 4_000_00, 306_00, 90_00, 4_396_00, 4_604_00));

        // By contract, largest first, with the payroll cost split by income: 8/9 and 1/9 of $4,396.00, to the cent.
        view.Contracts.Select(c => c.ContractId).ShouldBe([contract.Id, other.Id]);
        view.Contracts[0].ShouldBe(new ContractIncomeLine(contract.Id, client.Id, 2, 8_000_00, 3_907_56, 4_092_44));
        view.Contracts[1].IncomeCents.ShouldBe(1_000_00);
        view.Contracts[1].PayrollShareCents.ShouldBe(488_44);
        view.Contracts.Sum(c => c.PayrollShareCents).ShouldBe(view.ToDate.PayrollCostCents);
        view.Years.ShouldContain(2071);

        // Personal sees none of it: never combined.
        var personal = await Income(Personal, 2071);
        personal.ToDate.IncomeCents.ShouldBe(0);
        personal.Contracts.ShouldBeEmpty();

        // Unmatched in Worlds: off the figures.
        HttpResponseMessage unmatched = null!;
        var tracked = await Track(async () => unmatched = await _client.DeleteAsync($"/api/clients/payment-matches/{d2}?entityId={Business}", Ct));
        unmatched.StatusCode.ShouldBe(HttpStatusCode.OK, await unmatched.Content.ReadAsStringAsync(Ct));
        tracked.FindEnvelopesWithMessageType<PaymentUnmatched>().Select(e => (PaymentUnmatched)e.Message!).ShouldContain(m => m.TransactionId == d2);
        (await Stored(d2)).ShouldBeEmpty();
        var after = await Income(Business, 2071);
        after.Months[1].IncomeCents.ShouldBe(0);
        after.Contracts[0].IncomeCents.ShouldBe(4_000_00);
        after.Contracts[0].Payments.ShouldBe(1);
        after.ToDate.LeftCents.ShouldBe(5_000_00 - 4_396_00);
    }

    [Fact]
    public async Task The_events_are_handled_idempotently()
    {
        using var _ = PinTo(D(2072, 6, 30));
        var (contractId, clientId, paymentId, transactionId) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var received = new PaymentReceived(Tenant, Personal, clientId, contractId, paymentId, transactionId, 1_234_56, D(2072, 5, 4), false);

        // Delivered twice: one income.
        await Deliver(received);
        var first = (await Stored(transactionId)).Single();
        await Deliver(received);
        var again = (await Stored(transactionId)).Single();
        again.RecordedAt.ShouldBe(first.RecordedAt);
        (await Income(Personal, 2072)).ToDate.IncomeCents.ShouldBe(1_234_56);

        // Nothing to take off for an unmatch of another payment: it stays.
        await Deliver(new PaymentUnmatched(Tenant, Personal, clientId, contractId, Guid.NewGuid(), transactionId, 1_234_56));
        (await Stored(transactionId)).ShouldHaveSingleItem();

        // Unmatched twice: taken off once, and the second finds nothing to do.
        var unmatched = new PaymentUnmatched(Tenant, Personal, clientId, contractId, paymentId, transactionId, 1_234_56);
        await Deliver(unmatched);
        await Deliver(unmatched);
        (await Stored(transactionId)).ShouldBeEmpty();
        (await Income(Personal, 2072)).ToDate.IncomeCents.ShouldBe(0);

        // Matched again, as part of another payment: the new figures replace nothing but its own.
        var rematched = received with { ExpectedPaymentId = Guid.NewGuid(), Partial = true };
        await Deliver(rematched);
        var now = (await Stored(transactionId)).Single();
        now.ExpectedPaymentId.ShouldBe(rematched.ExpectedPaymentId);
        now.Partial.ShouldBeTrue();

        // Money out is never contract income.
        var nothing = received with { TransactionId = Guid.NewGuid(), AmountCents = 0 };
        await Deliver(nothing);
        (await Stored(nothing.TransactionId)).ShouldBeEmpty();

        // The Business entity never sees Personal's.
        (await Income(Business, 2072)).Contracts.ShouldNotContain(c => c.ContractId == contractId);
    }

    [Fact]
    public async Task Without_a_year_it_is_this_year_and_a_year_to_come_has_nothing_to_date()
    {
        using var _ = PinTo(D(2073, 2, 10));
        var view = await Income(Business);
        view.Year.ShouldBe(2073);
        view.Through.ShouldBe(D(2073, 2, 10));
        view.Months.Select(m => m.Month).ShouldBe(["2073-01", "2073-02"]);

        var later = await Income(Business, 2074);
        later.Through.ShouldBeNull();
        later.Months.ShouldBeEmpty();
        later.ToDate.ShouldBe(new IncomeMonth("2074", 0, 0, 0, 0, 0, 0, 0, 0));

        var past = await Income(Business, 2070);
        past.Through.ShouldBe(D(2070, 12, 31));
        past.Months.Count.ShouldBe(12);
    }

    /// <summary>The handlers keep to Payroll's own store: every statement they send names the "payroll" schema only.</summary>
    [Fact]
    public async Task The_handlers_only_touch_the_payroll_schema()
    {
        var store = factory.Services.GetRequiredService<IPayrollStore>();
        var capture = new SqlCapture();
        var options = store.Options.ShouldBeOfType<StoreOptions>();
        var original = options.Logger();
        options.Logger(capture);
        try
        {
            var e = new PaymentReceived(Tenant, Business, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), 50_00, D(2072, 7, 1), false);
            await Deliver(e);
            await Deliver(new PaymentUnmatched(Tenant, Business, e.ClientId, e.ContractId, e.ExpectedPaymentId, e.TransactionId, e.AmountCents));
        }
        finally
        {
            options.Logger(original);
        }

        var statements = capture.Statements;
        statements.ShouldContain(s => s.Contains("payroll.mt_doc_contractincome") || s.Contains("payroll.mt_upsert_contractincome"));
        var schemas = statements.SelectMany(s => Regex.Matches(s,
                @"(?<![\w.])""?(?<schema>[a-z_][a-z0-9_]*)""?\.""?mt_((doc|upsert|insert|update|overwrite)_[a-z0-9_]+|events|streams)\b",
                RegexOptions.IgnoreCase).Select(m => m.Groups["schema"].Value.ToLowerInvariant()))
            .Distinct().ToList();
        schemas.ShouldBe(["payroll"], "Payroll sent: " + string.Join(" | ", statements));
        foreach (var other in new[] { "documents", "subscriptions", "ledger", "deadlines", "clients", "coinop", "public" })
            statements.ShouldNotContain(s => Regex.IsMatch(s, $@"(?<![\w.]){other}\s*\.", RegexOptions.IgnoreCase), $"a statement names {other}.*");
    }

    [Fact]
    public async Task An_entity_not_on_the_account_is_forbidden()
    {
        (await _client.GetAsync($"/api/payroll/income?entityId={NotOnAccount}", Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await _client.GetAsync($"/api/payroll/income?entityId={NotOnAccount}&year=2071", Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }
}
