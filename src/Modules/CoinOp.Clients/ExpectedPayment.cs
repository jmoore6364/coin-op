using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using CoinOp.Contracts.Clients;
using Marten.Metadata;

namespace CoinOp.Clients;

// Worlds (#39): the payments a contract's terms say to expect. They are made from an active contract's terms (see
// ExpectedPaymentSchedule), again whenever the contract changes and by a daily sweep, and each new one is published as
// PaymentExpected. Matching them against the bank is #40 (PaymentMatching.cs).

/// <summary>
/// Where an expected payment stands. <see cref="Overdue"/> is never stored: it is an <see cref="Expected"/> one whose due
/// date has passed.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<ExpectedPaymentStatus>))]
public enum ExpectedPaymentStatus
{
    /// <summary>Not paid yet, and not past its due date.</summary>
    Expected,
    /// <summary>Paid (matched against the bank, #40).</summary>
    Received,
    /// <summary>Not paid yet, and past its due date.</summary>
    Overdue,
    /// <summary>Not expected any more: the user let it go.</summary>
    Waived,
}

/// <summary>One payment a contract's terms say to expect, with a stable id from the contract and its period or milestone.</summary>
public sealed class ExpectedPayment : ITenanted
{
    public Guid Id { get; set; }
    public string? TenantId { get; set; }
    public Guid EntityId { get; set; }
    public Guid ClientId { get; set; }
    public Guid ContractId { get; set; }
    /// <summary>What it is for within the contract ("R:2027-03-01", "H:2027-03-01", "M:2027-06-01:launch"); the id comes from it.</summary>
    public string Key { get; set; } = "";
    public BillingKind Kind { get; set; }
    public string Label { get; set; } = "";
    /// <summary>Hourly: the invoice period it covers.</summary>
    public DateOnly? PeriodStart { get; set; }
    public DateOnly? PeriodEnd { get; set; }
    public DateOnly DueDate { get; set; }
    /// <summary>What the terms say: the retainer or milestone amount, or the hourly estimate (zero without expected hours).</summary>
    public long ScheduledCents { get; set; }
    /// <summary>The scheduled amount is an estimate (hourly).</summary>
    public bool ScheduledIsEstimate { get; set; }
    /// <summary>The amount actually invoiced, once the user sets it. The terms never change it.</summary>
    public long? InvoicedCents { get; set; }
    public string? InvoiceNumber { get; set; }
    /// <summary>Expected, Received or Waived (Overdue is worked out, see <see cref="StatusOn"/>).</summary>
    public ExpectedPaymentStatus Status { get; set; }
    public DateTimeOffset? WaivedAt { get; set; }
    /// <summary>What confirmed deposits have paid towards it so far (#40): a full match, or partial ones.</summary>
    public long ReceivedCents { get; set; }
    /// <summary>The day the deposit that paid it in full posted, once it is received.</summary>
    public DateOnly? ReceivedOn { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }

    [JsonIgnore]
    public long AmountCents => InvoicedCents ?? ScheduledCents;

    [JsonIgnore]
    public bool IsEstimate => InvoicedCents is null && ScheduledIsEstimate;

    /// <summary>
    /// Received (even in part), waived or invoiced: the user's (or the bank's) word, which new terms never change or remove.
    /// </summary>
    [JsonIgnore]
    public bool Settled => Status != ExpectedPaymentStatus.Expected || InvoicedCents is not null || ReceivedCents > 0;

    /// <summary>What is still to come: the amount less what has been received, never below zero.</summary>
    [JsonIgnore]
    public long RemainingCents => Math.Max(0, AmountCents - ReceivedCents);

    /// <summary>An hourly payment with no expected hours and no invoiced amount: nothing to compare a deposit's amount with.</summary>
    [JsonIgnore]
    public bool AmountUnknown => IsEstimate && AmountCents == 0;

    public ExpectedPaymentStatus StatusOn(DateOnly today) =>
        Status == ExpectedPaymentStatus.Expected && DueDate < today ? ExpectedPaymentStatus.Overdue : Status;
}

/// <summary>One payment the terms say to expect, before it is saved.</summary>
public sealed record ScheduledPayment(
    string Key,
    BillingKind Kind,
    string Label,
    DateOnly? PeriodStart,
    DateOnly? PeriodEnd,
    DateOnly DueDate,
    long AmountCents,
    bool IsEstimate);

/// <summary>What making the expected payments again does: the new ones, the changed ones and the removed ones (each published).</summary>
public sealed record ExpectedPaymentChanges(List<ExpectedPayment> Added, List<ExpectedPayment> Changed, List<ExpectedPayment> Removed);

