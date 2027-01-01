using System.Globalization;
using CoinOp.Contracts.Clients;
using Marten;
using Marten.Metadata;

namespace CoinOp.Payroll;

// Payroll (#44): where each contract coin goes. Payroll learns what the entity's client contracts brought in from the Clients
// module's PaymentReceived and PaymentUnmatched events (never by reading Clients' schema), keeps its own copy, one per deposit,
// and sets it against the pay runs' cost (gross pay plus employer taxes and fees), by month and for the year to date. One
// entity at a time: figures are never added up across entities. Display only: plain figures, no advice.

/// <summary>
/// A deposit the owner confirmed as paying one of the entity's client contracts (Clients' <see cref="PaymentReceived"/>), by the
/// deposit's ledger transaction id. Ids and the amount only: the client and contract names stay in Clients.
/// </summary>
public sealed class ContractIncome : ITenanted
{
    /// <summary>The deposit's ledger transaction id: a deposit pays one expected payment at most.</summary>
    public Guid Id { get; set; }
    public string? TenantId { get; set; }
    public Guid EntityId { get; set; }
    public Guid ClientId { get; set; }
    public Guid ContractId { get; set; }
    public Guid ExpectedPaymentId { get; set; }
    /// <summary>Whole cents, more than zero.</summary>
    public long AmountCents { get; set; }
    public DateOnly ReceivedOn { get; set; }
    /// <summary>It paid only part of the expected payment.</summary>
    public bool Partial { get; set; }
    public DateTimeOffset RecordedAt { get; set; }

    public static ContractIncome From(PaymentReceived e, DateTimeOffset now) => new()
    {
        Id = e.TransactionId, EntityId = e.EntityId, ClientId = e.ClientId, ContractId = e.ContractId,
        ExpectedPaymentId = e.ExpectedPaymentId, AmountCents = e.AmountCents, ReceivedOn = e.ReceivedOn, Partial = e.Partial, RecordedAt = now,
    };

    /// <summary>The same deposit, paying the same expected payment with the same figures: a redelivery, nothing to change.</summary>
    public bool Same(PaymentReceived e) => EntityId == e.EntityId && ClientId == e.ClientId && ContractId == e.ContractId
        && ExpectedPaymentId == e.ExpectedPaymentId && AmountCents == e.AmountCents && ReceivedOn == e.ReceivedOn && Partial == e.Partial;
}

/// <summary>
/// Keeps Payroll's copy of contract income. Both events come through one sequential local queue, in the order Clients recorded
/// them, and each is safe to deliver again: a received deposit is saved once by its transaction id, and an unmatch removes it
/// only while it still pays that expected payment.
/// </summary>
public static class ContractIncomeHandler
{
    public static async Task Handle(PaymentReceived message, IPayrollStore store, TimeProvider clock, CancellationToken ct)
    {
        if (message.AmountCents <= 0) return;
        await using var session = store.LightweightSession(message.TenantId);
        var existing = await session.LoadAsync<ContractIncome>(message.TransactionId, ct);
        if (existing is not null && existing.Same(message)) return;
        var income = ContractIncome.From(message, clock.GetUtcNow());
        if (existing is not null) income.RecordedAt = existing.RecordedAt;
        session.Store(income);
        await session.SaveChangesAsync(ct);
    }

    public static async Task Handle(PaymentUnmatched message, IPayrollStore store, CancellationToken ct)
    {
        await using var session = store.LightweightSession(message.TenantId);
        if (await session.LoadAsync<ContractIncome>(message.TransactionId, ct) is not { } income) return;
        // Matched again since (to another expected payment): that newer match stays.
        if (income.ExpectedPaymentId != message.ExpectedPaymentId) return;
        session.Delete(income);
        await session.SaveChangesAsync(ct);
    }
}

/// <summary>
/// One month (or the year to date) of one entity: contract income received, the pay runs' cost, and what is left.
/// <paramref name="Month"/> is "yyyy-MM", or "yyyy" for the year to date.
/// </summary>
/// <param name="Payments">Deposits received against the entity's contracts.</param>
/// <param name="PayrollCostCents">Gross pay plus employer taxes plus fees.</param>
/// <param name="LeftCents">Income minus payroll cost; negative when payroll cost more than the income.</param>
public sealed record IncomeMonth(
    string Month,
    int Payments,
    long IncomeCents,
    int PayRuns,
    long GrossCents,
    long EmployerTaxesCents,
    long FeesCents,
    long PayrollCostCents,
    long LeftCents);

/// <summary>One contract's income for the year to date. Names come from Worlds (Clients); Payroll keeps the ids only.</summary>
/// <param name="PayrollShareCents">
/// The year-to-date payroll cost split across the contracts in proportion to their income: an illustration, not a record of
/// what paid for what. The shares add up to the payroll cost exactly (0 each when there is no income).
/// </param>
/// <param name="LeftAfterShareCents">Income minus its share of payroll cost.</param>
public sealed record ContractIncomeLine(
    Guid ContractId,
    Guid ClientId,
    int Payments,
    long IncomeCents,
    long PayrollShareCents,
    long LeftAfterShareCents);

