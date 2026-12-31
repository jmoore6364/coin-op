using System.Text.Json.Serialization;
using Marten.Metadata;

namespace CoinOp.Clients;

// Worlds (#38): each contract is its own event stream: ContractDrafted, then ContractSigned, RateChanged, ContractRenewed and
// ContractEnded. An inline projection keeps the Contract read model (status, current terms, the history) up to date in the
// same transaction as the events.

[JsonConverter(typeof(JsonStringEnumConverter<ContractStatus>))]
public enum ContractStatus
{
    /// <summary>Drafted, not signed yet.</summary>
    Draft,
    /// <summary>Signed and not ended.</summary>
    Active,
    Ended,
}

[JsonConverter(typeof(JsonStringEnumConverter<BillingKind>))]
public enum BillingKind
{
    /// <summary>A fixed amount every month or quarter.</summary>
    Retainer,
    /// <summary>A rate per hour, invoiced monthly or every two weeks.</summary>
    Hourly,
    /// <summary>Named amounts due on set dates.</summary>
    Milestone,
}

[JsonConverter(typeof(JsonStringEnumConverter<RetainerPeriod>))]
public enum RetainerPeriod
{
    Monthly,
    Quarterly,
}

[JsonConverter(typeof(JsonStringEnumConverter<InvoiceCadence>))]
public enum InvoiceCadence
{
    Monthly,
    BiWeekly,
}

[JsonConverter(typeof(JsonStringEnumConverter<ContractChange>))]
public enum ContractChange
{
    Drafted,
    Signed,
    RateChanged,
    Renewed,
    Ended,
}

public sealed record Milestone(string Name, long AmountCents, DateOnly DueDate);

/// <summary>
/// How a contract bills, one record for all three kinds, told apart by <see cref="Kind"/>. Only the fields of that kind are
/// kept (the others are cleared when saved). Amounts are whole cents.
/// </summary>
/// <param name="AmountCents">Retainer: the amount each period.</param>
/// <param name="Every">Retainer: monthly or quarterly.</param>
/// <param name="DueDay">Retainer: the day of the month it is due, 1 to 31 (the last day in a shorter month).</param>
/// <param name="HourlyRateCents">Hourly: the rate per hour.</param>
/// <param name="Cadence">Hourly: invoiced monthly or every two weeks.</param>
/// <param name="ExpectedHours">Hourly, optional: the hours expected each invoice period, for an estimate.</param>
/// <param name="Milestones">Milestone: each one's name, amount and due date.</param>
public sealed record BillingTerms(
    BillingKind Kind,
    long? AmountCents = null,
    RetainerPeriod? Every = null,
    int? DueDay = null,
    long? HourlyRateCents = null,
    InvoiceCadence? Cadence = null,
    int? ExpectedHours = null,
    List<Milestone>? Milestones = null)
{
    public static BillingTerms Retainer(long amountCents, RetainerPeriod every, int dueDay) =>
        new(BillingKind.Retainer, AmountCents: amountCents, Every: every, DueDay: dueDay);

    public static BillingTerms Hourly(long rateCents, InvoiceCadence cadence, int? expectedHours = null) =>
        new(BillingKind.Hourly, HourlyRateCents: rateCents, Cadence: cadence, ExpectedHours: expectedHours);

    public static BillingTerms ByMilestone(params Milestone[] milestones) => new(BillingKind.Milestone, Milestones: [.. milestones]);
}

/// <summary>The terms in force from a day on, until the next period's day.</summary>
public sealed record TermsPeriod(DateOnly From, BillingTerms Terms);

/// <summary>One change in a contract's history, oldest first.</summary>
/// <param name="On">The day it applies: the start date, the day signed, the day a rate takes effect, the new end date, or the day ended.</param>
/// <param name="Terms">The terms it set, if any.</param>
/// <param name="Note">Drafted: the title. Ended: the reason.</param>
public sealed record ContractHistoryEntry(ContractChange Change, DateOnly On, DateTimeOffset At, BillingTerms? Terms, string? Note);

public sealed record ContractDrafted(
    Guid ContractId,
    Guid ClientId,
    Guid EntityId,
    string Title,
    DateOnly StartDate,
    DateOnly? EndDate,
    BillingTerms Terms,
    DateTimeOffset At);

public sealed record ContractSigned(Guid ContractId, DateOnly SignedOn, DateTimeOffset At);

/// <summary>New terms from <paramref name="EffectiveOn"/> on. Earlier periods keep the terms they had.</summary>
public sealed record RateChanged(Guid ContractId, DateOnly EffectiveOn, BillingTerms Terms, DateTimeOffset At);

/// <summary>A new end date; new terms, when given, apply from the day after the old end date.</summary>
public sealed record ContractRenewed(Guid ContractId, DateOnly NewEndDate, BillingTerms? Terms, DateTimeOffset At);

