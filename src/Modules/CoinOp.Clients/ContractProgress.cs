using System.Text.Json.Serialization;

namespace CoinOp.Clients;

// Worlds (#41): income received against expected, per contract and per client, and the renewal calendar. Worked out when
// asked from the contracts and their expected payments; nothing is stored. Every figure is one entity's (a client and its
// contracts belong to one player), never added up across players.

/// <summary>One overdue expected payment: expected, past its due date and not (fully) received.</summary>
/// <param name="RemainingCents">What is still to come on it.</param>
/// <param name="DaysOverdue">Days since its due date (1 the day after).</param>
public sealed record OverduePaymentResponse(
    Guid Id,
    Guid ContractId,
    string ContractTitle,
    string Label,
    DateOnly DueDate,
    long RemainingCents,
    bool IsEstimate,
    int DaysOverdue);

/// <summary>A signed contract's income: received against expected to date, and over its whole term when that is known.</summary>
/// <param name="ExpectedToDateCents">The payments due up to today (waived ones left out).</param>
/// <param name="ReceivedToDateCents">What has been received towards those payments.</param>
/// <param name="ToDateIsEstimate">Some payment due to date is an hourly estimate.</param>
/// <param name="NotEstimatedCount">Payments due to date with no amount to expect yet (hourly without expected hours).</param>
/// <param name="ReceivedCents">Everything received on the contract, payments not due yet included.</param>
/// <param name="TermExpectedCents">
/// What the whole term is expected to bring (waived ones left out, invoiced amounts where set). Null when it can't be told:
/// an open-ended retainer or hourly contract, or an hourly payment with no amount to expect.
/// </param>
/// <param name="TermIsEstimate">The term figure includes hourly estimates.</param>
/// <param name="TermEnd">The day the term ends: the end date, or the day it ended.</param>
/// <param name="OverdueCents">What is still to come on the overdue payments.</param>
public sealed record ContractProgressResponse(
    Guid ContractId,
    Guid ClientId,
    Guid EntityId,
    string Title,
    ContractStatus Status,
    DateOnly StartDate,
    DateOnly? TermEnd,
    long ExpectedToDateCents,
    long ReceivedToDateCents,
    bool ToDateIsEstimate,
    int NotEstimatedCount,
    long ReceivedCents,
    long? TermExpectedCents,
    bool TermIsEstimate,
    int OverdueCount,
    long OverdueCents,
    List<OverduePaymentResponse> Overdue);

/// <summary>A client's income across its signed contracts (all the same entity's), and each contract's.</summary>
public sealed record ClientProgressResponse(
    Guid ClientId,
    Guid EntityId,
    string ClientName,
    long ExpectedToDateCents,
    long ReceivedToDateCents,
    bool ToDateIsEstimate,
    long ReceivedCents,
    int OverdueCount,
    long OverdueCents,
    List<ContractProgressResponse> Contracts,
    List<OverduePaymentResponse> Overdue);

[JsonConverter(typeof(JsonStringEnumConverter<CalendarEntryKind>))]
public enum CalendarEntryKind
{
    /// <summary>An active contract's end date: renew it or let it end.</summary>
    ContractEnds,
    /// <summary>A milestone payment due, not received yet.</summary>
    MilestoneDue,
    /// <summary>
    /// An active contract whose end date has passed: never renewed or ended. Dated on its end date, so its days left are
    /// negative. Renew it or end it.
    /// </summary>
    ContractLapsed,
}

/// <param name="DaysLeft">Days from today (0 today; negative for a lapsed contract: days since its end date).</param>
/// <param name="Label">The milestone's name; for an end, the contract's title.</param>
/// <param name="AmountCents">A milestone's amount still to come; empty for an end.</param>
/// <param name="CanRenew">An active contract with an end date (lapsed included) can be renewed.</param>
public sealed record CalendarEntryResponse(
    DateOnly Date,
    int DaysLeft,
    CalendarEntryKind Kind,
    Guid ContractId,
    Guid ClientId,
    string ClientName,
    string ContractTitle,
    string Label,
    long? AmountCents,
    bool CanRenew);

