using System.Text.Json.Serialization;
using CoinOp.SharedKernel.Tenancy;
using Marten;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;

namespace CoinOp.Subscriptions;

// Lives: every recurring charge, per entity. Plain Marten documents in the "subscriptions" schema.
public sealed partial class SubscriptionsModule
{
    static partial void ConfigureStore(StoreOptions opts)
    {
        opts.Schema.For<Subscription>()
            .Identity(x => x.Id)
            .Index(x => x.EntityId);
    }

    static partial void MapRoutes(RouteGroupBuilder group)
    {
        group.MapGet("/", async Task<Results<Ok<List<SubscriptionResponse>>, ProblemHttpResult>> (
            Guid entityId, bool? includeCancelled, ICurrentUser user, ISubscriptionsStore store, CancellationToken ct) =>
        {
            if (!user.CanAccess(new EntityId(entityId))) return NotYourPlayer();

            await using var session = store.QuerySession(user.TenantId.Value);
            // Status is filtered here, not in SQL: the enums are stored as strings (their JsonConverter),
            // while Marten's LINQ would compare them as integers. One entity's list is small.
            var list = await session.Query<Subscription>().Where(s => s.EntityId == entityId).ToListAsync(ct);
            return TypedResults.Ok(list
                .Where(s => includeCancelled == true || s.Status == SubscriptionStatus.Active)
                .OrderBy(s => s.Status)
                .ThenBy(s => s.NextBillDate)
                .ThenBy(s => s.Vendor, StringComparer.OrdinalIgnoreCase)
                .Select(SubscriptionResponse.From)
                .ToList());
        }).WithName("ListSubscriptions");

        group.MapGet("/{id:guid}", async Task<Results<Ok<SubscriptionResponse>, NotFound>> (
            Guid id, ICurrentUser user, ISubscriptionsStore store, CancellationToken ct) =>
        {
            await using var session = store.QuerySession(user.TenantId.Value);
            var subscription = await session.LoadAsync<Subscription>(id, ct);
            return subscription is null || !user.CanAccess(new EntityId(subscription.EntityId))
                ? TypedResults.NotFound()
                : TypedResults.Ok(SubscriptionResponse.From(subscription));
        }).WithName("GetSubscription");

        group.MapPost("/", async Task<Results<Created<SubscriptionResponse>, ValidationProblem, ProblemHttpResult>> (
            CreateSubscriptionRequest request, ICurrentUser user, ISubscriptionsStore store, TimeProvider clock, CancellationToken ct) =>
        {
            if (!user.CanAccess(new EntityId(request.EntityId))) return NotYourPlayer();
            var errors = Validate(request.Details);
            if (errors.Count > 0) return TypedResults.ValidationProblem(errors);

            var now = clock.GetUtcNow();
            var subscription = new Subscription
            {
                Id = Guid.CreateVersion7(),
                EntityId = request.EntityId,
                CreatedAt = now,
            };
            subscription.Apply(request.Details, now);

            await using var session = store.LightweightSession(user.TenantId.Value);
            session.Store(subscription);
            await session.SaveChangesAsync(ct);

            return TypedResults.Created($"/api/subscriptions/{subscription.Id}", SubscriptionResponse.From(subscription));
        }).WithName("CreateSubscription");

        group.MapPut("/{id:guid}", async Task<Results<Ok<SubscriptionResponse>, NotFound, ValidationProblem>> (
            Guid id, SubscriptionDetails request, ICurrentUser user, ISubscriptionsStore store, TimeProvider clock, CancellationToken ct) =>
        {
            var errors = Validate(request);
            if (errors.Count > 0) return TypedResults.ValidationProblem(errors);

            await using var session = store.LightweightSession(user.TenantId.Value);
            var subscription = await session.LoadAsync<Subscription>(id, ct);
            if (subscription is null || !user.CanAccess(new EntityId(subscription.EntityId))) return TypedResults.NotFound();

            subscription.Apply(request, clock.GetUtcNow());
            session.Store(subscription);
            await session.SaveChangesAsync(ct);

            return TypedResults.Ok(SubscriptionResponse.From(subscription));
        }).WithName("UpdateSubscription");

        group.MapPost("/{id:guid}/cancel", async Task<Results<Ok<SubscriptionResponse>, NotFound>> (
            Guid id, ICurrentUser user, ISubscriptionsStore store, TimeProvider clock, CancellationToken ct) =>
        {
            await using var session = store.LightweightSession(user.TenantId.Value);
            var subscription = await session.LoadAsync<Subscription>(id, ct);
            if (subscription is null || !user.CanAccess(new EntityId(subscription.EntityId))) return TypedResults.NotFound();

            subscription.Cancel(clock.GetUtcNow());
            session.Store(subscription);
            await session.SaveChangesAsync(ct);

            return TypedResults.Ok(SubscriptionResponse.From(subscription));
        }).WithName("CancelSubscription");
    }

