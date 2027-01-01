using System.Text.Json.Serialization;
using CoinOp.Contracts.Clients;
using Marten.Metadata;

namespace CoinOp.Clients;

// Worlds (#42): the documents a client asks the owner for (a certificate of insurance, bank proof, a workers' comp form, a
// W-9) and when each must be renewed by. Each due date becomes a Levels deadline through ClientRequirementDue. A requirement
// may name the Inventory document that answers it, by id only: Clients never reads the documents schema.

[JsonConverter(typeof(JsonStringEnumConverter<RequirementType>))]
public enum RequirementType
{
    CertificateOfInsurance,
    BankProof,
    WorkersCompForm,
    W9,
    Other,
}

[JsonConverter(typeof(JsonStringEnumConverter<RequirementRecurrence>))]
public enum RequirementRecurrence
{
    /// <summary>Once: the next renew-by date is given when it is renewed.</summary>
    None,
    Monthly,
    Quarterly,
    Yearly,
}

[JsonConverter(typeof(JsonStringEnumConverter<RequirementStatus>))]
public enum RequirementStatus
{
    /// <summary>More than <see cref="ClientDeadlineRules.NoticeDays"/> days to go.</summary>
    Current,
    /// <summary>Due within <see cref="ClientDeadlineRules.NoticeDays"/> days, today included.</summary>
    DueSoon,
    /// <summary>Its renew-by date has passed.</summary>
    Overdue,
}

/// <summary>What you can set on a requirement. The client (and so the entity) is fixed when it is added.</summary>
/// <param name="Name">Optional, but required for <see cref="RequirementType.Other"/>; left out, it is the type's name.</param>
/// <param name="DocumentId">The Inventory document that answers it, if any.</param>
public sealed record RequirementDetails(
    RequirementType Type,
    string? Name,
    DateOnly RenewBy,
    RequirementRecurrence Recurrence,
    Guid? DocumentId,
    string? Notes);

/// <summary>It was renewed: the next renew-by date, and optionally the Inventory document for it.</summary>
/// <param name="NextRenewBy">Left out for a recurring requirement, it is one period on from the current date.</param>
/// <param name="DocumentId">Left out to keep the linked document.</param>
public sealed record RenewRequirementRequest(DateOnly? NextRenewBy, Guid? DocumentId);

/// <param name="DaysLeft">Whole days from today to the renew-by date (negative when overdue).</param>
/// <param name="OnLevels">Its renew-by date was sent to Levels as a deadline.</param>
/// <param name="AnchorDay">
/// The day of the month a recurring one falls on (1 to 31), which the next renew-by date keeps: one anchored on the 31st
/// that is due on Feb 28 next falls on Mar 31.
/// </param>
public sealed record ClientRequirementResponse(
    Guid Id,
    Guid EntityId,
    Guid ClientId,
    RequirementType Type,
    string Name,
    DateOnly RenewBy,
    RequirementRecurrence Recurrence,
    Guid? DocumentId,
    string? Notes,
    int DaysLeft,
    RequirementStatus Status,
    bool OnLevels,
    DateOnly? LastRenewedOn,
    int AnchorDay)
{
    public static ClientRequirementResponse From(ClientRequirement r, DateOnly today) => new(
        r.Id, r.EntityId, r.ClientId, r.Type, r.Name, r.RenewBy, r.Recurrence, r.DocumentId, r.Notes,
        ClientRequirementRules.DaysLeft(r.RenewBy, today), ClientRequirementRules.StatusOn(r.RenewBy, today),
        r.DueNoticeSentFor == r.RenewBy, r.LastRenewedOn, r.AnchorDay == 0 ? r.RenewBy.Day : r.AnchorDay);
}

public sealed class ClientRequirement : ITenanted
{
    public Guid Id { get; set; }
    /// <summary>Filled in by Marten (conjoined tenancy).</summary>
    public string? TenantId { get; set; }
    public Guid EntityId { get; set; }
    public Guid ClientId { get; set; }
    public RequirementType Type { get; set; }
    public string Name { get; set; } = "";
    public DateOnly RenewBy { get; set; }
    /// <summary>The day of the month a recurring one falls on, so a month-end date stays at month end.</summary>
    public int AnchorDay { get; set; }
    public RequirementRecurrence Recurrence { get; set; }
    public Guid? DocumentId { get; set; }
    public string? Notes { get; set; }
    /// <summary>The renew-by date the last <see cref="ClientRequirementDue"/> was published for.</summary>
    public DateOnly? DueNoticeSentFor { get; set; }
    public DateOnly? LastRenewedOn { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }

    public void Apply(RequirementDetails d, DateTimeOffset now)
    {
        Type = d.Type;
        Name = ClientRequirementRules.NameOf(d.Type, d.Name);
        if (AnchorDay == 0 || d.RenewBy != RenewBy || d.Recurrence != Recurrence) AnchorDay = d.RenewBy.Day;
        RenewBy = d.RenewBy;
        Recurrence = d.Recurrence;
        DocumentId = d.DocumentId == Guid.Empty ? null : d.DocumentId;
        Notes = string.IsNullOrWhiteSpace(d.Notes) ? null : d.Notes.Trim();
        UpdatedAt = now;
    }

    /// <summary>Renewed on <paramref name="today"/>: the next renew-by date, and the new document when one is given.</summary>
    public void Renew(DateOnly next, Guid? documentId, DateOnly today, DateTimeOffset now)
    {
        if (next != ClientRequirementRules.NextRenewBy(RenewBy, AnchorDay, Recurrence)) AnchorDay = next.Day;
        RenewBy = next;
        if (documentId is { } doc && doc != Guid.Empty) DocumentId = doc;
        LastRenewedOn = today;
        UpdatedAt = now;
    }
}

