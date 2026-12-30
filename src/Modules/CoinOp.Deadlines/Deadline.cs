using System.Text.Json.Serialization;
using CoinOp.Contracts.Deadlines;
using Marten.Metadata;

namespace CoinOp.Deadlines;

// Levels (#31): a deadline of one entity. A recurring one, once done or skipped, makes the next occurrence.

[JsonConverter(typeof(JsonStringEnumConverter<DeadlineKind>))]
public enum DeadlineKind
{
    Filing,
    Renewal,
    ClientRequirement,
    Task,
}

[JsonConverter(typeof(JsonStringEnumConverter<DeadlineRecurrence>))]
public enum DeadlineRecurrence
{
    None,
    Monthly,
    Quarterly,
    Yearly,
}

[JsonConverter(typeof(JsonStringEnumConverter<DeadlineStatus>))]
public enum DeadlineStatus
{
    Open,
    Done,
    Skipped,
}

/// <summary>What you can set on a deadline. The entity is fixed when it is created.</summary>
public sealed record DeadlineDetails(
    string Title,
    DeadlineKind Kind,
    DateOnly DueDate,
    string? Notes,
    DeadlineRecurrence Recurrence);

public sealed record DeadlineResponse(
    Guid Id,
    Guid EntityId,
    string Title,
    DeadlineKind Kind,
    DateOnly DueDate,
    string? Notes,
    DeadlineRecurrence Recurrence,
    DeadlineStatus Status,
    DateOnly? CompletedOn,
    /// <summary>Whole days from today to the due date (negative when overdue); null once it is no longer open.</summary>
    int? DaysLeft,
    string? SourceModule,
    string? SourceId,
    Guid? PreviousId,
    /// <summary>The reminder window an open deadline is in (#32): 14 or 3 days out, or null.</summary>
    int? Reminder,
    /// <summary>Marked by the player as the Boss level of its year (#32).</summary>
    bool IsBoss)
{
    public static DeadlineResponse From(Deadline d, DateOnly today) => new(
        d.Id, d.EntityId, d.Title, d.Kind, d.DueDate, d.Notes, d.Recurrence, d.Status, d.CompletedOn,
        d.Status == DeadlineStatus.Open ? DeadlineRules.DaysLeft(d.DueDate, today) : null,
        d.SourceModule, d.SourceId, d.PreviousId,
        d.Status == DeadlineStatus.Open ? DeadlineRules.ReminderWindow(d.DueDate, today) : null,
        d.IsBoss);
}

/// <summary>The Boss level (#32): the deadline, whether the player marked it (or it is the default filing), and its year.</summary>
public sealed record BossLevelResponse(DeadlineResponse Deadline, bool Marked, int Year);

/// <summary>An entity's on-time streak and Boss level (#32).</summary>
public sealed record LevelsSummaryResponse(int Streak, BossLevelResponse? Boss);

/// <summary>A deadline closed as done or skipped, and the next occurrence when it recurs.</summary>
public sealed record DeadlineClosedResponse(DeadlineResponse Deadline, DeadlineResponse? Next);

public sealed class Deadline : ITenanted
{
    public Guid Id { get; set; }
    /// <summary>Filled in by Marten (conjoined tenancy).</summary>
    public string? TenantId { get; set; }
    public Guid EntityId { get; set; }
    public string Title { get; set; } = "";
    public DeadlineKind Kind { get; set; }
    public DateOnly DueDate { get; set; }
    /// <summary>
    /// The day of the month a recurring deadline falls on. Kept apart from the due date so a month-end deadline
    /// stays at month end: Jan 31, Feb 28, Mar 31, not Mar 28.
    /// </summary>
    public int AnchorDay { get; set; }
    public string? Notes { get; set; }
    public DeadlineRecurrence Recurrence { get; set; }
    public DeadlineStatus Status { get; set; } = DeadlineStatus.Open;
    public DateOnly? CompletedOn { get; set; }
    /// <summary>When it was done or skipped, to order the streak within a day (#32).</summary>
    public DateTimeOffset? ClosedAt { get; set; }
    /// <summary>The module and record that created it, for deadlines made from other modules' events (#33).</summary>
    public string? SourceModule { get; set; }
    public string? SourceId { get; set; }
    /// <summary>The occurrence this one follows, for a recurring deadline.</summary>
    public Guid? PreviousId { get; set; }
    /// <summary>The player's Boss level of the due date's year (#32). At most one per entity and year counts.</summary>
    public bool IsBoss { get; set; }
    public DateTimeOffset? BossMarkedAt { get; set; }
    /// <summary>The due date and window (14 or 3) the last <see cref="DeadlineReminder"/> was published for.</summary>
    public DateOnly? ReminderSentFor { get; set; }
    public int? ReminderSentWindow { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }

