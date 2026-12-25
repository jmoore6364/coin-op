using System.Text.Json.Serialization;
using CoinOp.Contracts.Subscriptions;
using CoinOp.SharedKernel.Tenancy;
using Marten;
using Marten.Metadata;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Wolverine;

namespace CoinOp.Subscriptions;

// Lives: every recurring charge, per entity. Plain Marten documents in the "subscriptions" schema.
public sealed partial class SubscriptionsModule
{
    static partial void ConfigureStore(StoreOptions opts)
    {
        opts.Schema.For<Subscription>()
            .Identity(x => x.Id)
            .Index(x => x.EntityId)
            .Index(x => x.NextBillDate);
    }

    static partial void MapRoutes(RouteGroupBuilder group)
    {
        MapAtRiskRoutes(group);

        group.MapGet("/", async Task<Results<Ok<List<SubscriptionResponse>>, ProblemHttpResult>> (
            Guid? entityId, bool? includeCancelled, ICurrentUser user, ISubscriptionsStore store, TimeProvider clock, CancellationToken ct) =>
        {
            // No entity = the "All" view: every entity on the account. Fine for subscriptions and their
            // dates; money totals stay per entity (the client never adds them up across entities).
            Guid[] entities;
            if (entityId is { } one)
            {
                if (!user.CanAccess(new EntityId(one))) return NotYourPlayer();
                entities = [one];
            }
            else
            {
                entities = [.. user.Entities.Select(e => e.Id.Value)];
            }

            await using var session = store.QuerySession(user.TenantId.Value);
            // Status is filtered here, not in SQL: the enums are stored as strings (their JsonConverter),
            // while Marten's LINQ would compare them as integers. One account's list is small.
            var list = await session.Query<Subscription>().Where(s => s.EntityId.IsOneOf(entities)).ToListAsync(ct);
            var today = Today(clock);
            return TypedResults.Ok(list
                .Where(s => includeCancelled == true || s.Status == SubscriptionStatus.Active)
                .OrderBy(s => s.Status)
                .ThenBy(s => s.NextBillDate)
                .ThenBy(s => s.Vendor, StringComparer.OrdinalIgnoreCase)
                .Select(s => SubscriptionResponse.From(s, today))
                .ToList());
        }).WithName("ListSubscriptions");

        group.MapGet("/{id:guid}", async Task<Results<Ok<SubscriptionResponse>, NotFound>> (
            Guid id, ICurrentUser user, ISubscriptionsStore store, TimeProvider clock, CancellationToken ct) =>
        {
            await using var session = store.QuerySession(user.TenantId.Value);
            var subscription = await session.LoadAsync<Subscription>(id, ct);
            return subscription is null || !user.CanAccess(new EntityId(subscription.EntityId))
                ? TypedResults.NotFound()
                : TypedResults.Ok(SubscriptionResponse.From(subscription, Today(clock)));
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

            return TypedResults.Created($"/api/subscriptions/{subscription.Id}", SubscriptionResponse.From(subscription, Today(clock)));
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

            return TypedResults.Ok(SubscriptionResponse.From(subscription, Today(clock)));
        }).WithName("UpdateSubscription");

        // Review of a drained life, "keep it": the 60-day clock starts again from today.
        group.MapPost("/{id:guid}/keep", async Task<Results<Ok<SubscriptionResponse>, NotFound, ProblemHttpResult>> (
            Guid id, ICurrentUser user, ISubscriptionsStore store, TimeProvider clock, CancellationToken ct) =>
        {
            await using var session = store.LightweightSession(user.TenantId.Value);
            var subscription = await session.LoadAsync<Subscription>(id, ct);
            if (subscription is null || !user.CanAccess(new EntityId(subscription.EntityId))) return TypedResults.NotFound();
            if (subscription.Status != SubscriptionStatus.Active)
                return TypedResults.Problem(statusCode: StatusCodes.Status409Conflict, title: "A cancelled subscription can't be kept.");

            var today = Today(clock);
            subscription.Keep(today, clock.GetUtcNow());
            session.Store(subscription);
            await session.SaveChangesAsync(ct);

            return TypedResults.Ok(SubscriptionResponse.From(subscription, today));
        }).WithName("KeepSubscription");

        // Review "cancel it" (or a plain cancel). Runs as a Wolverine command so SubscriptionCancelled
        // is stored in the same transaction as the change (transactional outbox).
        group.MapPost("/{id:guid}/cancel", async Task<Results<Ok<SubscriptionResponse>, NotFound>> (
            Guid id, ICurrentUser user, IMessageBus bus, CancellationToken ct) =>
        {
            var command = new CancelSubscription(id, [.. user.Entities.Select(e => e.Id.Value)]);
            var result = await bus.InvokeForTenantAsync<CancelSubscriptionResult>(user.TenantId.Value, command, ct);
            return result.Subscription is null ? TypedResults.NotFound() : TypedResults.Ok(result.Subscription);
        }).WithName("CancelSubscription");
    }

