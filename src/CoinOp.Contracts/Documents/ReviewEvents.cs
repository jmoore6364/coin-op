namespace CoinOp.Contracts.Documents;

/// <summary>
/// Published by the Documents module (#50) when the owner confirms a read document in the review queue and keeps one of its
/// suggested deadlines. Levels turns it into a deadline of the entity (source "Documents", shown as "from Inventory"), once per
/// document and date: a redelivery, or the document's own expiry notice for the same day, adds nothing, and a deadline deleted
/// or done is not made again.
/// </summary>
/// <param name="SuggestionId">The suggestion the owner picked (Inventory's own id for it).</param>
/// <param name="Title">As the owner left it in the review form, masked.</param>
/// <param name="Kind">The Levels kind, one of <c>IntakeDeadlineKinds</c> (Renewal, Task).</param>
/// <param name="Reason">Why the document suggests it, masked; becomes the deadline's notes.</param>
public sealed record DocumentDeadlineConfirmed(
    string TenantId,
    Guid EntityId,
    Guid DocumentId,
    Guid SuggestionId,
    string Title,
    DateOnly DueOn,
    string Kind,
    string? Reason,
    DateTimeOffset ConfirmedAt);

/// <summary>
/// Published by the Documents module (#50) when the owner confirms a contract in the review queue. Worlds (Clients) starts a
/// <b>draft</b> contract from it, never a signed one, with the stream id <paramref name="ContractId"/> so a redelivery drafts
/// nothing more. The client is <paramref name="ClientId"/> when the owner picked one of the entity's clients, else the
/// entity's client named <paramref name="ClientName"/> (ignoring case), else a new client of that name. Documents only
/// publishes this: it never reads or references Worlds.
/// </summary>
public sealed record ContractDocumentConfirmed(
    string TenantId,
    Guid EntityId,
    Guid DocumentId,
    Guid ContractId,
    Guid? ClientId,
    string ClientName,
    string Title,
    DateOnly StartDate,
    DateOnly? EndDate,
    ContractDocumentBilling Billing,
    DateTimeOffset ConfirmedAt);

/// <summary>
/// How a confirmed contract bills (#50), in the shape Worlds drafts it (its BillingTerms). Only the fields of
/// <paramref name="Kind"/> count. Amounts are whole cents.
/// </summary>
/// <param name="Kind">Retainer, Hourly or Milestone (<see cref="ContractDocumentBillingRules"/>).</param>
/// <param name="AmountCents">Retainer: the amount each period.</param>
/// <param name="Every">Retainer: Monthly or Quarterly.</param>
/// <param name="DueDay">Retainer: the day of the month it is due, 1 to 31.</param>
/// <param name="HourlyRateCents">Hourly: the rate per hour.</param>
/// <param name="Cadence">Hourly: Monthly or BiWeekly.</param>
/// <param name="ExpectedHours">Hourly, optional: the hours expected each invoice period.</param>
/// <param name="Milestones">Milestone: each one's name, amount and due date.</param>
public sealed record ContractDocumentBilling(
    string Kind,
    long? AmountCents = null,
    string? Every = null,
    int? DueDay = null,
    long? HourlyRateCents = null,
    string? Cadence = null,
    int? ExpectedHours = null,
    List<ContractDocumentMilestone>? Milestones = null);

/// <summary>One milestone of a confirmed contract: a named amount due on a day.</summary>
public sealed record ContractDocumentMilestone(string Name, long AmountCents, DateOnly DueDate);

/// <summary>The rules for <see cref="ContractDocumentBilling"/>, the same as Worlds' for a draft, so the review form and Worlds agree.</summary>
public static class ContractDocumentBillingRules
{
    public const string Retainer = "Retainer";
    public const string Hourly = "Hourly";
    public const string Milestone = "Milestone";

    public static readonly IReadOnlyList<string> Kinds = [Retainer, Hourly, Milestone];
    public static readonly IReadOnlyList<string> RetainerPeriods = ["Monthly", "Quarterly"];
    public static readonly IReadOnlyList<string> Cadences = ["Monthly", "BiWeekly"];

    /// <summary>$100 million, as Worlds allows: anything bigger is a typo.</summary>
    public const long MaxAmountCents = 100_000_000_00;
    public const int MaxMilestones = 50;
    public const int MaxMilestoneNameLength = 80;
    public const int MaxExpectedHours = 744;

    /// <summary>What is wrong with the terms, by field (prefixed with <paramref name="key"/>); empty when they can be drafted.</summary>
    public static Dictionary<string, string[]> Problems(ContractDocumentBilling? billing, string key = "billing")
    {
        var errors = new Dictionary<string, string[]>();
        if (billing is null || !Kinds.Contains(billing.Kind))
        {
            errors[$"{key}.kind"] = ["Pick how it bills: retainer, hourly or milestones."];
            return errors;
        }
        switch (billing.Kind)
        {
            case Retainer:
                if (AmountProblem(billing.AmountCents) is { } amount) errors[$"{key}.amountCents"] = [amount];
                if (billing.Every is null || !RetainerPeriods.Contains(billing.Every)) errors[$"{key}.every"] = ["Pick monthly or quarterly."];
                if (billing.DueDay is not (>= 1 and <= 31)) errors[$"{key}.dueDay"] = ["Pick the day of the month it is due, 1 to 31."];
                break;
            case Hourly:
                if (AmountProblem(billing.HourlyRateCents) is { } rate) errors[$"{key}.hourlyRateCents"] = [rate];
                if (billing.Cadence is null || !Cadences.Contains(billing.Cadence)) errors[$"{key}.cadence"] = ["Pick monthly or every two weeks."];
                if (billing.ExpectedHours is { } hours && (hours < 1 || hours > MaxExpectedHours))
                    errors[$"{key}.expectedHours"] = [$"Expected hours are 1 to {MaxExpectedHours}, or leave them out."];
                break;
            case Milestone:
                var milestones = billing.Milestones ?? [];
                if (milestones.Count == 0) errors[$"{key}.milestones"] = ["Add at least one milestone."];
                else if (milestones.Count > MaxMilestones) errors[$"{key}.milestones"] = [$"Keep {MaxMilestones} milestones or fewer."];
                else if (milestones.Any(m => string.IsNullOrWhiteSpace(m.Name))) errors[$"{key}.milestones"] = ["Every milestone needs a name."];
                else if (milestones.Any(m => m.Name.Trim().Length > MaxMilestoneNameLength))
                    errors[$"{key}.milestones"] = [$"A milestone name must be {MaxMilestoneNameLength} characters or fewer."];
                else if (milestones.Select(m => AmountProblem(m.AmountCents)).FirstOrDefault(p => p is not null) is { } problem)
                    errors[$"{key}.milestones"] = [$"A milestone amount: {problem}"];
                else if (milestones.Any(m => m.DueDate.Year is < 1900 or > 2199))
                    errors[$"{key}.milestones"] = ["Pick milestone due dates between 1900 and 2199."];
                break;
        }
        return errors;
    }

    private static string? AmountProblem(long? cents) => cents switch
    {
        null or <= 0 => "Enter an amount more than zero.",
        > MaxAmountCents => "That amount is too big.",
        _ => null,
    };
}