    private static ProblemHttpResult NotYourPlayer() =>
        TypedResults.Problem(statusCode: StatusCodes.Status403Forbidden, title: "That player is not on this account.");

    internal static Dictionary<string, string[]> Validate(SubscriptionDetails d)
    {
        var errors = new Dictionary<string, string[]>();
        if (string.IsNullOrWhiteSpace(d.Vendor)) errors["vendor"] = ["Vendor is required."];
        else if (d.Vendor.Trim().Length > 100) errors["vendor"] = ["Vendor must be 100 characters or fewer."];
        if (d.Plan?.Trim().Length > 100) errors["plan"] = ["Plan must be 100 characters or fewer."];
        if (d.PriceCents < 0) errors["priceCents"] = ["Price can't be negative."];
        if (d.PriceCents > 100_000_000) errors["priceCents"] = ["Price must be $1,000,000 or less."];
        if (!Enum.IsDefined(d.BillingCycle)) errors["billingCycle"] = ["Pick a billing cycle."];
        return errors;
    }
}

[JsonConverter(typeof(JsonStringEnumConverter<BillingCycle>))]
public enum BillingCycle
{
    Weekly,
    Monthly,
    Quarterly,
    Yearly,
}

[JsonConverter(typeof(JsonStringEnumConverter<SubscriptionStatus>))]
public enum SubscriptionStatus
{
    Active,
    Cancelled,
}

/// <summary>What you can set on a subscription. The entity is fixed when it is created.</summary>
public sealed record SubscriptionDetails(
    string Vendor,
    string? Plan,
    long PriceCents,
    BillingCycle BillingCycle,
    DateOnly NextBillDate,
    DateOnly? LastUsedOn);

public sealed record CreateSubscriptionRequest(Guid EntityId, SubscriptionDetails Details);

public sealed record SubscriptionResponse(
    Guid Id,
    Guid EntityId,
    string Vendor,
    string? Plan,
    long PriceCents,
    string Currency,
    BillingCycle BillingCycle,
    long MonthlyCostCents,
    DateOnly NextBillDate,
    DateOnly? LastUsedOn,
    SubscriptionStatus Status,
    DateTimeOffset? CancelledAt)
{
    public static SubscriptionResponse From(Subscription s) => new(
        s.Id, s.EntityId, s.Vendor, s.Plan, s.PriceCents, s.Currency, s.BillingCycle, s.MonthlyCostCents,
        s.NextBillDate, s.LastUsedOn, s.Status, s.CancelledAt);
}

/// <summary>A recurring charge. Prices are whole cents; never floating point.</summary>
public sealed class Subscription
{
    public Guid Id { get; set; }
    public Guid EntityId { get; set; }
    public string Vendor { get; set; } = "";
    public string? Plan { get; set; }
    public long PriceCents { get; set; }
    public string Currency { get; set; } = "USD";
    public BillingCycle BillingCycle { get; set; }
    public DateOnly NextBillDate { get; set; }
    public DateOnly? LastUsedOn { get; set; }
    public SubscriptionStatus Status { get; set; } = SubscriptionStatus.Active;
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public DateTimeOffset? CancelledAt { get; set; }

    /// <summary>The price spread over a month, rounded to the nearest cent, for totals.</summary>
    public long MonthlyCostCents => BillingCycle switch
    {
        BillingCycle.Weekly => (long)Math.Round(PriceCents * 52m / 12m, MidpointRounding.AwayFromZero),
        BillingCycle.Monthly => PriceCents,
        BillingCycle.Quarterly => (long)Math.Round(PriceCents / 3m, MidpointRounding.AwayFromZero),
        BillingCycle.Yearly => (long)Math.Round(PriceCents / 12m, MidpointRounding.AwayFromZero),
        _ => 0,
    };

    public void Apply(SubscriptionDetails d, DateTimeOffset now)
    {
        Vendor = d.Vendor.Trim();
        Plan = string.IsNullOrWhiteSpace(d.Plan) ? null : d.Plan.Trim();
        PriceCents = d.PriceCents;
        BillingCycle = d.BillingCycle;
        NextBillDate = d.NextBillDate;
        LastUsedOn = d.LastUsedOn;
        UpdatedAt = now;
    }

    /// <summary>Cancelling twice keeps the first cancellation time.</summary>
    public void Cancel(DateTimeOffset now)
    {
        if (Status == SubscriptionStatus.Cancelled) return;
        Status = SubscriptionStatus.Cancelled;
        CancelledAt = now;
        UpdatedAt = now;
    }
}