/// <summary>
/// The player's contract ends and milestones from <paramref name="From"/> (today) to <paramref name="To"/>, and before them
/// any active contract whose end date has already passed (<see cref="CalendarEntryKind.ContractLapsed"/>).
/// </summary>
public sealed record RenewalCalendarResponse(DateOnly From, DateOnly To, List<CalendarEntryResponse> Entries);

/// <summary>Pure rules for the progress bars and the renewal calendar (#41).</summary>
public static class ContractProgress
{
    /// <summary>How far ahead the renewal calendar looks.</summary>
    public const int CalendarMonths = 12;

    /// <summary>
    /// A signed contract's progress from its saved expected payments. To date: the payments due on or before today, waived
    /// ones left out, and what has been received towards them. The term: every payment its terms say to expect up to the
    /// end, the saved ones as they stand (invoiced, waived or received); unknown for an open-ended retainer or hourly contract.
    /// </summary>
    public static ContractProgressResponse For(Contract c, IReadOnlyList<ExpectedPayment> saved, DateOnly today)
    {
        var own = saved.Where(p => p.ContractId == c.Id).ToList();
        var counted = own.Where(p => p.Status != ExpectedPaymentStatus.Waived).ToList();
        var due = counted.Where(p => p.DueDate <= today).ToList();
        var overdue = Overdue(c, own, today);

        var (term, termEstimate) = Term(c, own, today);
        return new ContractProgressResponse(
            c.Id, c.ClientId, c.EntityId, c.Title, c.Status, c.StartDate, LastDay(c),
            due.Sum(p => p.AmountCents),
            due.Sum(p => p.ReceivedCents),
            due.Any(p => p.IsEstimate),
            due.Count(p => p.AmountUnknown),
            own.Sum(p => p.ReceivedCents),
            term,
            termEstimate,
            overdue.Count,
            overdue.Sum(p => p.RemainingCents),
            overdue);
    }

    /// <summary>The contract's overdue payments, oldest first.</summary>
    public static List<OverduePaymentResponse> Overdue(Contract c, IEnumerable<ExpectedPayment> saved, DateOnly today) =>
        saved.Where(p => p.ContractId == c.Id && p.StatusOn(today) == ExpectedPaymentStatus.Overdue)
            .OrderBy(p => p.DueDate).ThenBy(p => p.Label, StringComparer.OrdinalIgnoreCase)
            .Select(p => new OverduePaymentResponse(p.Id, c.Id, c.Title, p.Label, p.DueDate, p.RemainingCents, p.IsEstimate,
                today.DayNumber - p.DueDate.DayNumber))
            .ToList();

    /// <summary>The term's expected total and whether it holds estimates, or null when it can't be told.</summary>
    private static (long? Cents, bool Estimate) Term(Contract c, IReadOnlyList<ExpectedPayment> own, DateOnly today)
    {
        var last = LastDay(c);
        // Open-ended: only milestones have a known total (each is due on its own date).
        if (last is null && c.Rates.Any(r => r.Terms.Kind != BillingKind.Milestone)) return (null, false);

        var byId = own.ToDictionary(p => p.Id);
        long total = 0;
        var estimate = false;
        foreach (var s in ExpectedPaymentSchedule.For(c, today, last ?? DateOnly.MaxValue))
        {
            if (byId.ContainsKey(ExpectedPaymentSchedule.StableId(c.Id, s.Key))) continue; // counted below as it stands
            if (s.IsEstimate && s.AmountCents == 0) return (null, false);
            total += s.AmountCents;
            estimate |= s.IsEstimate;
        }
        foreach (var p in own.Where(p => p.Status != ExpectedPaymentStatus.Waived))
        {
            if (p.AmountUnknown) return (null, false);
            total += p.AmountCents;
            estimate |= p.IsEstimate;
        }
        return (total, estimate);
    }

    /// <summary>The term's last day: the end date, or the day it ended if that was earlier.</summary>
    public static DateOnly? LastDay(Contract c) =>
        c.EndDate is { } end && c.EndedOn is { } ended ? (ended < end ? ended : end) : c.EndedOn ?? c.EndDate;

