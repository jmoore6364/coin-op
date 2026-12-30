using System.Net;
using System.Net.Http.Json;
using CoinOp.Deadlines;
using Microsoft.AspNetCore.Mvc;

namespace CoinOp.Api.IntegrationTests;

// Levels (#31): deadlines per entity, with recurrence.
[Collection(ApiCollection.Name)]
public sealed class DeadlinesTests(ApiFactory factory)
{
    private static readonly Guid Business = Guid.Parse("0b9f6a52-3c1d-4b8e-9a51-0c0f1e7d2a01");
    private static readonly Guid Personal = Guid.Parse("0b9f6a52-3c1d-4b8e-9a51-0c0f1e7d2a02");
    private CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly HttpClient _client = factory.CreateClient();

    private static DeadlineDetails Details(string title, DateOnly due, DeadlineRecurrence recurrence = DeadlineRecurrence.None,
        DeadlineKind kind = DeadlineKind.Filing, string? notes = null) => new(title, kind, due, notes, recurrence);

    private async Task<DeadlineResponse> Create(Guid entityId, DeadlineDetails details)
    {
        var response = await _client.PostAsJsonAsync($"/api/deadlines?entityId={entityId}", details, Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.Created);
        return (await response.Content.ReadFromJsonAsync<DeadlineResponse>(Ct))!;
    }

    private async Task<List<DeadlineResponse>> List(Guid entityId, string tag, DeadlineStatus? status = null) =>
        (await _client.GetFromJsonAsync<List<DeadlineResponse>>(
            $"/api/deadlines?entityId={entityId}" + (status is null ? "" : $"&status={status}"), Ct))!
        .Where(d => d.Title.Contains(tag)).ToList();