public sealed record ContractEnded(Guid ContractId, DateOnly EndedOn, string Reason, DateTimeOffset At);

/// <summary>A contract as it stands: the inline snapshot of its own stream.</summary>
public sealed class Contract : ITenanted
{
    public Guid Id { get; set; }
    public string? TenantId { get; set; }
    public Guid EntityId { get; set; }
    public Guid ClientId { get; set; }
    public string Title { get; set; } = "";
    public DateOnly StartDate { get; set; }
    public DateOnly? EndDate { get; set; }
    public ContractStatus Status { get; set; }
    public DateOnly? SignedOn { get; set; }
    public DateOnly? EndedOn { get; set; }
    public string? EndReason { get; set; }
    /// <summary>The terms in force from each day on, oldest first. The first starts on the start date.</summary>
    public List<TermsPeriod> Rates { get; set; } = [];
    public List<ContractHistoryEntry> History { get; set; } = [];
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }

    /// <summary>The latest terms: those of the last period.</summary>
    [JsonIgnore]
    public BillingTerms? Terms => Rates.Count == 0 ? null : Rates[^1].Terms;

    public void Apply(ContractDrafted e)
    {
        Id = e.ContractId;
        ClientId = e.ClientId;
        EntityId = e.EntityId;
        Title = e.Title;
        StartDate = e.StartDate;
        EndDate = e.EndDate;
        Status = ContractStatus.Draft;
        Rates = [new TermsPeriod(e.StartDate, e.Terms)];
        History = [new ContractHistoryEntry(ContractChange.Drafted, e.StartDate, e.At, e.Terms, e.Title)];
        CreatedAt = e.At;
        UpdatedAt = e.At;
    }

    public void Apply(ContractSigned e)
    {
        Status = ContractStatus.Active;
        SignedOn = e.SignedOn;
        History.Add(new ContractHistoryEntry(ContractChange.Signed, e.SignedOn, e.At, null, null));
        UpdatedAt = e.At;
    }

    public void Apply(RateChanged e)
    {
        SetTermsFrom(e.EffectiveOn, e.Terms);
        History.Add(new ContractHistoryEntry(ContractChange.RateChanged, e.EffectiveOn, e.At, e.Terms, null));
        UpdatedAt = e.At;
    }

    public void Apply(ContractRenewed e)
    {
        if (e.Terms is not null && EndDate is { } oldEnd) SetTermsFrom(oldEnd.AddDays(1), e.Terms);
        EndDate = e.NewEndDate;
        History.Add(new ContractHistoryEntry(ContractChange.Renewed, e.NewEndDate, e.At, e.Terms, null));
        UpdatedAt = e.At;
    }

    public void Apply(ContractEnded e)
    {
        Status = ContractStatus.Ended;
        EndedOn = e.EndedOn;
        EndReason = e.Reason;
        History.Add(new ContractHistoryEntry(ContractChange.Ended, e.EndedOn, e.At, null, e.Reason));
        UpdatedAt = e.At;
    }

    /// <summary>A new period from <paramref name="from"/>; one starting the same day is replaced.</summary>
    private void SetTermsFrom(DateOnly from, BillingTerms terms)
    {
        Rates.RemoveAll(r => r.From >= from);
        Rates.Add(new TermsPeriod(from, terms));
    }
}

/// <summary>
/// Pure rules for contracts. The transitions (anything else is 409 Conflict):
/// <list type="bullet">
/// <item>Sign: only a Draft. It becomes Active.</item>
/// <item>Change rate: a Draft or an Active contract, not an Ended one. The new terms apply from the effective date, which is
/// on or after the start date, on or after the latest terms' date (the same day replaces them) and not after the end date.</item>
/// <item>Renew: only an Active contract with an end date (an open-ended one has nothing to renew). The new end date is
/// after the current one; new terms, if given, apply from the day after the old end date.</item>
/// <item>End: a Draft (it was never signed) or an Active contract, once. An Active one ends on or after the day it was
/// signed. The reason is required.</item>
/// <item>Ended is final: nothing more can be appended.</item>
/// </list>
/// Bad input (a missing reason, a date out of range or in the wrong order) is a validation problem instead.
/// </summary>
public static class ContractRules
{
    public static readonly DateOnly Earliest = new(1900, 1, 1);
    public static readonly DateOnly Latest = new(2199, 12, 31);
    public const int MaxTitleLength = 120;
    public const int MaxReasonLength = 200;
    public const int MaxMilestones = 50;
    public const int MaxMilestoneNameLength = 80;
    public const long MaxAmountCents = 100_000_000_00; // $100 million: anything bigger is a typo.
    public const int MaxExpectedHours = 744; // a month of every hour

    public static string? CannotSign(Contract c) => c.Status switch
    {
        ContractStatus.Draft => null,
        ContractStatus.Active => "That contract is already signed.",
        _ => "That contract has ended.",
    };

