using System.Net;
using System.Net.Http.Json;
using CoinOp.Contracts.Deadlines;
using CoinOp.Deadlines;
using Microsoft.Extensions.DependencyInjection;
using Wolverine;
using Wolverine.Tracking;

namespace CoinOp.Api.IntegrationTests;

// Levels (#32): reminders, the on-time streak and the Boss level. The streak and the Boss look at all of an entity's
// deadlines and the tests share one database, so each test pins the clock to its own far-off year and removes its deadlines.
[Collection(ApiCollection.Name)]
public sealed class DeadlineLevelsTests(ApiFactory factory)
{
    private static readonly Guid Business = Guid.Parse("0b9f6a52-3c1d-4b8e-9a51-0c0f1e7d2a01");
    private static readonly Guid Personal = Guid.Parse("0b9f6a52-3c1d-4b8e-9a51-0c0f1e7d2a02");
    private CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly HttpClient _client = factory.CreateClient();

    /// <summary>Stops the app's clock on <paramref name="day"/> at <paramref name="hour"/>, local time.</summary>
    private IDisposable PinTo(DateOnly day, int hour = 12, int minute = 0)
    {
        var at = day.ToDateTime(new TimeOnly(hour, minute));
        return factory.Clock.Pin(new DateTimeOffset(at, TimeZoneInfo.Local.GetUtcOffset(at)));
    }

    private async Task<DeadlineResponse> Create(Guid entityId, string title, DateOnly due, DeadlineKind kind = DeadlineKind.Filing,
        DeadlineRecurrence recurrence = DeadlineRecurrence.None)
    {
        var response = await _client.PostAsJsonAsync($"/api/deadlines?entityId={entityId}", new DeadlineDetails(title, kind, due, null, recurrence), Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.Created);
        return (await response.Content.ReadFromJsonAsync<DeadlineResponse>(Ct))!;
    }