/// <summary>
/// One entity's contract income against its payroll for <paramref name="Year"/>, through <paramref name="Through"/> (today in
/// the current year, the year's last day for a past year, null for a year still to come). Months run from January to the month
/// of <paramref name="Through"/>. <paramref name="Years"/> lists every year with contract income or pay runs, newest first.
/// </summary>
public sealed record IncomeVersusPayroll(
    Guid EntityId,
    int Year,
    DateOnly? Through,
    List<IncomeMonth> Months,
    IncomeMonth ToDate,
    List<ContractIncomeLine> Contracts,
    List<int> Years);

public static class IncomeVersusPayrollCalc
{
    /// <summary>
    /// The view for one entity: the caller passes that entity's income and pay runs only. Anything dated after
    /// <paramref name="today"/> is left out, so the year to date means what it says.
    /// </summary>
    public static IncomeVersusPayroll For(Guid entityId, IReadOnlyCollection<ContractIncome> income, IReadOnlyCollection<PayRun> runs,
        int year, DateOnly today)
    {
        var first = new DateOnly(year, 1, 1);
        var last = new DateOnly(year, 12, 31);
        DateOnly? through = today < first ? null : today < last ? today : last;
        var inIncome = through is { } t ? income.Where(i => i.ReceivedOn >= first && i.ReceivedOn <= t).ToList() : [];
        var inRuns = through is { } u ? runs.Where(r => r.PayDate >= first && r.PayDate <= u).ToList() : [];

        var months = through is { } end
            ? Enumerable.Range(1, end.Month).Select(m => Month(
                string.Create(CultureInfo.InvariantCulture, $"{year:D4}-{m:D2}"),
                inIncome.Where(i => i.ReceivedOn.Month == m).ToList(),
                inRuns.Where(r => r.PayDate.Month == m).ToList())).ToList()
            : [];
        var toDate = Month(year.ToString("D4", CultureInfo.InvariantCulture), inIncome, inRuns);

        var byContract = inIncome.GroupBy(i => i.ContractId)
            .Select(g => (ContractId: g.Key, ClientId: g.First().ClientId, Payments: g.Count(), Income: g.Sum(i => i.AmountCents)))
            .OrderByDescending(c => c.Income).ThenBy(c => c.ContractId).ToList();
        var shares = Allocate(toDate.PayrollCostCents, [.. byContract.Select(c => c.Income)]);
        var contracts = byContract.Select((c, i) => new ContractIncomeLine(c.ContractId, c.ClientId, c.Payments, c.Income, shares[i], c.Income - shares[i]))
            .ToList();

        var years = income.Select(i => i.ReceivedOn.Year).Concat(runs.Select(r => r.PayDate.Year)).Distinct().OrderDescending().ToList();
        return new IncomeVersusPayroll(entityId, year, through, months, toDate, contracts, years);
    }

    private static IncomeMonth Month(string month, List<ContractIncome> income, List<PayRun> runs)
    {
        var incomeCents = income.Sum(i => i.AmountCents);
        var gross = runs.Sum(r => r.GrossCents);
        var employer = runs.Sum(r => r.EmployerTaxesCents);
        var fees = runs.Sum(r => r.FeesCents);
        var cost = gross + employer + fees;
        return new IncomeMonth(month, income.Count, incomeCents, runs.Count, gross, employer, fees, cost, incomeCents - cost);
    }

    /// <summary>
    /// Splits <paramref name="total"/> cents in proportion to <paramref name="weights"/> (none negative) in whole cents, by the
    /// largest remainder: each gets its exact share rounded down, then the cents left over go one each to the largest
    /// remainders (the earlier weight first on a tie). The parts always add up to <paramref name="total"/>; all are 0 when the
    /// weights add up to 0. Int128 keeps the products exact.
    /// </summary>
    public static long[] Allocate(long total, IReadOnlyList<long> weights)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(total);
        if (weights.Any(w => w < 0)) throw new ArgumentOutOfRangeException(nameof(weights), "Weights can't be negative.");
        var parts = new long[weights.Count];
        Int128 sum = 0;
        foreach (var w in weights) sum += w;
        if (sum == 0) return parts;

        var remainders = new Int128[weights.Count];
        long given = 0;
        for (var i = 0; i < weights.Count; i++)
        {
            var exact = (Int128)total * weights[i];
            parts[i] = (long)(exact / sum);
            remainders[i] = exact % sum;
            given += parts[i];
        }
        var leftOver = total - given;
        foreach (var i in Enumerable.Range(0, weights.Count).OrderByDescending(i => remainders[i]).ThenBy(i => i).Take((int)leftOver))
            parts[i]++;
        return parts;
    }
}