    /// <summary>A client's progress: each signed contract's (drafts expect nothing), and the totals across them.</summary>
    public static ClientProgressResponse ForClient(
        Client client, IEnumerable<Contract> contracts, IReadOnlyList<ExpectedPayment> saved, DateOnly today)
    {
        var list = contracts.Where(c => c.ClientId == client.Id && c.SignedOn is not null)
            .OrderBy(c => c.Status == ContractStatus.Ended).ThenByDescending(c => c.StartDate)
            .ThenBy(c => c.Title, StringComparer.OrdinalIgnoreCase)
            .Select(c => For(c, saved, today)).ToList();
        var overdue = list.SelectMany(c => c.Overdue).OrderBy(p => p.DueDate)
            .ThenBy(p => p.ContractTitle, StringComparer.OrdinalIgnoreCase).ThenBy(p => p.Label, StringComparer.OrdinalIgnoreCase).ToList();
        return new ClientProgressResponse(
            client.Id, client.EntityId, client.Name,
            list.Sum(c => c.ExpectedToDateCents),
            list.Sum(c => c.ReceivedToDateCents),
            list.Any(c => c.ToDateIsEstimate),
            list.Sum(c => c.ReceivedCents),
            overdue.Count,
            overdue.Sum(p => p.RemainingCents),
            list,
            overdue);
    }

    /// <summary>
    /// The renewal calendar, from today to <see cref="CalendarMonths"/> months ahead, by date: each active contract's end date
    /// (renew it or let it end) and each milestone payment due and not received yet. An active contract whose end date has
    /// already passed (never renewed or ended) is listed too, however long ago, as lapsed: renew it or end it.
    /// </summary>
    public static RenewalCalendarResponse Calendar(
        IEnumerable<Client> clients, IEnumerable<Contract> contracts, IEnumerable<ExpectedPayment> saved, DateOnly today)
    {
        var to = today.AddMonths(CalendarMonths);
        var names = clients.ToDictionary(c => c.Id, c => c.Name);
        var byId = contracts.ToDictionary(c => c.Id);
        string Name(Guid clientId) => names.GetValueOrDefault(clientId, "");
        bool InWindow(DateOnly d) => d >= today && d <= to;

        var ends = byId.Values
            .Where(c => c.Status == ContractStatus.Active && c.EndDate is { } end && InWindow(end))
            .Select(c => new CalendarEntryResponse(c.EndDate!.Value, c.EndDate.Value.DayNumber - today.DayNumber, CalendarEntryKind.ContractEnds,
                c.Id, c.ClientId, Name(c.ClientId), c.Title, c.Title, null, true));
        var lapsed = byId.Values
            .Where(c => c.Status == ContractStatus.Active && c.EndDate is { } end && end < today)
            .Select(c => new CalendarEntryResponse(c.EndDate!.Value, c.EndDate.Value.DayNumber - today.DayNumber, CalendarEntryKind.ContractLapsed,
                c.Id, c.ClientId, Name(c.ClientId), c.Title, c.Title, null, true));
        var milestones = saved
            .Where(p => p.Kind == BillingKind.Milestone && p.StatusOn(today) == ExpectedPaymentStatus.Expected && InWindow(p.DueDate)
                && byId.TryGetValue(p.ContractId, out var c) && c.Status == ContractStatus.Active)
            .Select(p => new CalendarEntryResponse(p.DueDate, p.DueDate.DayNumber - today.DayNumber, CalendarEntryKind.MilestoneDue,
                p.ContractId, p.ClientId, Name(p.ClientId), byId[p.ContractId].Title, p.Label, p.RemainingCents, false));

        var entries = lapsed.Concat(ends).Concat(milestones)
            .OrderBy(e => e.Date).ThenBy(e => e.Kind).ThenBy(e => e.ClientName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(e => e.ContractTitle, StringComparer.OrdinalIgnoreCase).ThenBy(e => e.Label, StringComparer.OrdinalIgnoreCase)
            .ToList();
        return new RenewalCalendarResponse(today, to, entries);
    }
}