    private async Task<DeadlineClosedResponse> Complete(DeadlineResponse d)
    {
        var response = await _client.PostAsync($"/api/deadlines/{d.Id}/complete?entityId={d.EntityId}", null, Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        return (await response.Content.ReadFromJsonAsync<DeadlineClosedResponse>(Ct))!;
    }

    private async Task<DeadlineResponse> Get(DeadlineResponse d) =>
        (await _client.GetFromJsonAsync<DeadlineResponse>($"/api/deadlines/{d.Id}?entityId={d.EntityId}", Ct))!;

    private async Task<LevelsSummaryResponse> Summary(Guid entityId) =>
        (await _client.GetFromJsonAsync<LevelsSummaryResponse>($"/api/deadlines/summary?entityId={entityId}", Ct))!;

    private async Task<DeadlineResponse> MarkBoss(DeadlineResponse d)
    {
        var response = await _client.PostAsync($"/api/deadlines/{d.Id}/boss?entityId={d.EntityId}", null, Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        return (await response.Content.ReadFromJsonAsync<DeadlineResponse>(Ct))!;
    }

    private async Task Delete(params DeadlineResponse[] deadlines)
    {
        foreach (var d in deadlines)
            (await _client.DeleteAsync($"/api/deadlines/{d.Id}?entityId={d.EntityId}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
    }

    private Task<ITrackedSession> Track(Func<Task> action) =>
        factory.Host.TrackActivity().Timeout(TimeSpan.FromSeconds(30)).ExecuteAndWaitAsync((IMessageContext _) => action());

    private async Task RunSweep()
    {
        await using var scope = factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<ReminderSweep>().RunAsync(Ct);
    }

    private static Dictionary<Guid, DeadlineReminder> Reminders(ITrackedSession tracked, params Guid[] ours) =>
        tracked.FindEnvelopesWithMessageType<DeadlineReminder>()
            .Select(e => (DeadlineReminder)e.Message!)
            .Where(m => ours.Contains(m.DeadlineId))
            .ToDictionary(m => m.DeadlineId);

    [Fact]
    public async Task Deadlines_say_which_reminder_window_they_are_in()
    {
        var today = new DateOnly(2181, 3, 1);
        using var _ = PinTo(today);
        var far = await Create(Business, "Sample far", today.AddDays(15));
        var first = await Create(Business, "Sample 14 days", today.AddDays(14));
        var four = await Create(Business, "Sample 4 days", today.AddDays(4));
        var last = await Create(Business, "Sample 3 days", today.AddDays(3));
        var dueToday = await Create(Business, "Sample due today", today);
        var overdue = await Create(Business, "Sample overdue", today.AddDays(-1));

        far.Reminder.ShouldBeNull();
        first.Reminder.ShouldBe(14);
        four.Reminder.ShouldBe(14);
        last.Reminder.ShouldBe(3);
        dueToday.Reminder.ShouldBe(3);
        overdue.Reminder.ShouldBeNull();
        (await Complete(last)).Deadline.Reminder.ShouldBeNull();

        await Delete(far, first, four, last, dueToday, overdue);
    }

    [Fact]
    public async Task The_sweep_reminds_once_at_14_days_and_once_at_3_days_and_again_after_a_new_due_date()
    {
        var today = new DateOnly(2182, 5, 1);
        var clock = PinTo(today);
        var soon = await Create(Business, "Sample annual report", today.AddDays(14));
        var personal = await Create(Personal, "Sample car tags", today.AddDays(2), DeadlineKind.Renewal);
        var later = await Create(Business, "Sample later", today.AddDays(15));
        var done = await Create(Business, "Sample done already", today.AddDays(5));
        await Complete(done);
        var ours = new[] { soon.Id, personal.Id, later.Id, done.Id };

        var first = Reminders(await Track(RunSweep), ours);
        first.Keys.ShouldBe([soon.Id, personal.Id], ignoreOrder: true);
        first[soon.Id].Window.ShouldBe(14);
        first[soon.Id].DaysLeft.ShouldBe(14);
        first[soon.Id].EntityId.ShouldBe(Business);
        first[soon.Id].Kind.ShouldBe("Filing");
        first[soon.Id].DueOn.ShouldBe(today.AddDays(14));
        first[personal.Id].Window.ShouldBe(3);
        first[personal.Id].EntityId.ShouldBe(Personal);

        // Once per window: the same day, or a few days on, says nothing new.
        Reminders(await Track(RunSweep), ours).ShouldBeEmpty();
        clock.Dispose();
        clock = PinTo(today.AddDays(5));
        Reminders(await Track(RunSweep), ours).Keys.ShouldBe([later.Id]);

        // Three days out: the second reminder.
        clock.Dispose();
        clock = PinTo(today.AddDays(11));
        var second = Reminders(await Track(RunSweep), ours);
        second.Keys.ShouldBe([soon.Id]);
        second[soon.Id].Window.ShouldBe(3);
        second[soon.Id].DaysLeft.ShouldBe(3);
        Reminders(await Track(RunSweep), ours).ShouldBeEmpty();

        // Moved to a new date: it starts over.
        var response = await _client.PutAsJsonAsync($"/api/deadlines/{soon.Id}?entityId={Business}",
            new DeadlineDetails(soon.Title, soon.Kind, today.AddDays(20), null, soon.Recurrence), Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        var moved = Reminders(await Track(RunSweep), ours);
        moved.Keys.ShouldBe([soon.Id]);
        moved[soon.Id].Window.ShouldBe(14);
        moved[soon.Id].DaysLeft.ShouldBe(9);
        clock.Dispose();

        await Delete(soon, personal, later, done);
    }

    [Fact]
    public async Task The_streak_counts_on_time_completions_and_resets_on_a_late_one_or_a_miss()
    {
        // The latest year of these tests, so nothing another test left behind is more recent.
        var today = new DateOnly(2197, 3, 1);
        var clock = PinTo(today, 9);
        var missed = await Create(Business, "Sample missed", today.AddDays(-10), DeadlineKind.Task);
        (await Summary(Business)).Streak.ShouldBe(0);

        var a = await Create(Business, "Sample on time A", today.AddDays(5));
        var b = await Create(Business, "Sample on due day B", today);
        var late = await Create(Business, "Sample late", today.AddDays(-3));
        var c = await Create(Business, "Sample on time C", today.AddDays(30), recurrence: DeadlineRecurrence.Monthly);

        await Complete(a);
        (await Summary(Business)).Streak.ShouldBe(1);
        clock.Dispose();
        clock = PinTo(today, 10);
        await Complete(b);
        (await Summary(Business)).Streak.ShouldBe(2);

        // Done late: back to zero, and on time again counts from there.
        clock.Dispose();
        clock = PinTo(today, 11);
        await Complete(late);
        (await Summary(Business)).Streak.ShouldBe(0);
        clock.Dispose();
        clock = PinTo(today, 12);
        var next = (await Complete(c)).Next!;
        (await Summary(Business)).Streak.ShouldBe(1);

        // The next occurrence passes while open: the streak is gone.
        clock.Dispose();
        clock = PinTo(next.DueDate.AddDays(1));
        (await Summary(Business)).Streak.ShouldBe(0);
        clock.Dispose();

        await Delete(missed, a, b, late, c, next);
    }

    [Fact]
    public async Task The_boss_defaults_to_the_next_open_filing_and_marking_another_moves_it()
    {
        var today = new DateOnly(2185, 2, 1);
        using var _ = PinTo(today);
        var task = await Create(Business, "Sample task", today.AddDays(10), DeadlineKind.Task);
        var renewal = await Create(Business, "Sample renewal", today.AddDays(20), DeadlineKind.Renewal);
        var soonFiling = await Create(Business, "Sample sales tax", today.AddDays(40));
        var bigFiling = await Create(Business, "Sample annual report", today.AddDays(70));
        var nextYear = await Create(Business, "Sample next year", new DateOnly(2186, 3, 1), DeadlineKind.Task);

        var summary = await Summary(Business);
        summary.Boss.ShouldNotBeNull();
        summary.Boss.Deadline.Id.ShouldBe(soonFiling.Id);
        summary.Boss.Marked.ShouldBeFalse();
        summary.Boss.Year.ShouldBe(2185);
        summary.Boss.Deadline.DaysLeft.ShouldBe(40);

        var marked = await MarkBoss(bigFiling);
        marked.IsBoss.ShouldBeTrue();
        summary = await Summary(Business);
        summary.Boss!.Deadline.Id.ShouldBe(bigFiling.Id);
        summary.Boss.Marked.ShouldBeTrue();

        // One per year: marking the renewal moves it; next year's mark is a separate one.
        await MarkBoss(renewal);
        await MarkBoss(nextYear);
        (await Get(bigFiling)).IsBoss.ShouldBeFalse();
        (await Get(renewal)).IsBoss.ShouldBeTrue();
        (await Get(nextYear)).IsBoss.ShouldBeTrue();
        (await Summary(Business)).Boss!.Deadline.Id.ShouldBe(renewal.Id);
        // Another player's Boss is its own.
        (await Summary(Personal)).Boss?.Deadline.EntityId.ShouldBe(Personal);

        // Beaten: it stays the Boss of the year, now done.
        await Complete(renewal);
        summary = await Summary(Business);
        summary.Boss!.Deadline.Id.ShouldBe(renewal.Id);
        summary.Boss.Deadline.Status.ShouldBe(DeadlineStatus.Done);
        (await _client.PostAsync($"/api/deadlines/{renewal.Id}/boss?entityId={Business}", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.Conflict);

        // Unmarked: back to the next open filing.
        var unmarked = await _client.DeleteAsync($"/api/deadlines/{renewal.Id}/boss?entityId={Business}", Ct);
        unmarked.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await unmarked.Content.ReadFromJsonAsync<DeadlineResponse>(Ct))!.IsBoss.ShouldBeFalse();
        summary = await Summary(Business);
        summary.Boss!.Deadline.Id.ShouldBe(soonFiling.Id);
        summary.Boss.Marked.ShouldBeFalse();

        await Delete(task, renewal, soonFiling, bigFiling, nextYear);
    }

    [Fact]
    public async Task A_recurring_boss_does_not_pass_the_mark_to_its_next_occurrence()
    {
        var today = new DateOnly(2187, 4, 1);
        using var _ = PinTo(today);
        var yearly = await Create(Business, "Sample yearly filing", today.AddDays(5), recurrence: DeadlineRecurrence.Yearly);
        await MarkBoss(yearly);
        var next = (await Complete(yearly)).Next!;
        next.IsBoss.ShouldBeFalse();
        await Delete(yearly, next);
    }

    [Fact]
    public async Task Refuses_a_player_that_is_not_on_the_account()
    {
        var stranger = Guid.NewGuid();
        var created = await Create(Business, "Sample mine", new DateOnly(2188, 2, 1));

        (await _client.GetAsync($"/api/deadlines/summary?entityId={stranger}", Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await _client.PostAsync($"/api/deadlines/{created.Id}/boss?entityId={stranger}", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await _client.DeleteAsync($"/api/deadlines/{created.Id}/boss?entityId={stranger}", Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);

        (await Get(created)).IsBoss.ShouldBeFalse();
        await Delete(created);
    }

    [Fact]
    public async Task Unknown_deadline_or_one_of_another_player_is_not_found()
    {
        var created = await Create(Business, "Sample business only", new DateOnly(2188, 2, 1));

        foreach (var (id, entity) in new[] { (Guid.NewGuid(), Business), (created.Id, Personal) })
        {
            (await _client.PostAsync($"/api/deadlines/{id}/boss?entityId={entity}", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
            (await _client.DeleteAsync($"/api/deadlines/{id}/boss?entityId={entity}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        }

        (await Get(created)).IsBoss.ShouldBeFalse();
        await Delete(created);
    }
}