    /// <summary>The owner's calendar day. Drained and renewal rules count whole local days.</summary>
    internal static DateOnly Today(TimeProvider clock) => DateOnly.FromDateTime(clock.GetLocalNow().DateTime);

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
    DateTimeOffset? CancelledAt,
    DateOnly? ReviewedOn,
    bool Drained,
    DateOnly? DrainsOn,
    DateOnly? LastBilledOn)
{
    public static SubscriptionResponse From(Subscription s, DateOnly today) => new(
        s.Id, s.EntityId, s.Vendor, s.Plan, s.PriceCents, s.Currency, s.BillingCycle, s.MonthlyCostCents,
        s.NextBillDate, s.LastUsedOn, s.Status, s.CancelledAt, s.ReviewedOn,
        s.IsDrained(today), s.Status == SubscriptionStatus.Active ? s.DrainsOn : null, s.LastBilledOn);
}

/// <summary>A recurring charge. Prices are whole cents; never floating point.</summary>
public sealed class Subscription : ITenanted
{
    public Guid Id { get; set; }
    /// <summary>Filled in by Marten (conjoined tenancy); lets the renewal check run across accounts.</summary>
    public string? TenantId { get; set; }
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
    /// <summary>Last "keep it" review of a drained life.</summary>
    public DateOnly? ReviewedOn { get; set; }
    /// <summary>The bill date RenewalDue was last published for, so each bill is noticed once.</summary>
    public DateOnly? RenewalNoticeSentFor { get; set; }
    /// <summary>The ledger charges linked to it (#15), one per transaction.</summary>
    public List<BilledCharge> Charges { get; set; } = [];
    /// <summary>The latest posted date of a linked charge: when the bank says it last billed.</summary>
    public DateOnly? LastBilledOn { get; set; }

    /// <summary>
    /// The latest sign it is still wanted: the later of last used and last kept. With no last-used day,
    /// the day it was added stands in for it.
    /// </summary>
    public DateOnly LastSignOfLife
    {
        get
        {
            var used = LastUsedOn ?? DateOnly.FromDateTime(CreatedAt.UtcDateTime);
            return ReviewedOn is { } kept && kept > used ? kept : used;
        }
    }

    /// <summary>The day it loses a life if nothing changes.</summary>
    public DateOnly DrainsOn => LastSignOfLife.AddDays(SubscriptionRules.DrainedAfterDays);

    /// <summary>Unused for <see cref="SubscriptionRules.DrainedAfterDays"/> days and not reviewed since.</summary>
    public bool IsDrained(DateOnly today) => Status == SubscriptionStatus.Active && today >= DrainsOn;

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

    /// <summary>Cancelling twice keeps the first cancellation time. True only the first time.</summary>
    public bool Cancel(DateTimeOffset now)
    {
        if (Status == SubscriptionStatus.Cancelled) return false;
        Status = SubscriptionStatus.Cancelled;
        CancelledAt = now;
        UpdatedAt = now;
        return true;
    }

    /// <summary>Links a charge, or updates it if it is already linked. False when nothing changed.</summary>
    public bool RecordCharge(BilledCharge charge, DateTimeOffset now)
    {
        var existing = Charges.FindIndex(c => c.TransactionId == charge.TransactionId);
        if (existing >= 0 && Charges[existing] == charge) return false;
        if (existing >= 0) Charges[existing] = charge;
        else Charges.Add(charge);
        return Billed(now);
    }

    /// <summary>Unlinks a charge. False when it was not linked.</summary>
    public bool RemoveCharge(Guid transactionId, DateTimeOffset now) =>
        Charges.RemoveAll(c => c.TransactionId == transactionId) > 0 && Billed(now);

    private bool Billed(DateTimeOffset now)
    {
        LastBilledOn = Charges.Count == 0 ? null : Charges.Max(c => c.PostedOn);
        UpdatedAt = now;
        return true;
    }

    public void Keep(DateOnly today, DateTimeOffset now)
    {
        ReviewedOn = today;
        UpdatedAt = now;
    }
}
