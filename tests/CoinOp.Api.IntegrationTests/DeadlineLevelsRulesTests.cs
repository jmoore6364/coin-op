using CoinOp.Deadlines;

namespace CoinOp.Api.IntegrationTests;

// Levels (#32): reminder windows, the on-time streak and the Boss level. Pure, no database.
public sealed class DeadlineLevelsRulesTests
{
    private static DateOnly D(int y, int m, int d) => new(y, m, d);
    private static readonly DateOnly Today = D(2027, 6, 15);

    private static Deadline Open(DateOnly due, DeadlineKind kind = DeadlineKind.Filing, string title = "Sample") =>
        new() { Id = Guid.NewGuid(), Title = title, Kind = kind, DueDate = due };

    private static Deadline Done(DateOnly due, DateOnly on, int minute = 0) => new()
    {
        Id = Guid.NewGuid(), Title = "Sample", DueDate = due, Status = DeadlineStatus.Done, CompletedOn = on,
        ClosedAt = new DateTimeOffset(on.ToDateTime(new TimeOnly(9, minute)), TimeSpan.Zero),
    };

    [Fact]
    public void Reminder_windows_are_14_and_3_days_out()
    {
        DeadlineRules.ReminderWindow(Today.AddDays(15), Today).ShouldBeNull();
        DeadlineRules.ReminderWindow(Today.AddDays(14), Today).ShouldBe(14);
        DeadlineRules.ReminderWindow(Today.AddDays(4), Today).ShouldBe(14);
        DeadlineRules.ReminderWindow(Today.AddDays(3), Today).ShouldBe(3);
        DeadlineRules.ReminderWindow(Today, Today).ShouldBe(3);
        // Overdue is not a reminder: it is overdue.
        DeadlineRules.ReminderWindow(Today.AddDays(-1), Today).ShouldBeNull();
    }

    [Fact]
    public void A_reminder_is_due_once_per_window_and_again_for_a_new_due_date()
    {
        var due = Today.AddDays(10);
        DeadlineRules.ReminderDue(DeadlineStatus.Open, due, null, null, Today).ShouldBeTrue();
        DeadlineRules.ReminderDue(DeadlineStatus.Open, due, due, 14, Today).ShouldBeFalse();
        // The 3-day window after the 14-day one.
        DeadlineRules.ReminderDue(DeadlineStatus.Open, due, due, 14, due.AddDays(-3)).ShouldBeTrue();
        DeadlineRules.ReminderDue(DeadlineStatus.Open, due, due, 3, due.AddDays(-3)).ShouldBeFalse();
        DeadlineRules.ReminderDue(DeadlineStatus.Open, due, due, 3, due).ShouldBeFalse();
        // Moved to a new date: starts over.
        DeadlineRules.ReminderDue(DeadlineStatus.Open, due, due.AddDays(-30), 3, Today).ShouldBeTrue();
        // Closed, too far off, or overdue: none.
        DeadlineRules.ReminderDue(DeadlineStatus.Done, due, null, null, Today).ShouldBeFalse();
        DeadlineRules.ReminderDue(DeadlineStatus.Open, Today.AddDays(30), null, null, Today).ShouldBeFalse();
        DeadlineRules.ReminderDue(DeadlineStatus.Open, Today.AddDays(-1), null, null, Today).ShouldBeFalse();
    }

    [Fact]
    public void The_streak_counts_on_time_completions_since_the_last_miss()
    {
        DeadlineRules.Streak([], Today).ShouldBe(0);
        DeadlineRules.Streak(
        [
            Done(D(2027, 6, 1), D(2027, 6, 1)),   // on the due day counts
            Done(D(2027, 6, 20), D(2027, 6, 10)), // early counts
            Done(D(2027, 5, 1), D(2027, 5, 3)),   // late: the streak before it is gone
            Done(D(2027, 4, 1), D(2027, 3, 30)),
        ], Today).ShouldBe(2);
    }

    [Fact]
    public void A_deadline_passing_while_open_resets_the_streak_and_skipped_ones_do_not_count()
    {
        var onTime = Done(D(2027, 6, 1), D(2027, 5, 30));
        var missed = Open(D(2027, 6, 10)); // passed on Jun 11
        var skipped = new Deadline { Title = "Skipped", DueDate = D(2027, 6, 12), Status = DeadlineStatus.Skipped, CompletedOn = D(2027, 6, 13) };
        DeadlineRules.Streak([onTime, missed, skipped], Today).ShouldBe(0);

        DeadlineRules.Streak([onTime, missed, skipped, Done(D(2027, 6, 30), D(2027, 6, 12))], Today).ShouldBe(1);
        // Open and due today has not passed yet.
        DeadlineRules.Streak([onTime, Open(Today)], Today).ShouldBe(1);
    }

    [Fact]
    public void On_one_day_the_streak_goes_by_the_time_of_day()
    {
        var day = D(2027, 6, 14);
        // Done on time, then a late one, then on time again: only the last counts.
        DeadlineRules.Streak([Done(day, day, 1), Done(D(2027, 6, 1), day, 2), Done(day, day, 3)], Today).ShouldBe(1);
        // A miss that passed at the start of the day comes before anything done that day.
        DeadlineRules.Streak([Open(day.AddDays(-1)), Done(day, day, 1)], Today).ShouldBe(1);
    }

    [Fact]
    public void The_boss_is_the_marked_one_of_the_year_or_the_next_open_filing()
    {
        var task = Open(D(2027, 7, 1), DeadlineKind.Task);
        var filingLate = Open(D(2027, 9, 15), title: "Annual report");
        var filingSoon = Open(D(2027, 7, 15), title: "Sales tax");
        var lastYear = Open(D(2026, 12, 31), title: "Old filing");
        var doneFiling = Done(D(2027, 6, 30), D(2027, 6, 1));
        doneFiling.Kind = DeadlineKind.Filing;

        var boss = DeadlineRules.Boss([task, filingLate, filingSoon, lastYear, doneFiling], Today);
        boss!.Value.Deadline.ShouldBe(filingSoon);
        boss.Value.Marked.ShouldBeFalse();

        filingLate.IsBoss = true;
        filingLate.BossMarkedAt = DateTimeOffset.UnixEpoch;
        boss = DeadlineRules.Boss([task, filingLate, filingSoon], Today);
        boss!.Value.Deadline.ShouldBe(filingLate);
        boss.Value.Marked.ShouldBeTrue();

        // A newer mark wins, even on a task; a mark in another year does not count for this one.
        task.IsBoss = true;
        task.BossMarkedAt = DateTimeOffset.UnixEpoch.AddDays(1);
        var nextYear = Open(D(2028, 1, 31));
        nextYear.IsBoss = true;
        nextYear.BossMarkedAt = DateTimeOffset.UnixEpoch.AddDays(2);
        DeadlineRules.Boss([task, filingLate, filingSoon, nextYear], Today)!.Value.Deadline.ShouldBe(task);
    }

    [Fact]
    public void With_nothing_left_this_year_the_boss_is_next_years()
    {
        var december = D(2027, 12, 30);
        var nextYearFiling = Open(D(2028, 4, 15));
        DeadlineRules.Boss([Open(D(2027, 12, 31), DeadlineKind.Task), nextYearFiling], december)!.Value.Deadline.ShouldBe(nextYearFiling);
        DeadlineRules.Boss([Open(D(2027, 12, 31), DeadlineKind.Task)], december).ShouldBeNull();
        DeadlineRules.Boss([], december).ShouldBeNull();
    }
}
