namespace CoinOp.Contracts.Deadlines;

/// <summary>
/// Published by the Deadlines module (Levels, #32) once per deadline per reminder window: when an open deadline comes
/// within <see cref="DeadlineReminderRules.FirstNoticeDays"/> days of its due date, and again within
/// <see cref="DeadlineReminderRules.LastNoticeDays"/> days. A new due date (the deadline edited) starts over. Reminders are
/// in-app only: nothing sends an email for it.
/// </summary>
/// <param name="Kind">The deadline kind's name, such as Filing or Renewal.</param>
/// <param name="Window">The window it entered: <see cref="DeadlineReminderRules.FirstNoticeDays"/> or <see cref="DeadlineReminderRules.LastNoticeDays"/>.</param>
/// <param name="DaysLeft">Whole days from the sweep's day to the due date.</param>
public sealed record DeadlineReminder(
    Guid DeadlineId,
    string TenantId,
    Guid EntityId,
    string Title,
    string Kind,
    DateOnly DueOn,
    int Window,
    int DaysLeft,
    DateTimeOffset NoticedAt);

/// <summary>The numbers behind <see cref="DeadlineReminder"/>, so consumers and the UI agree on them.</summary>
public static class DeadlineReminderRules
{
    /// <summary>The first reminder: this many days or fewer before the due date.</summary>
    public const int FirstNoticeDays = 14;

    /// <summary>The last reminder: this many days or fewer before the due date (down to the due day itself).</summary>
    public const int LastNoticeDays = 3;
}
