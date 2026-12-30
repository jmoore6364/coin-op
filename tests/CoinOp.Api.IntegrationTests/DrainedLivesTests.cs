using System.Net;
using System.Net.Http.Json;
using CoinOp.Contracts.Subscriptions;
using CoinOp.Subscriptions;
using Microsoft.Extensions.DependencyInjection;
using Wolverine;
using Wolverine.Tracking;

namespace CoinOp.Api.IntegrationTests;

/// <summary>#8: an unused subscription drains a life; RenewalDue and SubscriptionCancelled are published.</summary>
[Collection(ApiCollection.Name)]
public sealed class DrainedLivesTests(ApiFactory factory) : IDisposable
{
    private static readonly Guid Personal = Guid.Parse("0b9f6a52-3c1d-4b8e-9a51-0c0f1e7d2a02");
    // The app's clock stands still for each test (at the real time), so a run that crosses midnight can't move "today"
    // between the test and the server. It used to be read once per run, from the machine's clock.
    private readonly IDisposable _pinned = factory.Clock.Pin(TimeProvider.System.GetUtcNow());
    private DateOnly Today => factory.Clock.Today;
    private CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly HttpClient _client = factory.CreateClient();

    public void Dispose() => _pinned.Dispose();

    private async Task<SubscriptionResponse> Create(DateOnly? lastUsedOn, DateOnly? nextBill = null)
    {
        var details = new SubscriptionDetails(
            $"Vendor {Guid.NewGuid():N}", null, 1_000, BillingCycle.Monthly, nextBill ?? Today.AddDays(40), lastUsedOn);
        var response = await _client.PostAsJsonAsync("/api/subscriptions", new CreateSubscriptionRequest(Personal, details), Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.Created);
        return (await response.Content.ReadFromJsonAsync<SubscriptionResponse>(Ct))!;
    }

    private async Task<SubscriptionResponse> Post(string path)
    {
        var response = await _client.PostAsync(path, null, Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        return (await response.Content.ReadFromJsonAsync<SubscriptionResponse>(Ct))!;
    }

    private Task<ITrackedSession> Track(Func<Task> action) =>
        factory.Host.TrackActivity().Timeout(TimeSpan.FromSeconds(30)).ExecuteAndWaitAsync((IMessageContext _) => action());

    private async Task RunSweep()
    {
        await using var scope = factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<RenewalSweep>().RunAsync(Ct);
    }

    [Fact]
    public async Task Unused_for_60_days_drains_a_life()
    {
        var drained = await Create(lastUsedOn: Today.AddDays(-SubscriptionRules.DrainedAfterDays));
        var fine = await Create(lastUsedOn: Today.AddDays(-59));
        var neverUsed = await Create(lastUsedOn: null);

        drained.Drained.ShouldBeTrue();
        fine.Drained.ShouldBeFalse();
        fine.DrainsOn.ShouldBe(Today.AddDays(1));
        // With no last-used day, the clock starts the day it was added.
        neverUsed.Drained.ShouldBeFalse();
        neverUsed.DrainsOn.ShouldBe(DateOnly.FromDateTime(factory.Clock.GetUtcNow().UtcDateTime).AddDays(SubscriptionRules.DrainedAfterDays));
    }

    [Fact]
    public async Task Keeping_a_drained_life_restarts_the_clock()
    {
        var drained = await Create(lastUsedOn: Today.AddDays(-90));

        var kept = await Post($"/api/subscriptions/{drained.Id}/keep");

        kept.Drained.ShouldBeFalse();
        kept.ReviewedOn.ShouldBe(Today);
        kept.DrainsOn.ShouldBe(Today.AddDays(SubscriptionRules.DrainedAfterDays));
        kept.LastUsedOn.ShouldBe(Today.AddDays(-90));
    }

    [Fact]
    public async Task A_cancelled_subscription_cannot_be_kept()
    {
        var created = await Create(lastUsedOn: Today.AddDays(-90));
        await Post($"/api/subscriptions/{created.Id}/cancel");

        var response = await _client.PostAsync($"/api/subscriptions/{created.Id}/keep", null, Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task Cancelling_publishes_SubscriptionCancelled_once()
    {
        var created = await Create(lastUsedOn: Today.AddDays(-90));

        SubscriptionResponse cancelled = null!;
        var first = await Track(async () => cancelled = await Post($"/api/subscriptions/{created.Id}/cancel"));
        var second = await Track(() => Post($"/api/subscriptions/{created.Id}/cancel"));

        cancelled.Drained.ShouldBeFalse();
        cancelled.DrainsOn.ShouldBeNull();
        var published = first.FindEnvelopesWithMessageType<SubscriptionCancelled>()
            .Select(e => (SubscriptionCancelled)e.Message!)
            .Where(m => m.SubscriptionId == created.Id)
            .ShouldHaveSingleItem();
        published.TenantId.ShouldBe("local");
        published.EntityId.ShouldBe(Personal);
        published.Vendor.ShouldBe(created.Vendor);
        published.MonthlyCostCents.ShouldBe(1_000);
        published.CancelledAt.ShouldBe(cancelled.CancelledAt!.Value);

        second.FindEnvelopesWithMessageType<SubscriptionCancelled>()
            .ShouldNotContain(e => ((SubscriptionCancelled)e.Message!).SubscriptionId == created.Id);
    }

    [Fact]
    public async Task Renewal_check_publishes_RenewalDue_once_per_bill()
    {
        var drainedSoon = await Create(lastUsedOn: Today.AddDays(-75), nextBill: Today.AddDays(3));
        var usedSoon = await Create(lastUsedOn: Today, nextBill: Today.AddDays(SubscriptionRules.RenewalNoticeDays));
        var later = await Create(lastUsedOn: Today, nextBill: Today.AddDays(30));
        var cancelled = await Create(lastUsedOn: Today, nextBill: Today.AddDays(2));
        await Post($"/api/subscriptions/{cancelled.Id}/cancel");

        var first = await Track(RunSweep);
        var second = await Track(RunSweep);

        var notices = first.Sent.MessagesOf<RenewalDue>()
            .ToDictionary(m => m.SubscriptionId);
        notices[drainedSoon.Id].Drained.ShouldBeTrue();
        notices[drainedSoon.Id].BillsOn.ShouldBe(Today.AddDays(3));
        notices[drainedSoon.Id].TenantId.ShouldBe("local");
        notices[usedSoon.Id].Drained.ShouldBeFalse();
        notices.ShouldNotContainKey(later.Id);
        notices.ShouldNotContainKey(cancelled.Id);

        var ours = new[] { drainedSoon.Id, usedSoon.Id };
        second.FindEnvelopesWithMessageType<RenewalDue>()
            .ShouldNotContain(e => ours.Contains(((RenewalDue)e.Message!).SubscriptionId));
    }
}
