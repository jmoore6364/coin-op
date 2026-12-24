using System.Net;
using System.Net.Http.Json;
using CoinOp.Subscriptions;
using Microsoft.AspNetCore.Mvc;

namespace CoinOp.Api.IntegrationTests;

[Collection(ApiCollection.Name)]
public sealed class SubscriptionsTests(ApiFactory factory)
{
    private static readonly Guid Business = Guid.Parse("0b9f6a52-3c1d-4b8e-9a51-0c0f1e7d2a01");
    private static readonly Guid Personal = Guid.Parse("0b9f6a52-3c1d-4b8e-9a51-0c0f1e7d2a02");
    private CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly HttpClient _client = factory.CreateClient();

    private static SubscriptionDetails Details(string vendor, long priceCents = 1_500, BillingCycle cycle = BillingCycle.Monthly) =>
        new(vendor, "Pro", priceCents, cycle, new DateOnly(2027, 1, 15), new DateOnly(2026, 12, 1));

    private async Task<SubscriptionResponse> Create(Guid entityId, SubscriptionDetails details)
    {
        var response = await _client.PostAsJsonAsync("/api/subscriptions", new CreateSubscriptionRequest(entityId, details), Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.Created);
        return (await response.Content.ReadFromJsonAsync<SubscriptionResponse>(Ct))!;
    }

    private Task<List<SubscriptionResponse>?> List(Guid entityId, bool includeCancelled = false) =>
        _client.GetFromJsonAsync<List<SubscriptionResponse>>(
            $"/api/subscriptions?entityId={entityId}&includeCancelled={includeCancelled}", Ct);

    [Fact]
    public async Task Adds_a_subscription_and_lists_it_for_its_entity_only()
    {
        var vendor = $"Vendor {Guid.NewGuid():N}";
        var created = await Create(Personal, Details(vendor, 11_988, BillingCycle.Yearly));

        created.EntityId.ShouldBe(Personal);
        created.Status.ShouldBe(SubscriptionStatus.Active);
        created.MonthlyCostCents.ShouldBe(999); // $119.88 a year

        (await List(Personal))!.ShouldContain(s => s.Id == created.Id && s.Vendor == vendor);
        (await List(Business))!.ShouldNotContain(s => s.Id == created.Id);

        var fetched = await _client.GetFromJsonAsync<SubscriptionResponse>($"/api/subscriptions/{created.Id}", Ct);
        fetched!.Plan.ShouldBe("Pro");
        fetched.NextBillDate.ShouldBe(new DateOnly(2027, 1, 15));
    }

    [Fact]
    public async Task Without_an_entity_lists_every_entity_on_the_account_by_next_bill()
    {
        var tag = Guid.NewGuid().ToString("N");
        var later = await Create(Business, Details($"Later {tag}") with { NextBillDate = new DateOnly(2027, 2, 1) });
        var sooner = await Create(Personal, Details($"Sooner {tag}") with { NextBillDate = new DateOnly(2027, 1, 2) });
        var cancelled = await Create(Personal, Details($"Gone {tag}"));
        (await _client.PostAsync($"/api/subscriptions/{cancelled.Id}/cancel", null, Ct)).EnsureSuccessStatusCode();

        var all = (await _client.GetFromJsonAsync<List<SubscriptionResponse>>("/api/subscriptions", Ct))!
            .Where(s => s.Vendor.EndsWith(tag)).ToList();

        all.Select(s => s.Id).ShouldBe([sooner.Id, later.Id]);
        all.Select(s => s.EntityId).ShouldBe([Personal, Business]);

        var withCancelled = await _client.GetFromJsonAsync<List<SubscriptionResponse>>("/api/subscriptions?includeCancelled=true", Ct);
        withCancelled!.ShouldContain(s => s.Id == cancelled.Id);
    }

    [Fact]
    public async Task Edits_a_subscription()
    {
        var created = await Create(Business, Details("Hosting"));

        var changed = Details("  Hosting Plus  ", 2_400, BillingCycle.Quarterly) with { Plan = " ", LastUsedOn = null };
        var response = await _client.PutAsJsonAsync($"/api/subscriptions/{created.Id}", changed, Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        var updated = (await response.Content.ReadFromJsonAsync<SubscriptionResponse>(Ct))!;
        updated.Vendor.ShouldBe("Hosting Plus");
        updated.Plan.ShouldBeNull();
        updated.PriceCents.ShouldBe(2_400);
        updated.MonthlyCostCents.ShouldBe(800);
        updated.LastUsedOn.ShouldBeNull();
        updated.EntityId.ShouldBe(Business);
    }

    [Fact]
    public async Task Cancelling_hides_it_from_the_active_list_but_keeps_it()
    {
        var created = await Create(Business, Details("Old tool"));

        var first = await _client.PostAsync($"/api/subscriptions/{created.Id}/cancel", null, Ct);
        var cancelled = (await first.Content.ReadFromJsonAsync<SubscriptionResponse>(Ct))!;
        var again = (await (await _client.PostAsync($"/api/subscriptions/{created.Id}/cancel", null, Ct))
            .Content.ReadFromJsonAsync<SubscriptionResponse>(Ct))!;

        cancelled.Status.ShouldBe(SubscriptionStatus.Cancelled);
        again.CancelledAt.ShouldBe(cancelled.CancelledAt);
        (await List(Business))!.ShouldNotContain(s => s.Id == created.Id);
        (await List(Business, includeCancelled: true))!.ShouldContain(s => s.Id == created.Id);
    }

    [Fact]
    public async Task Rejects_a_blank_vendor_and_a_negative_price()
    {
        var response = await _client.PostAsJsonAsync("/api/subscriptions",
            new CreateSubscriptionRequest(Business, Details(" ", -1)), Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        var problem = await response.Content.ReadFromJsonAsync<ValidationProblemDetails>(Ct);
        problem!.Errors.Keys.ShouldBe(["vendor", "priceCents"], ignoreOrder: true);
    }

    [Fact]
    public async Task Refuses_an_entity_that_is_not_on_the_account()
    {
        var response = await _client.PostAsJsonAsync("/api/subscriptions",
            new CreateSubscriptionRequest(Guid.NewGuid(), Details("Nope")), Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.Forbidden);

        (await _client.GetAsync($"/api/subscriptions?entityId={Guid.NewGuid()}", Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Unknown_subscription_is_not_found()
    {
        var id = Guid.NewGuid();
        (await _client.GetAsync($"/api/subscriptions/{id}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await _client.PutAsJsonAsync($"/api/subscriptions/{id}", Details("X"), Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await _client.PostAsync($"/api/subscriptions/{id}/cancel", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }
}
