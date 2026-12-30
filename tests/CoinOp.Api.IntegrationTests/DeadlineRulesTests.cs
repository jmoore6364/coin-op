using CoinOp.Deadlines;

namespace CoinOp.Api.IntegrationTests;

// Levels (#31): recurrence and validation rules. Pure, no database.
public sealed class DeadlineRulesTests
{
    private static DateOnly D(int y, int m, int d) => new(y, m, d);

    [Fact]
    public void Does_not_recur_without_a_recurrence()
    {
        DeadlineRules.NextDue(D(2027, 4, 15), 15, DeadlineRecurrence.None).ShouldBeNull();
    }

    [Fact]
    public void Steps_one_month_a_quarter_or_a_year_on()
    {
        DeadlineRules.NextDue(D(2027, 4, 15), 15, DeadlineRecurrence.Monthly).ShouldBe(D(2027, 5, 15));
        DeadlineRules.NextDue(D(2027, 4, 15), 15, DeadlineRecurrence.Quarterly).ShouldBe(D(2027, 7, 15));
        DeadlineRules.NextDue(D(2027, 4, 15), 15, DeadlineRecurrence.Yearly).ShouldBe(D(2028, 4, 15));
        // Across the year end.
        DeadlineRules.NextDue(D(2027, 12, 10), 10, DeadlineRecurrence.Monthly).ShouldBe(D(2028, 1, 10));
        DeadlineRules.NextDue(D(2027, 11, 30), 30, DeadlineRecurrence.Quarterly).ShouldBe(D(2028, 2, 29));
    }

    [Fact]
    public void Clamps_to_month_end_and_returns_to_the_anchor_day()
    {
        DeadlineRules.NextDue(D(2027, 1, 31), 31, DeadlineRecurrence.Monthly).ShouldBe(D(2027, 2, 28));
        DeadlineRules.NextDue(D(2028, 1, 31), 31, DeadlineRecurrence.Monthly).ShouldBe(D(2028, 2, 29));
        // Feb 28 came from Jan 31, so March is the 31st again, not the 28th.
        DeadlineRules.NextDue(D(2027, 2, 28), 31, DeadlineRecurrence.Monthly).ShouldBe(D(2027, 3, 31));
        DeadlineRules.NextDue(D(2027, 3, 31), 31, DeadlineRecurrence.Monthly).ShouldBe(D(2027, 4, 30));
        // A leap day, yearly.
        DeadlineRules.NextDue(D(2028, 2, 29), 29, DeadlineRecurrence.Yearly).ShouldBe(D(2029, 2, 28));
        DeadlineRules.NextDue(D(2031, 2, 28), 29, DeadlineRecurrence.Yearly).ShouldBe(D(2032, 2, 29));
    }

    [Fact]
    public void Days_left_count_down_through_zero()
    {
        var today = D(2027, 2, 27);
        DeadlineRules.DaysLeft(D(2027, 3, 1), today).ShouldBe(2);
        DeadlineRules.DaysLeft(today, today).ShouldBe(0);
        DeadlineRules.DaysLeft(D(2027, 2, 20), today).ShouldBe(-7);
    }

    [Fact]
    public void Closing_a_recurring_deadline_makes_the_next_occurrence()
    {
        var now = new DateTimeOffset(2027, 2, 1, 9, 0, 0, TimeSpan.Zero);
        var deadline = new Deadline { Id = Guid.NewGuid(), EntityId = Guid.NewGuid(), SourceModule = "Documents", SourceId = "abc" };
        deadline.Apply(new DeadlineDetails(" Sales tax ", DeadlineKind.Filing, D(2027, 1, 31), " Q4 ", DeadlineRecurrence.Monthly), now);

        var next = deadline.Close(DeadlineStatus.Done, D(2027, 2, 1), now)!;

        deadline.Status.ShouldBe(DeadlineStatus.Done);
        deadline.CompletedOn.ShouldBe(D(2027, 2, 1));
        next.Status.ShouldBe(DeadlineStatus.Open);
        next.DueDate.ShouldBe(D(2027, 2, 28));
        next.AnchorDay.ShouldBe(31);
        next.Title.ShouldBe("Sales tax");
        next.Notes.ShouldBe("Q4");
        next.EntityId.ShouldBe(deadline.EntityId);
        next.PreviousId.ShouldBe(deadline.Id);
        (next.SourceModule, next.SourceId).ShouldBe(("Documents", "abc"));

        Should.Throw<InvalidOperationException>(() => deadline.Close(DeadlineStatus.Skipped, D(2027, 2, 1), now));
    }

    [Fact]
    public void Editing_keeps_the_anchor_day_unless_the_date_or_recurrence_changes()
    {
        var now = DateTimeOffset.UnixEpoch;
        var deadline = new Deadline();
        deadline.Apply(new DeadlineDetails("Close books", DeadlineKind.Task, D(2027, 1, 31), null, DeadlineRecurrence.Monthly), now);
        var feb = deadline.Close(DeadlineStatus.Done, D(2027, 1, 31), now)!;

        feb.Apply(new DeadlineDetails("Close books", DeadlineKind.Task, D(2027, 2, 28), "New notes", DeadlineRecurrence.Monthly), now);
        feb.AnchorDay.ShouldBe(31);
        feb.Close(DeadlineStatus.Done, D(2027, 2, 28), now)!.DueDate.ShouldBe(D(2027, 3, 31));

        // Moving the date resets the anchor.
        var moved = new Deadline();
        moved.Apply(new DeadlineDetails("Close books", DeadlineKind.Task, D(2027, 1, 31), null, DeadlineRecurrence.Monthly), now);
        moved.Apply(new DeadlineDetails("Close books", DeadlineKind.Task, D(2027, 1, 20), null, DeadlineRecurrence.Monthly), now);
        moved.AnchorDay.ShouldBe(20);
    }

    [Fact]
    public void Closing_a_one_off_deadline_makes_nothing_more()
    {
        var deadline = new Deadline();
        deadline.Apply(new DeadlineDetails("Send W-9", DeadlineKind.ClientRequirement, D(2027, 3, 1), null, DeadlineRecurrence.None), DateTimeOffset.UnixEpoch);
        deadline.Close(DeadlineStatus.Skipped, D(2027, 3, 2), DateTimeOffset.UnixEpoch).ShouldBeNull();
        deadline.Status.ShouldBe(DeadlineStatus.Skipped);
    }

    [Fact]
    public void Validates_title_dates_and_notes()
    {
        DeadlineRules.Validate(new DeadlineDetails("Annual report", DeadlineKind.Filing, D(2027, 5, 1), null, DeadlineRecurrence.Yearly)).ShouldBeEmpty();

        var errors = DeadlineRules.Validate(new DeadlineDetails(" ", (DeadlineKind)42, D(1899, 12, 31), new string('x', 2001), (DeadlineRecurrence)9));
        errors.Keys.ShouldBe(["title", "kind", "recurrence", "dueDate", "notes"], ignoreOrder: true);

        DeadlineRules.Validate(new DeadlineDetails(new string('t', 121), DeadlineKind.Task, D(2200, 1, 1), null, DeadlineRecurrence.None))
            .Keys.ShouldBe(["title", "dueDate"], ignoreOrder: true);
    }
}