    public void Apply(DeadlineDetails d, DateTimeOffset now)
    {
        Title = d.Title.Trim();
        Kind = d.Kind;
        // Keep the anchor through an edit that leaves the date and recurrence alone, so editing the Feb 28 occurrence
        // of a Jan 31 monthly deadline still leads to Mar 31.
        if (AnchorDay == 0 || d.DueDate != DueDate || d.Recurrence != Recurrence) AnchorDay = d.DueDate.Day;
        DueDate = d.DueDate;
        Notes = string.IsNullOrWhiteSpace(d.Notes) ? null : d.Notes.Trim();
        Recurrence = d.Recurrence;
        UpdatedAt = now;
    }

    /// <summary>
    /// Closes an open deadline as done or skipped on <paramref name="today"/>. Returns the next occurrence when it recurs
    /// (a skipped period still has a next one), or null.
    /// </summary>
    public Deadline? Close(DeadlineStatus status, DateOnly today, DateTimeOffset now)
    {
        if (Status != DeadlineStatus.Open) throw new InvalidOperationException("Only an open deadline can be closed.");
        if (status == DeadlineStatus.Open) throw new ArgumentOutOfRangeException(nameof(status));
        Status = status;
        CompletedOn = today;
        ClosedAt = now;
        UpdatedAt = now;

        if (DeadlineRules.NextDue(DueDate, AnchorDay, Recurrence) is not { } next) return null;
        return new Deadline
        {
            Id = Guid.CreateVersion7(),
            EntityId = EntityId,
            Title = Title,
            Kind = Kind,
            DueDate = next,
            AnchorDay = AnchorDay,
            Notes = Notes,
            Recurrence = Recurrence,
            SourceModule = SourceModule,
            SourceId = SourceId,
            PreviousId = Id,
            CreatedAt = now,
            UpdatedAt = now,
        };
    }
}

/// <summary>Pure date rules for deadlines.</summary>
public static class DeadlineRules
{
    public static readonly DateOnly Earliest = new(1900, 1, 1);
    public static readonly DateOnly Latest = new(2199, 12, 31);
    public const int MaxTitleLength = 120;
    public const int MaxNotesLength = 2000;

    public static int DaysLeft(DateOnly due, DateOnly today) => due.DayNumber - today.DayNumber;

    public static int MonthsOf(DeadlineRecurrence recurrence) => recurrence switch
    {
        DeadlineRecurrence.Monthly => 1,
        DeadlineRecurrence.Quarterly => 3,
        DeadlineRecurrence.Yearly => 12,
        _ => 0,
    };

    /// <summary>
    /// The due date after <paramref name="due"/>: one period on, on <paramref name="anchorDay"/> or the last day of a
    /// shorter month (Jan 31 monthly is Feb 28, or Feb 29 in a leap year). Null when it does not recur.
    /// </summary>
    public static DateOnly? NextDue(DateOnly due, int anchorDay, DeadlineRecurrence recurrence)
    {
        var months = MonthsOf(recurrence);
        if (months == 0) return null;
        var month = new DateOnly(due.Year, due.Month, 1).AddMonths(months);
        var day = Math.Clamp(anchorDay, 1, DateTime.DaysInMonth(month.Year, month.Month));
        return new DateOnly(month.Year, month.Month, day);
    }