/// <summary>A contract end date sent to Levels as <see cref="ContractRenewalDue"/>, kept so it is sent once. Id: <see cref="ClientRequirementRules.ContractNoticeKey"/>.</summary>
public sealed class ContractRenewalNotice : ITenanted
{
    public string Id { get; set; } = "";
    public string? TenantId { get; set; }
    public Guid ContractId { get; set; }
    public DateOnly EndsOn { get; set; }
    public DateTimeOffset SentAt { get; set; }
}

/// <summary>Pure rules for client requirements and the Clients deadline notices.</summary>
public static class ClientRequirementRules
{
    public const int MaxNameLength = 80;
    public const int MaxNotesLength = 2000;
    public const int MaxPerClient = 50;

    /// <summary>The type's name, as a requirement is called when no name is given.</summary>
    public static string TypeName(RequirementType type) => type switch
    {
        RequirementType.CertificateOfInsurance => "Certificate of insurance",
        RequirementType.BankProof => "Bank proof",
        RequirementType.WorkersCompForm => "Workers' comp form",
        RequirementType.W9 => "W-9",
        _ => "Other document",
    };

    /// <summary>The name given, with its spaces tidied, or the type's name.</summary>
    public static string NameOf(RequirementType type, string? name) =>
        string.IsNullOrWhiteSpace(name) ? TypeName(type) : string.Join(' ', name.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    public static int DaysLeft(DateOnly renewBy, DateOnly today) => renewBy.DayNumber - today.DayNumber;

    public static RequirementStatus StatusOn(DateOnly renewBy, DateOnly today) => DaysLeft(renewBy, today) switch
    {
        < 0 => RequirementStatus.Overdue,
        <= ClientDeadlineRules.NoticeDays => RequirementStatus.DueSoon,
        _ => RequirementStatus.Current,
    };

    public static int MonthsOf(RequirementRecurrence r) => r switch
    {
        RequirementRecurrence.Monthly => 1,
        RequirementRecurrence.Quarterly => 3,
        RequirementRecurrence.Yearly => 12,
        _ => 0,
    };

    /// <summary>One period on from <paramref name="renewBy"/>, on the anchor day or the last day of a shorter month. Null when it does not recur.</summary>
    public static DateOnly? NextRenewBy(DateOnly renewBy, int anchorDay, RequirementRecurrence recurrence)
    {
        var months = MonthsOf(recurrence);
        if (months == 0) return null;
        var month = new DateOnly(renewBy.Year, renewBy.Month, 1).AddMonths(months);
        return new DateOnly(month.Year, month.Month, Math.Clamp(anchorDay, 1, DateTime.DaysInMonth(month.Year, month.Month)));
    }

    /// <summary>
    /// Whether a requirement's renew-by date is to be sent to Levels today: within <see cref="ClientDeadlineRules.NoticeDays"/>
    /// days, or already passed (a requirement added late is still owed), and not sent for that date yet.
    /// </summary>
    public static bool RequirementNoticeDue(DateOnly renewBy, DateOnly? sentFor, DateOnly today) =>
        sentFor != renewBy && DaysLeft(renewBy, today) <= ClientDeadlineRules.NoticeDays;

    /// <summary>
    /// Whether an active contract's end date is to be sent to Levels today: from <see cref="ClientDeadlineRules.NoticeDays"/>
    /// days before it to the day itself. A contract without an end date has nothing to renew.
    /// </summary>
    public static bool ContractNoticeDue(ContractStatus status, DateOnly? endDate, DateOnly today) =>
        status == ContractStatus.Active && endDate is { } end && DaysLeft(end, today) is >= 0 and <= ClientDeadlineRules.NoticeDays;

    public static string ContractNoticeKey(Guid contractId, DateOnly endsOn) => $"{contractId:N}:{endsOn:yyyy-MM-dd}";

    public static Dictionary<string, string[]> Validate(RequirementDetails d)
    {
        var errors = new Dictionary<string, string[]>();
        if (!Enum.IsDefined(d.Type)) errors["type"] = ["Pick what the client asks for."];
        if (d.Type == RequirementType.Other && string.IsNullOrWhiteSpace(d.Name)) errors["name"] = ["Name the document the client asks for."];
        else if (d.Name?.Trim().Length > MaxNameLength) errors["name"] = [$"Name must be {MaxNameLength} characters or fewer."];
        if (!ContractRules.InRange(d.RenewBy)) errors["renewBy"] = ["Pick a renew-by date between 1900 and 2199."];
        if (!Enum.IsDefined(d.Recurrence)) errors["recurrence"] = ["Pick how often it is renewed."];
        if (d.Notes?.Trim().Length > MaxNotesLength) errors["notes"] = [$"Notes must be {MaxNotesLength} characters or fewer."];
        return errors;
    }

    /// <summary>The next renew-by date for a renewal, or the problems with the request.</summary>
    public static (DateOnly? Next, Dictionary<string, string[]> Errors) ValidateRenew(ClientRequirement r, RenewRequirementRequest request)
    {
        var errors = new Dictionary<string, string[]>();
        var next = request.NextRenewBy ?? NextRenewBy(r.RenewBy, r.AnchorDay, r.Recurrence);
        if (next is not { } day) errors["nextRenewBy"] = ["Pick the next renew-by date."];
        else if (!ContractRules.InRange(day)) errors["nextRenewBy"] = ["Pick a renew-by date between 1900 and 2199."];
        else if (day <= r.RenewBy) errors["nextRenewBy"] = [$"The next renew-by date is after the current one ({r.RenewBy:yyyy-MM-dd})."];
        return (errors.Count == 0 ? next : null, errors);
    }
}