    public static string? CannotChangeRate(Contract c) =>
        c.Status == ContractStatus.Ended ? "That contract has ended. Its terms can't change." : null;

    public static string? CannotRenew(Contract c) => c.Status switch
    {
        ContractStatus.Draft => "Only a signed contract can be renewed. Sign it first.",
        ContractStatus.Ended => "That contract has ended. Draft a new one instead.",
        _ when c.EndDate is null => "That contract has no end date, so there is nothing to renew.",
        _ => null,
    };

    public static string? CannotEnd(Contract c) => c.Status == ContractStatus.Ended ? "That contract has already ended." : null;

    public static bool InRange(DateOnly day) => day >= Earliest && day <= Latest;

    /// <summary>The terms with only their kind's fields, names trimmed and milestones by due date.</summary>
    public static BillingTerms Clean(BillingTerms t) => t.Kind switch
    {
        BillingKind.Retainer => BillingTerms.Retainer(t.AmountCents ?? 0, t.Every ?? RetainerPeriod.Monthly, t.DueDay ?? 1),
        BillingKind.Hourly => BillingTerms.Hourly(t.HourlyRateCents ?? 0, t.Cadence ?? InvoiceCadence.Monthly, t.ExpectedHours),
        _ => new BillingTerms(BillingKind.Milestone, Milestones: (t.Milestones ?? [])
            .Select(m => m with { Name = m.Name.Trim() }).OrderBy(m => m.DueDate).ThenBy(m => m.Name, StringComparer.OrdinalIgnoreCase).ToList()),
    };

    /// <summary>
    /// What one invoice period is expected to bring: a retainer's amount, or an hourly rate times the expected hours. Null for
    /// hourly terms without expected hours, and for milestones (each has its own amount).
    /// </summary>
    public static long? PeriodEstimateCents(BillingTerms t) => t.Kind switch
    {
        BillingKind.Retainer => t.AmountCents,
        BillingKind.Hourly when t.HourlyRateCents is { } rate && t.ExpectedHours is { } hours => rate * hours,
        _ => null,
    };

    public static void ValidateTerms(BillingTerms? t, Dictionary<string, string[]> errors, string key = "terms")
    {
        if (t is null)
        {
            errors[key] = ["Pick how it bills: retainer, hourly or milestones."];
            return;
        }
        switch (t.Kind)
        {
            case BillingKind.Retainer:
                if (AmountProblem(t.AmountCents) is { } amount) errors[$"{key}.amountCents"] = [amount];
                if (t.Every is not { } every || !Enum.IsDefined(every)) errors[$"{key}.every"] = ["Pick monthly or quarterly."];
                if (t.DueDay is not { } day || day < 1 || day > 31) errors[$"{key}.dueDay"] = ["Pick the day of the month it is due, 1 to 31."];
                break;
            case BillingKind.Hourly:
                if (AmountProblem(t.HourlyRateCents) is { } rate) errors[$"{key}.hourlyRateCents"] = [rate];
                if (t.Cadence is not { } cadence || !Enum.IsDefined(cadence)) errors[$"{key}.cadence"] = ["Pick monthly or every two weeks."];
                if (t.ExpectedHours is { } hours && (hours < 1 || hours > MaxExpectedHours))
                    errors[$"{key}.expectedHours"] = [$"Expected hours are 1 to {MaxExpectedHours}, or leave them out."];
                break;
            case BillingKind.Milestone:
                var milestones = t.Milestones ?? [];
                if (milestones.Count == 0) errors[$"{key}.milestones"] = ["Add at least one milestone."];
                else if (milestones.Count > MaxMilestones) errors[$"{key}.milestones"] = [$"Keep {MaxMilestones} milestones or fewer."];
                else if (milestones.Any(m => string.IsNullOrWhiteSpace(m.Name))) errors[$"{key}.milestones"] = ["Every milestone needs a name."];
                else if (milestones.Any(m => m.Name.Trim().Length > MaxMilestoneNameLength))
                    errors[$"{key}.milestones"] = [$"A milestone name must be {MaxMilestoneNameLength} characters or fewer."];
                else if (milestones.Select(m => AmountProblem(m.AmountCents)).FirstOrDefault(p => p is not null) is { } problem)
                    errors[$"{key}.milestones"] = [$"A milestone amount: {problem}"];
                else if (milestones.Any(m => !InRange(m.DueDate))) errors[$"{key}.milestones"] = ["Pick milestone due dates between 1900 and 2199."];
                break;
            default:
                errors[$"{key}.kind"] = ["Pick retainer, hourly or milestones."];
                break;
        }
    }

    private static string? AmountProblem(long? cents) => cents switch
    {
        null or <= 0 => "Enter an amount more than zero.",
        > MaxAmountCents => "That amount is too big.",
        _ => null,
    };