    /// <summary>
    /// The reminder window a deadline due on <paramref name="due"/> is in on <paramref name="today"/>: 3 from three days out
    /// to the due day, 14 from fourteen days out to four, otherwise (further off, or overdue) null.
    /// </summary>
    public static int? ReminderWindow(DateOnly due, DateOnly today)
    {
        var days = DaysLeft(due, today);
        if (days < 0) return null;
        if (days <= DeadlineReminderRules.LastNoticeDays) return DeadlineReminderRules.LastNoticeDays;
        if (days <= DeadlineReminderRules.FirstNoticeDays) return DeadlineReminderRules.FirstNoticeDays;
        return null;
    }

    /// <summary>
    /// Whether the sweep should publish a reminder for this deadline today: it is open, in a window, and that window was
    /// not reminded for this due date yet. A deadline first met inside the 3-day window gets only that one.
    /// </summary>
    public static bool ReminderDue(DeadlineStatus status, DateOnly due, DateOnly? sentFor, int? sentWindow, DateOnly today)
    {
        if (status != DeadlineStatus.Open) return false;
        if (ReminderWindow(due, today) is not { } window) return false;
        return sentFor != due || sentWindow is null || window < sentWindow;
    }

    /// <summary>
    /// The on-time streak: how many deadlines in a row, most recent first, were done on or before their due date. A late
    /// completion, or an open deadline whose due date has passed, ends it. Skipped deadlines neither count nor break it.
    /// A missed one is placed at the start of the day after its due date, when it passed, so anything done later that day
    /// comes after it; done ones on the same day go by the time they were done.
    /// </summary>
    public static int Streak(IEnumerable<Deadline> deadlines, DateOnly today)
    {
        var events = new List<(DateOnly Day, bool Missed, DateTimeOffset? At, bool OnTime)>();
        foreach (var d in deadlines)
        {
            if (d.Status == DeadlineStatus.Done && d.CompletedOn is { } done) events.Add((done, false, d.ClosedAt, done <= d.DueDate));
            else if (d.Status == DeadlineStatus.Open && d.DueDate < today) events.Add((d.DueDate.AddDays(1), true, null, false));
        }

        var streak = 0;
        foreach (var e in events.OrderByDescending(e => e.Day).ThenBy(e => e.Missed).ThenByDescending(e => e.At))
        {
            if (!e.OnTime) break;
            streak++;
        }
        return streak;
    }

    /// <summary>
    /// The Boss level: the deadline the player marked for this calendar year (the latest marked if more than one), or else
    /// the soonest open Filing due this year. When this year has neither, next year's is used, so the card is not empty in
    /// the last days of December. <c>Marked</c> says the player chose it. Null when there is none.
    /// </summary>
    public static (Deadline Deadline, bool Marked)? Boss(IReadOnlyCollection<Deadline> deadlines, DateOnly today)
    {
        foreach (var year in new[] { today.Year, today.Year + 1 })
        {
            var marked = deadlines.Where(d => d.IsBoss && d.DueDate.Year == year)
                .OrderByDescending(d => d.BossMarkedAt).FirstOrDefault();
            if (marked is not null) return (marked, true);

            var filing = deadlines.Where(d => d.Status == DeadlineStatus.Open && d.Kind == DeadlineKind.Filing && d.DueDate.Year == year)
                .OrderBy(d => d.DueDate).ThenBy(d => d.Title, StringComparer.OrdinalIgnoreCase).FirstOrDefault();
            if (filing is not null) return (filing, false);
        }
        return null;
    }

    public static Dictionary<string, string[]> Validate(DeadlineDetails d)
    {
        var errors = new Dictionary<string, string[]>();
        if (string.IsNullOrWhiteSpace(d.Title)) errors["title"] = ["Title is required."];
        else if (d.Title.Trim().Length > MaxTitleLength) errors["title"] = [$"Title must be {MaxTitleLength} characters or fewer."];
        if (!Enum.IsDefined(d.Kind)) errors["kind"] = ["Pick a kind."];
        if (!Enum.IsDefined(d.Recurrence)) errors["recurrence"] = ["Pick how often it repeats."];
        if (d.DueDate < Earliest || d.DueDate > Latest) errors["dueDate"] = ["Pick a due date between 1900 and 2199."];
        if (d.Notes?.Trim().Length > MaxNotesLength) errors["notes"] = [$"Notes must be {MaxNotesLength} characters or fewer."];
        return errors;
    }
}