/// <summary>
/// Pure rules for expected payments. From an active (or ended) contract's terms, each period of terms on its own:
/// <list type="bullet">
/// <item>Retainer: one each month (or quarter) on the due day, the last day of a shorter month. The first is the first due
/// day on or after the day the terms start; quarterly ones follow every three months from it.</item>
/// <item>Hourly: one per invoice period (calendar months, or two weeks from the day the terms start), due on the period's
/// last day, for the rate times the expected hours as an estimate (zero without expected hours) until the invoiced amount
/// is set.</item>
/// <item>Milestone: one per milestone of the terms, on its due date.</item>
/// </list>
/// Retainer and hourly payments are made for every period since the start and up to <see cref="ExpectedPaymentRules.HorizonMonths"/>
/// months ahead of today; milestones are all made, whenever they are due. Nothing is due after the end date or the day the
/// contract ended; a renewal moves the end date on, so more follow. A contract that was never signed (a draft, or one ended
/// as a draft) has none. An hourly estimate is for a full period, even when the period is cut short by new terms or the end.
/// </summary>
public static class ExpectedPaymentSchedule
{
    public const int MaxInvoiceNumberLength = 40;

    private static readonly CultureInfo En = CultureInfo.InvariantCulture;

    /// <summary>
    /// Every payment <paramref name="c"/>'s terms say to expect, by due date. Retainer and hourly ones go up to
    /// <paramref name="until"/> when given (the progress bar's whole term, #41), otherwise up to the rolling horizon.
    /// </summary>
    public static List<ScheduledPayment> For(Contract c, DateOnly today, DateOnly? until = null)
    {
        // Only a signed contract has payments to expect: a draft, or one ended without ever being signed, has none.
        if (c.Status == ContractStatus.Draft || c.SignedOn is null || c.Rates.Count == 0) return [];
        var last = Earlier(c.EndDate, c.EndedOn);
        var horizon = until ?? today.AddMonths(ExpectedPaymentRules.HorizonMonths);
        var list = new List<ScheduledPayment>();

        for (var i = 0; i < c.Rates.Count; i++)
        {
            var from = c.Rates[i].From < c.StartDate ? c.StartDate : c.Rates[i].From;
            var to = i + 1 < c.Rates.Count ? c.Rates[i + 1].From.AddDays(-1) : DateOnly.MaxValue;
            if (last is { } end && end < to) to = end;
            if (to < from) continue;

            var terms = c.Rates[i].Terms;
            switch (terms.Kind)
            {
                case BillingKind.Retainer:
                    list.AddRange(Retainer(terms, from, Earlier(to, horizon)!.Value));
                    break;
                case BillingKind.Hourly:
                    list.AddRange(Hourly(terms, from, to, horizon));
                    break;
                case BillingKind.Milestone:
                    // The first terms' milestones count from any date (one may be due before the start); later ones from their own start.
                    list.AddRange(Milestones(terms, i == 0 ? DateOnly.MinValue : from, to));
                    break;
            }
        }

        return list.OrderBy(p => p.DueDate).ThenBy(p => p.Key, StringComparer.Ordinal).ToList();
    }

    private static IEnumerable<ScheduledPayment> Retainer(BillingTerms t, DateOnly from, DateOnly until)
    {
        var day = t.DueDay ?? 1;
        var step = t.Every == RetainerPeriod.Quarterly ? 3 : 1;
        var month = new DateOnly(from.Year, from.Month, 1);
        if (DueIn(month, day) < from) month = month.AddMonths(1);
        for (; DueIn(month, day) <= until; month = month.AddMonths(step))
        {
            var due = DueIn(month, day);
            var label = step == 1
                ? $"Retainer for {month.ToString("MMMM yyyy", En)}"
                : $"Retainer for the quarter from {month.ToString("MMMM yyyy", En)}";
            yield return new ScheduledPayment($"R:{due:yyyy-MM-dd}", BillingKind.Retainer, label, null, null, due, t.AmountCents ?? 0, false);
        }
    }