    private async Task<DeadlineClosedResponse> Close(DeadlineResponse d, string action)
    {
        var response = await _client.PostAsync($"/api/deadlines/{d.Id}/{action}?entityId={d.EntityId}", null, Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        return (await response.Content.ReadFromJsonAsync<DeadlineClosedResponse>(Ct))!;
    }

    [Fact]
    public async Task Adds_deadlines_and_lists_the_open_ones_of_that_entity_by_due_date_with_days_left()
    {
        using var _ = factory.Clock.Pin(new DateTimeOffset(2027, 3, 1, 12, 0, 0, TimeSpan.Zero));
        var today = factory.Clock.Today;
        var tag = Guid.NewGuid().ToString("N")[..8];
        var later = await Create(Business, Details($"Annual report {tag}", today.AddDays(40), DeadlineRecurrence.Yearly, notes: "  State filing  "));
        var sooner = await Create(Business, Details($"Send COI {tag}", today.AddDays(3), kind: DeadlineKind.ClientRequirement));
        var overdue = await Create(Business, Details($"Renew domain {tag}", today.AddDays(-2), kind: DeadlineKind.Renewal));
        var personal = await Create(Personal, Details($"Car tags {tag}", today.AddDays(1), kind: DeadlineKind.Task));

        later.Notes.ShouldBe("State filing");
        later.Status.ShouldBe(DeadlineStatus.Open);
        later.Recurrence.ShouldBe(DeadlineRecurrence.Yearly);
        later.CompletedOn.ShouldBeNull();
        later.SourceModule.ShouldBeNull();

        var list = await List(Business, tag);
        list.Select(d => d.Id).ShouldBe([overdue.Id, sooner.Id, later.Id]);
        list.Select(d => d.DaysLeft).ShouldBe([-2, 3, 40]);
        list.ShouldNotContain(d => d.Id == personal.Id);
        (await List(Personal, tag)).Select(d => d.Id).ShouldBe([personal.Id]);

        var fetched = await _client.GetFromJsonAsync<DeadlineResponse>($"/api/deadlines/{sooner.Id}?entityId={Business}", Ct);
        fetched!.Kind.ShouldBe(DeadlineKind.ClientRequirement);
    }

    [Fact]
    public async Task Completing_a_recurring_deadline_marks_it_done_and_adds_the_next_occurrence_at_month_end()
    {
        using var _ = factory.Clock.Pin(new DateTimeOffset(2027, 1, 30, 12, 0, 0, TimeSpan.Zero));
        var tag = Guid.NewGuid().ToString("N")[..8];
        var created = await Create(Business, Details($"Bookkeeping {tag}", new DateOnly(2027, 1, 31), DeadlineRecurrence.Monthly));

        var closed = await Close(created, "complete");

        closed.Deadline.Status.ShouldBe(DeadlineStatus.Done);
        closed.Deadline.CompletedOn.ShouldBe(factory.Clock.Today);
        closed.Deadline.DaysLeft.ShouldBeNull();
        closed.Next.ShouldNotBeNull();
        closed.Next.DueDate.ShouldBe(new DateOnly(2027, 2, 28));
        closed.Next.Status.ShouldBe(DeadlineStatus.Open);
        closed.Next.PreviousId.ShouldBe(created.Id);

        (await List(Business, tag)).Select(d => d.Id).ShouldBe([closed.Next.Id]);
        (await List(Business, tag, DeadlineStatus.Done)).Select(d => d.Id).ShouldBe([created.Id]);

        // The one after goes back to the 31st.
        var third = await Close(closed.Next, "complete");
        third.Next!.DueDate.ShouldBe(new DateOnly(2027, 3, 31));

        // Done twice is a conflict, and makes nothing more.
        (await _client.PostAsync($"/api/deadlines/{created.Id}/complete?entityId={Business}", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await List(Business, tag)).Count.ShouldBe(1);
    }

    [Fact]
    public async Task Editing_a_clamped_occurrence_without_moving_it_keeps_it_at_month_end()
    {
        using var _ = factory.Clock.Pin(new DateTimeOffset(2027, 1, 30, 12, 0, 0, TimeSpan.Zero));
        var tag = Guid.NewGuid().ToString("N")[..8];
        var created = await Create(Business, Details($"Month end close {tag}", new DateOnly(2027, 1, 31), DeadlineRecurrence.Monthly));
        var feb = (await Close(created, "complete")).Next!;
        feb.DueDate.ShouldBe(new DateOnly(2027, 2, 28));

        var response = await _client.PutAsJsonAsync($"/api/deadlines/{feb.Id}?entityId={Business}",
            Details(feb.Title, feb.DueDate, DeadlineRecurrence.Monthly, notes: "New notes"), Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        var edited = (await response.Content.ReadFromJsonAsync<DeadlineResponse>(Ct))!;

        (await Close(edited, "complete")).Next!.DueDate.ShouldBe(new DateOnly(2027, 3, 31));
    }

    [Fact]
    public async Task Skipping_closes_it_and_a_quarterly_one_still_comes_back()
    {
        var tag = Guid.NewGuid().ToString("N")[..8];
        var oneOff = await Create(Personal, Details($"Renew passport {tag}", new DateOnly(2027, 6, 1), kind: DeadlineKind.Renewal));
        var quarterly = await Create(Personal, Details($"Estimated tax {tag}", new DateOnly(2027, 4, 15), DeadlineRecurrence.Quarterly));

        var skipped = await Close(oneOff, "skip");
        skipped.Deadline.Status.ShouldBe(DeadlineStatus.Skipped);
        skipped.Next.ShouldBeNull();

        var skippedQuarter = await Close(quarterly, "skip");
        skippedQuarter.Next!.DueDate.ShouldBe(new DateOnly(2027, 7, 15));

        (await List(Personal, tag)).Select(d => d.Id).ShouldBe([skippedQuarter.Next.Id]);
        (await List(Personal, tag, DeadlineStatus.Skipped)).Select(d => d.Id).ShouldBe([quarterly.Id, oneOff.Id], ignoreOrder: true);
        (await _client.PostAsync($"/api/deadlines/{oneOff.Id}/complete?entityId={Personal}", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task Edits_an_open_deadline_but_not_a_closed_one()
    {
        var tag = Guid.NewGuid().ToString("N")[..8];
        var created = await Create(Business, Details($"Payroll filing {tag}", new DateOnly(2027, 4, 30), notes: "old"));

        var response = await _client.PutAsJsonAsync($"/api/deadlines/{created.Id}?entityId={Business}",
            Details($"  Payroll report {tag} ", new DateOnly(2027, 5, 31), DeadlineRecurrence.Quarterly, DeadlineKind.Task, " "), Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        var updated = (await response.Content.ReadFromJsonAsync<DeadlineResponse>(Ct))!;
        updated.Title.ShouldBe($"Payroll report {tag}");
        updated.DueDate.ShouldBe(new DateOnly(2027, 5, 31));
        updated.Recurrence.ShouldBe(DeadlineRecurrence.Quarterly);
        updated.Kind.ShouldBe(DeadlineKind.Task);
        updated.Notes.ShouldBeNull();
        updated.EntityId.ShouldBe(Business);

        var closed = await Close(updated, "complete");
        closed.Next!.DueDate.ShouldBe(new DateOnly(2027, 8, 31));
        (await _client.PutAsJsonAsync($"/api/deadlines/{created.Id}?entityId={Business}", Details("X", new DateOnly(2027, 1, 1)), Ct))
            .StatusCode.ShouldBe(HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task Deletes_a_deadline()
    {
        var tag = Guid.NewGuid().ToString("N")[..8];
        var created = await Create(Business, Details($"Old task {tag}", new DateOnly(2027, 2, 1), kind: DeadlineKind.Task));

        (await _client.DeleteAsync($"/api/deadlines/{created.Id}?entityId={Business}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        (await List(Business, tag)).ShouldBeEmpty();
        (await _client.GetAsync($"/api/deadlines/{created.Id}?entityId={Business}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await _client.DeleteAsync($"/api/deadlines/{created.Id}?entityId={Business}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Rejects_bad_input()
    {
        var response = await _client.PostAsJsonAsync($"/api/deadlines?entityId={Business}",
            new DeadlineDetails(" ", DeadlineKind.Filing, new DateOnly(1800, 1, 1), new string('x', 2001), DeadlineRecurrence.None), Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        var problem = await response.Content.ReadFromJsonAsync<ValidationProblemDetails>(Ct);
        problem!.Errors.Keys.ShouldBe(["title", "dueDate", "notes"], ignoreOrder: true);

        var created = await Create(Business, Details("Valid", new DateOnly(2027, 2, 1)));
        (await _client.PutAsJsonAsync($"/api/deadlines/{created.Id}?entityId={Business}", Details("", new DateOnly(2027, 2, 1)), Ct))
            .StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await _client.DeleteAsync($"/api/deadlines/{created.Id}?entityId={Business}", Ct)).EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task Refuses_a_player_that_is_not_on_the_account()
    {
        var stranger = Guid.NewGuid();
        var created = await Create(Business, Details("Mine", new DateOnly(2027, 2, 1)));
        var details = Details("Nope", new DateOnly(2027, 2, 1));

        (await _client.GetAsync($"/api/deadlines?entityId={stranger}", Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await _client.PostAsJsonAsync($"/api/deadlines?entityId={stranger}", details, Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await _client.GetAsync($"/api/deadlines/{created.Id}?entityId={stranger}", Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await _client.PutAsJsonAsync($"/api/deadlines/{created.Id}?entityId={stranger}", details, Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await _client.PostAsync($"/api/deadlines/{created.Id}/complete?entityId={stranger}", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await _client.PostAsync($"/api/deadlines/{created.Id}/skip?entityId={stranger}", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await _client.DeleteAsync($"/api/deadlines/{created.Id}?entityId={stranger}", Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);

        // Still open and untouched.
        (await _client.GetFromJsonAsync<DeadlineResponse>($"/api/deadlines/{created.Id}?entityId={Business}", Ct))!.Status.ShouldBe(DeadlineStatus.Open);
        (await _client.DeleteAsync($"/api/deadlines/{created.Id}?entityId={Business}", Ct)).EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task Unknown_deadline_or_one_of_another_player_is_not_found()
    {
        var created = await Create(Business, Details("Business only", new DateOnly(2027, 2, 1)));
        var details = Details("X", new DateOnly(2027, 2, 1));

        foreach (var (id, entity) in new[] { (Guid.NewGuid(), Business), (created.Id, Personal) })
        {
            (await _client.GetAsync($"/api/deadlines/{id}?entityId={entity}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
            (await _client.PutAsJsonAsync($"/api/deadlines/{id}?entityId={entity}", details, Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
            (await _client.PostAsync($"/api/deadlines/{id}/complete?entityId={entity}", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
            (await _client.PostAsync($"/api/deadlines/{id}/skip?entityId={entity}", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
            (await _client.DeleteAsync($"/api/deadlines/{id}?entityId={entity}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        }

        (await _client.GetFromJsonAsync<DeadlineResponse>($"/api/deadlines/{created.Id}?entityId={Business}", Ct))!.Status.ShouldBe(DeadlineStatus.Open);
        (await _client.DeleteAsync($"/api/deadlines/{created.Id}?entityId={Business}", Ct)).EnsureSuccessStatusCode();
    }
}