    public static Dictionary<string, string[]> ValidateDraft(DraftContractRequest r)
    {
        var errors = new Dictionary<string, string[]>();
        if (string.IsNullOrWhiteSpace(r.Title)) errors["title"] = ["Title is required."];
        else if (r.Title.Trim().Length > MaxTitleLength) errors["title"] = [$"Title must be {MaxTitleLength} characters or fewer."];
        if (!InRange(r.StartDate)) errors["startDate"] = ["Pick a start date between 1900 and 2199."];
        if (r.EndDate is { } end && (!InRange(end) || end < r.StartDate)) errors["endDate"] = ["The end date is on or after the start date."];
        ValidateTerms(r.Terms, errors);
        return errors;
    }

    public static Dictionary<string, string[]> ValidateSign(Contract c, SignContractRequest r)
    {
        var errors = new Dictionary<string, string[]>();
        if (!InRange(r.SignedOn)) errors["signedOn"] = ["Pick the day it was signed, between 1900 and 2199."];
        return errors;
    }

    public static Dictionary<string, string[]> ValidateRateChange(Contract c, ChangeRateRequest r)
    {
        var errors = new Dictionary<string, string[]>();
        var latest = c.Rates.Count == 0 ? c.StartDate : c.Rates[^1].From;
        if (!InRange(r.EffectiveOn)) errors["effectiveOn"] = ["Pick a day between 1900 and 2199."];
        else if (r.EffectiveOn < c.StartDate) errors["effectiveOn"] = [$"New terms start on or after the contract's start ({c.StartDate:yyyy-MM-dd})."];
        else if (r.EffectiveOn < latest) errors["effectiveOn"] = [$"New terms start on or after the latest ones ({latest:yyyy-MM-dd})."];
        else if (c.EndDate is { } end && r.EffectiveOn > end) errors["effectiveOn"] = [$"New terms start on or before the end date ({end:yyyy-MM-dd}). Renew it first."];
        ValidateTerms(r.Terms, errors);
        return errors;
    }

    public static Dictionary<string, string[]> ValidateRenew(Contract c, RenewContractRequest r)
    {
        var errors = new Dictionary<string, string[]>();
        if (!InRange(r.NewEndDate)) errors["newEndDate"] = ["Pick a day between 1900 and 2199."];
        else if (c.EndDate is { } end && r.NewEndDate <= end) errors["newEndDate"] = [$"The new end date is after the current one ({end:yyyy-MM-dd})."];
        if (r.Terms is not null) ValidateTerms(r.Terms, errors);
        return errors;
    }

    public static Dictionary<string, string[]> ValidateEnd(Contract c, EndContractRequest r)
    {
        var errors = new Dictionary<string, string[]>();
        if (!InRange(r.EndedOn)) errors["endedOn"] = ["Pick a day between 1900 and 2199."];
        else if (c.SignedOn is { } signed && r.EndedOn < signed) errors["endedOn"] = [$"It ends on or after the day it was signed ({signed:yyyy-MM-dd})."];
        if (string.IsNullOrWhiteSpace(r.Reason)) errors["reason"] = ["Say why it ended."];
        else if (r.Reason.Trim().Length > MaxReasonLength) errors["reason"] = [$"Keep the reason to {MaxReasonLength} characters."];
        return errors;
    }
}

public sealed record DraftContractRequest(string Title, DateOnly StartDate, DateOnly? EndDate, BillingTerms Terms);

public sealed record SignContractRequest(DateOnly SignedOn);

public sealed record ChangeRateRequest(DateOnly EffectiveOn, BillingTerms Terms);

/// <param name="Terms">Leave out to keep the current terms.</param>
public sealed record RenewContractRequest(DateOnly NewEndDate, BillingTerms? Terms);

public sealed record EndContractRequest(DateOnly EndedOn, string Reason);

/// <param name="Terms">The latest terms.</param>
/// <param name="PeriodEstimateCents">What one period of the latest terms is expected to bring, when it can be told (retainer, or hourly with expected hours).</param>
public sealed record ContractResponse(
    Guid Id,
    Guid EntityId,
    Guid ClientId,
    string Title,
    DateOnly StartDate,
    DateOnly? EndDate,
    ContractStatus Status,
    DateOnly? SignedOn,
    DateOnly? EndedOn,
    string? EndReason,
    BillingTerms Terms,
    long? PeriodEstimateCents,
    List<TermsPeriod> Rates,
    List<ContractHistoryEntry> History)
{
    public static ContractResponse From(Contract c) => new(
        c.Id, c.EntityId, c.ClientId, c.Title, c.StartDate, c.EndDate, c.Status, c.SignedOn, c.EndedOn, c.EndReason,
        c.Terms!, ContractRules.PeriodEstimateCents(c.Terms!), c.Rates, c.History);
}