    private static IEnumerable<ScheduledPayment> Hourly(BillingTerms t, DateOnly from, DateOnly to, DateOnly horizon)
    {
        var estimate = ContractRules.PeriodEstimateCents(t) ?? 0;
        var start = from;
        while (start <= to && start <= horizon)
        {
            var periodEnd = t.Cadence == InvoiceCadence.BiWeekly
                ? start.AddDays(13)
                : new DateOnly(start.Year, start.Month, DateTime.DaysInMonth(start.Year, start.Month));
            if (periodEnd > to) periodEnd = to;
            if (periodEnd > horizon) yield break;
            var label = $"Hours {start.ToString("MMM d", En)} – {periodEnd.ToString("MMM d, yyyy", En)}";
            yield return new ScheduledPayment($"H:{start:yyyy-MM-dd}", BillingKind.Hourly, label, start, periodEnd, periodEnd, estimate, true);
            if (periodEnd == DateOnly.MaxValue) yield break;
            start = periodEnd.AddDays(1);
        }
    }

    private static IEnumerable<ScheduledPayment> Milestones(BillingTerms t, DateOnly from, DateOnly to)
    {
        // Two milestones with the same name and due date are told apart by their order.
        var seen = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var m in (t.Milestones ?? []).Where(m => m.DueDate >= from && m.DueDate <= to))
        {
            var key = $"M:{m.DueDate:yyyy-MM-dd}:{m.Name.Trim().ToLowerInvariant()}";
            seen[key] = seen.GetValueOrDefault(key) + 1;
            if (seen[key] > 1) key += $"#{seen[key]}";
            yield return new ScheduledPayment(key, BillingKind.Milestone, m.Name.Trim(), null, null, m.DueDate, m.AmountCents, false);
        }
    }

    /// <summary>The due day in a month, the last day of a shorter month.</summary>
    public static DateOnly DueIn(DateOnly month, int day) =>
        new(month.Year, month.Month, Math.Min(day, DateTime.DaysInMonth(month.Year, month.Month)));

    private static DateOnly? Earlier(DateOnly? a, DateOnly? b) => a is null ? b : b is null ? a : a < b ? a : b;

    /// <summary>The id of a contract's expected payment: the same for the same contract and key, every time it is made.</summary>
    public static Guid StableId(Guid contractId, string key)
    {
        Span<byte> input = stackalloc byte[16];
        contractId.TryWriteBytes(input);
        var hash = SHA256.HashData([.. input, .. Encoding.UTF8.GetBytes(key)]);
        var bytes = hash.AsSpan(0, 16).ToArray();
        bytes[7] = (byte)((bytes[7] & 0x0F) | 0x80); // version 8: a name-based id of our own
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80); // RFC 4122 variant
        return new Guid(bytes);
    }

    /// <summary>
    /// Brings a contract's saved expected payments in line with its schedule. A new one is added. One that is not settled
    /// (received, waived or invoiced) takes the schedule's date, amount and label, or is removed when the schedule no longer
    /// has it (new terms, or the contract ended). Settled ones are never changed or removed.
    /// </summary>
    public static ExpectedPaymentChanges Reconcile(
        Contract c, IReadOnlyList<ExpectedPayment> saved, IReadOnlyList<ScheduledPayment> schedule, DateTimeOffset now)
    {
        var byId = saved.ToDictionary(p => p.Id);
        var added = new List<ExpectedPayment>();
        var changed = new List<ExpectedPayment>();
        var wanted = new HashSet<Guid>();

        foreach (var s in schedule)
        {
            var id = StableId(c.Id, s.Key);
            wanted.Add(id);
            if (!byId.TryGetValue(id, out var p))
            {
                added.Add(new ExpectedPayment
                {
                    Id = id, EntityId = c.EntityId, ClientId = c.ClientId, ContractId = c.Id, Key = s.Key, Kind = s.Kind, Label = s.Label,
                    PeriodStart = s.PeriodStart, PeriodEnd = s.PeriodEnd, DueDate = s.DueDate, ScheduledCents = s.AmountCents,
                    ScheduledIsEstimate = s.IsEstimate, Status = ExpectedPaymentStatus.Expected, CreatedAt = now, UpdatedAt = now,
                });
                continue;
            }
            if (p.Settled) continue;
            if (p.Kind == s.Kind && p.Label == s.Label && p.PeriodStart == s.PeriodStart && p.PeriodEnd == s.PeriodEnd
                && p.DueDate == s.DueDate && p.ScheduledCents == s.AmountCents && p.ScheduledIsEstimate == s.IsEstimate) continue;
            p.Kind = s.Kind;
            p.Label = s.Label;
            p.PeriodStart = s.PeriodStart;
            p.PeriodEnd = s.PeriodEnd;
            p.DueDate = s.DueDate;
            p.ScheduledCents = s.AmountCents;
            p.ScheduledIsEstimate = s.IsEstimate;
            p.UpdatedAt = now;
            changed.Add(p);
        }

        var removed = saved.Where(p => !wanted.Contains(p.Id) && !p.Settled).ToList();
        return new ExpectedPaymentChanges(added, changed, removed);
    }

    /// <summary>Why the payment can't be invoiced or waived (409), or null.</summary>
    public static string? CannotChange(ExpectedPayment p) => p.Status switch
    {
        ExpectedPaymentStatus.Received => "That payment has been received.",
        ExpectedPaymentStatus.Waived => "That payment was waived.",
        _ => null,
    };

    public static Dictionary<string, string[]> ValidateInvoice(SetInvoiceRequest r)
    {
        var errors = new Dictionary<string, string[]>();
        if (r.AmountCents <= 0) errors["amountCents"] = ["Enter the invoiced amount, more than zero."];
        else if (r.AmountCents > ContractRules.MaxAmountCents) errors["amountCents"] = ["That amount is too big."];
        if (r.InvoiceNumber is { } number && number.Trim().Length > MaxInvoiceNumberLength)
            errors["invoiceNumber"] = [$"Keep the invoice number to {MaxInvoiceNumberLength} characters."];
        return errors;
    }

    public static PaymentExpected Published(ExpectedPayment p, string tenantId) =>
        new(tenantId, p.EntityId, p.ClientId, p.ContractId, p.Id, p.DueDate, p.AmountCents, p.IsEstimate);

    public static PaymentExpectationChanged PublishedChange(ExpectedPayment p, string tenantId) =>
        new(tenantId, p.EntityId, p.ClientId, p.ContractId, p.Id, p.DueDate, p.AmountCents, p.IsEstimate);

    public static PaymentExpectationWithdrawn PublishedWithdrawal(ExpectedPayment p, string tenantId) =>
        new(tenantId, p.EntityId, p.ClientId, p.ContractId, p.Id);

    /// <summary>The messages for <paramref name="changes"/>: one for each new, changed and removed expected payment.</summary>
    public static List<object> Messages(ExpectedPaymentChanges changes, string tenantId) =>
    [
        .. changes.Added.Select(p => (object)Published(p, tenantId)),
        .. changes.Changed.Select(p => (object)PublishedChange(p, tenantId)),
        .. changes.Removed.Select(p => (object)PublishedWithdrawal(p, tenantId)),
    ];
}

