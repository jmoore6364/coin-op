using CoinOp.Contracts.Ledger;
using CoinOp.Contracts.Subscriptions;
using CoinOp.Ledger.Transactions;
using CoinOp.SharedKernel.Tenancy;
using JasperFx;
using Marten;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Wolverine;
using Wolverine.Attributes;
using Wolverine.Marten;

namespace CoinOp.Ledger;

// Coins (#15): link a charge to a subscription by hand, so the subscription's last-billed date comes from the bank.
// The link is an event on the transaction's account-period stream. The ledger never touches the Subscriptions
// module: it asks about the subscription with the FindSubscription query, and tells it about the link with
// TransactionLinkedToSubscription / TransactionUnlinkedFromSubscription, stored in the same transaction as the
// event (Wolverine's transactional outbox). Linking changes no money, so it is allowed in a closed month.
public sealed partial class LedgerModule
{
    private static void ConfigureSubscriptionLinks(StoreOptions opts)
    {
        opts.Events.AddEventType<TransactionSubscriptionLinked>();
        opts.Events.AddEventType<TransactionSubscriptionUnlinked>();
    }

    private static void MapSubscriptionLinkRoutes(RouteGroupBuilder transactions)
    {
        transactions.MapPut("/{id:guid}/subscription", async Task<Results<Ok<TransactionResponse>, NotFound, ProblemHttpResult>> (
            Guid id, LinkSubscriptionRequest request, ICurrentUser user, ILedgerStore store, IMessageBus bus, CancellationToken ct) =>
        {
            var tenant = user.TenantId.Value;
            if (await Readable(store, tenant, id, user, ct) is not { } t) return TypedResults.NotFound();

            var found = await bus.InvokeAsync<FoundSubscription>(new FindSubscription(tenant, request.SubscriptionId), ct);
            if (!found.Found || !user.CanAccess(new EntityId(found.EntityId))) return TypedResults.NotFound();
            if (SubscriptionLinkRules.Refusal(t.EntityId, t.AmountCents, found) is { } why) return Conflict(why);

            return await SetLink(store, bus, user, new SetSubscriptionLink(id, request.SubscriptionId, t.EntityId), ct);
        }).WithName("LinkTransactionToSubscription");

        transactions.MapDelete("/{id:guid}/subscription", async Task<Results<Ok<TransactionResponse>, NotFound, ProblemHttpResult>> (
            Guid id, ICurrentUser user, ILedgerStore store, IMessageBus bus, CancellationToken ct) =>
        {
            if (await Readable(store, user.TenantId.Value, id, user, ct) is not { } t) return TypedResults.NotFound();
            return await SetLink(store, bus, user, new SetSubscriptionLink(id, null, t.EntityId), ct);
        }).WithName("UnlinkTransactionFromSubscription");
    }

    private static async Task<LedgerTransaction?> Readable(ILedgerStore store, string tenant, Guid id, ICurrentUser user, CancellationToken ct)
    {
        await using var session = store.QuerySession(tenant);
        var t = await session.LoadAsync<LedgerTransaction>(id, ct);
        return t is null || !user.CanAccess(new EntityId(t.EntityId)) ? null : t;
    }

    private static async Task<Results<Ok<TransactionResponse>, NotFound, ProblemHttpResult>> SetLink(
        ILedgerStore store, IMessageBus bus, ICurrentUser user, SetSubscriptionLink command, CancellationToken ct)
    {
        var tenant = user.TenantId.Value;
        SetSubscriptionLinkResult result;
        try
        {
            result = await bus.InvokeForTenantAsync<SetSubscriptionLinkResult>(tenant, command, ct);
        }
        catch (Exception e) when (e is ConcurrencyException || e.InnerException is ConcurrencyException)
        {
            return JustChanged();
        }

        switch (result.Outcome)
        {
            case SetSubscriptionLinkOutcome.NotFound:
                return TypedResults.NotFound();
            case SetSubscriptionLinkOutcome.Changed:
                return JustChanged();
        }

        await using var session = store.QuerySession(tenant);
        var t = await session.LoadAsync<LedgerTransaction>(command.TransactionId, ct);
        return t is null ? TypedResults.NotFound() : TypedResults.Ok((await Responses(session, [t], ct))[0]);
    }
}

public sealed record LinkSubscriptionRequest(Guid SubscriptionId);

/// <summary>
/// Link the transaction to <paramref name="SubscriptionId"/>, or unlink it when null. Run for the account's tenant.
/// <paramref name="EntityId"/> is the entity the checks were made against: if the transaction has moved since, nothing changes.
/// </summary>
public sealed record SetSubscriptionLink(Guid TransactionId, Guid? SubscriptionId, Guid EntityId);

public enum SetSubscriptionLinkOutcome
{
    Done,
    NotFound,
    Changed,
}

public sealed record SetSubscriptionLinkResult(SetSubscriptionLinkOutcome Outcome);

/// <summary>A charge linked to a subscription (#15). Only ever the same entity as the transaction.</summary>
public sealed record TransactionSubscriptionLinked(Guid TransactionId, Guid AccountId, Guid EntityId, Guid SubscriptionId, DateTimeOffset At);

/// <summary>A charge's link to a subscription removed (also before it is relinked to another one).</summary>
public sealed record TransactionSubscriptionUnlinked(Guid TransactionId, Guid AccountId, Guid EntityId, Guid SubscriptionId, DateTimeOffset At);

[MartenStore(typeof(ILedgerStore))]
public static class SetSubscriptionLinkHandler
{
    [Transactional]
    public static async Task<(SetSubscriptionLinkResult, OutgoingMessages)> Handle(
        SetSubscriptionLink command, IDocumentSession session, TimeProvider clock, CancellationToken ct)
    {
        var messages = new OutgoingMessages();
        var peek = await session.LoadAsync<LedgerTransaction>(command.TransactionId, ct);
        if (peek is null) return (new(SetSubscriptionLinkOutcome.NotFound), messages);

        // The stream first, then the transaction again: if anything is appended in between, saving fails.
        var stream = await session.Events.FetchForWriting<AccountPeriod>(AccountPeriod.StreamId(peek.AccountId, peek.Period), ct);
        var t = await session.LoadAsync<LedgerTransaction>(command.TransactionId, ct);
        if (t is null) return (new(SetSubscriptionLinkOutcome.NotFound), messages);
        if (t.EntityId != command.EntityId) return (new(SetSubscriptionLinkOutcome.Changed), messages);
        if (t.SubscriptionId == command.SubscriptionId) return (new(SetSubscriptionLinkOutcome.Done), messages);

        var now = clock.GetUtcNow();
        if (t.SubscriptionId is { } linked)
        {
            stream.AppendOne(new TransactionSubscriptionUnlinked(t.Id, t.AccountId, t.EntityId, linked, now));
            messages.Add(new TransactionUnlinkedFromSubscription(t.Id, linked, session.TenantId, t.EntityId, now));
        }
        if (command.SubscriptionId is { } subscription)
        {
            stream.AppendOne(new TransactionSubscriptionLinked(t.Id, t.AccountId, t.EntityId, subscription, now));
            messages.Add(new TransactionLinkedToSubscription(t.Id, subscription, session.TenantId, t.EntityId, t.PostedOn, t.AmountCents, now));
        }

        return (new(SetSubscriptionLinkOutcome.Done), messages);
    }
}