/// <param name="AmountCents">The amount invoiced, in cents.</param>
/// <param name="InvoiceNumber">Optional: the invoice's number, as sent.</param>
public sealed record SetInvoiceRequest(long AmountCents, string? InvoiceNumber);

/// <param name="AmountCents">The invoiced amount once set, otherwise what the terms say.</param>
/// <param name="IsEstimate">An hourly estimate (rate times expected hours, zero without them) until the invoiced amount is set.</param>
/// <param name="ScheduledCents">What the terms say, invoiced or not.</param>
/// <param name="Status">Expected, Received, Overdue (expected and past its due date) or Waived.</param>
/// <param name="ReceivedCents">What confirmed deposits have paid towards it (#40).</param>
/// <param name="RemainingCents">The amount less what has been received.</param>
/// <param name="Matches">The deposits confirmed against it, oldest first.</param>
public sealed record ExpectedPaymentResponse(
    Guid Id,
    Guid EntityId,
    Guid ClientId,
    Guid ContractId,
    BillingKind Kind,
    string Label,
    DateOnly? PeriodStart,
    DateOnly? PeriodEnd,
    DateOnly DueDate,
    long AmountCents,
    bool IsEstimate,
    long ScheduledCents,
    bool Invoiced,
    string? InvoiceNumber,
    ExpectedPaymentStatus Status,
    DateTimeOffset? WaivedAt,
    long ReceivedCents,
    long RemainingCents,
    DateOnly? ReceivedOn,
    List<ReceivedDepositResponse> Matches)
{
    public static ExpectedPaymentResponse From(ExpectedPayment p, DateOnly today, IEnumerable<ReceivedDepositResponse>? matches = null) => new(
        p.Id, p.EntityId, p.ClientId, p.ContractId, p.Kind, p.Label, p.PeriodStart, p.PeriodEnd, p.DueDate, p.AmountCents,
        p.IsEstimate, p.ScheduledCents, p.InvoicedCents is not null, p.InvoiceNumber, p.StatusOn(today), p.WaivedAt,
        p.ReceivedCents, p.RemainingCents, p.ReceivedOn, [.. (matches ?? []).OrderBy(m => m.ReceivedOn).ThenBy(m => m.TransactionId)]);
}
