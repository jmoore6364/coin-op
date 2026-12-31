using CoinOp.Contracts.Clients;
using CoinOp.Contracts.Ledger;
using CoinOp.SharedKernel.Tenancy;
using JasperFx;
using Marten;
using Marten.Exceptions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Wolverine;
using Wolverine.Attributes;
using Wolverine.Marten;

namespace CoinOp.Clients;

// Worlds (#40): payment matching. Deposits come from the ledger's TransactionRecorded (Clients keeps its own copy); the
// suggestions are scored by PaymentMatching when asked. Confirming one (or matching by hand) records PaymentReceived on the
// contract's stream and publishes it through the outbox; unmatching records PaymentUnmatched. A rejected suggestion is not
// shown again. Every route names the entity: a player not on the account is 403, a deposit or payment of another player
// (or an unknown one) is 404.
public sealed partial class ClientsModule
{
    /// <summary>How many unmatched deposits the manual-match list offers, newest first.</summary>
    internal const int DepositsListed = 200;

    private static void ConfigureMatching(StoreOptions opts)
    {
        opts.Events.AddEventType<PaymentReceived>();
        opts.Events.AddEventType<PaymentUnmatched>();
        opts.Schema.For<Deposit>().Identity(x => x.Id).Index(x => x.EntityId).Index(x => x.PostedOn);
        opts.Schema.For<PaymentMatch>().Identity(x => x.Id).Index(x => x.EntityId).Index(x => x.ExpectedPaymentId);
    }

    private static void MapMatchingRoutes(RouteGroupBuilder group)
    {
        var matches = group.MapGroup("/payment-matches");

        matches.MapGet("/suggestions", async Task<Results<Ok<List<DepositSuggestions>>, ProblemHttpResult>> (
            Guid entityId, ICurrentUser user, IClientsStore store, TimeProvider clock, CancellationToken ct) =>
        {
            if (!user.CanAccess(new EntityId(entityId))) return NotYourPlayer();
            await using var session = store.QuerySession(user.TenantId.Value);
            // Status is checked here, not in SQL: enums are stored as strings.
            var open = (await session.Query<ExpectedPayment>().Where(p => p.EntityId == entityId).ToListAsync(ct))
                .Where(p => p.Status == ExpectedPaymentStatus.Expected).ToList();
            if (open.Count == 0) return TypedResults.Ok(new List<DepositSuggestions>());
            // Only deposits that could be in some open payment's window.
            var from = open.Min(p => p.DueDate).AddDays(-PaymentMatching.DaysBefore);
            var to = open.Max(p => p.DueDate).AddDays(PaymentMatching.DaysAfter);
            var deposits = await UnmatchedDeposits(session, session.Query<Deposit>()
                .Where(d => d.EntityId == entityId && d.PostedOn >= from && d.PostedOn <= to), ct);
            if (deposits.Count == 0) return TypedResults.Ok(new List<DepositSuggestions>());

            var clients = (await session.Query<Client>().Where(c => c.EntityId == entityId).ToListAsync(ct)).ToDictionary(c => c.Id);
            var contracts = (await session.Query<Contract>().Where(c => c.EntityId == entityId).ToListAsync(ct)).ToDictionary(c => c.Id);
            var received = await MatchesOf(session, open, ct);
            var today = Today(clock);
            return TypedResults.Ok(PaymentMatching.Suggest(deposits, open, clients)
                .Select(x => new DepositSuggestions(DepositResponse.From(x.Deposit), x.Suggestions.Select(s => new PaymentSuggestion(
                    ExpectedPaymentResponse.From(s.Payment, today, received[s.Payment.Id]),
                    clients.GetValueOrDefault(s.Payment.ClientId)?.Name ?? "",
                    contracts.GetValueOrDefault(s.Payment.ContractId)?.Title ?? "",
                    s.Score.Score, s.Score.Reasons, s.Score.CloseToEstimate, s.Score.DaysFromDue, s.Score.CanBePartial)).ToList()))
                .ToList());
        }).WithName("ListPaymentSuggestions");

        matches.MapPost("/reject", async Task<Results<NoContent, NotFound, ProblemHttpResult>> (
            Guid entityId, RejectSuggestionRequest request, ICurrentUser user, IClientsStore store, CancellationToken ct) =>
        {
            if (!user.CanAccess(new EntityId(entityId))) return NotYourPlayer();
            await using var session = store.LightweightSession(user.TenantId.Value);
            if (await session.LoadAsync<ExpectedPayment>(request.ExpectedPaymentId, ct) is not { } p || p.EntityId != entityId) return TypedResults.NotFound();
            await session.BeginTransactionAsync(ct);
            await LockDeposit(session, request.TransactionId, ct);
            if (await session.LoadAsync<Deposit>(request.TransactionId, ct) is not { } d || d.EntityId != entityId) return TypedResults.NotFound();
            if (!d.Rejected.Contains(p.Id))
            {
                d.Rejected.Add(p.Id);
                session.Store(d);
            }
            await session.SaveChangesAsync(ct);
            return TypedResults.NoContent();
        }).WithName("RejectPaymentSuggestion");

        matches.MapDelete("/{transactionId:guid}", async Task<Results<Ok<ExpectedPaymentResponse>, NotFound, ProblemHttpResult>> (
            Guid transactionId, Guid entityId, ICurrentUser user, IClientsStore store, IMessageBus bus, TimeProvider clock, CancellationToken ct) =>
        {
            if (!user.CanAccess(new EntityId(entityId))) return NotYourPlayer();
            var tenant = user.TenantId.Value;
            var result = await bus.InvokeForTenantAsync<MatchPaymentResult>(tenant, new UnmatchPayment(transactionId, entityId), ct);
            if (result.Outcome != MatchOutcome.Done) return TypedResults.NotFound();
            return await PaymentResponse(store, tenant, result.ExpectedPaymentId!.Value, clock, ct) is { } saved ? TypedResults.Ok(saved) : TypedResults.NotFound();
        }).WithName("UnmatchPayment");

        group.MapGet("/deposits", async Task<Results<Ok<List<DepositResponse>>, ProblemHttpResult>> (
            Guid entityId, ICurrentUser user, IClientsStore store, CancellationToken ct) =>
        {
            if (!user.CanAccess(new EntityId(entityId))) return NotYourPlayer();
            await using var session = store.QuerySession(user.TenantId.Value);
            // The newest first; a few more than listed are read, as some of them may be matched already.
            var deposits = await UnmatchedDeposits(session, session.Query<Deposit>().Where(d => d.EntityId == entityId)
                .OrderByDescending(d => d.PostedOn).Take(DepositsListed * 5), ct);
            return TypedResults.Ok(deposits.OrderByDescending(d => d.PostedOn).ThenBy(d => d.Description, StringComparer.OrdinalIgnoreCase)
                .Take(DepositsListed).Select(DepositResponse.From).ToList());
        }).WithName("ListUnmatchedDeposits");

        group.MapPost("/expected-payments/{id:guid}/match", async Task<Results<Ok<ExpectedPaymentResponse>, ValidationProblem, NotFound, ProblemHttpResult>> (
            Guid id, Guid entityId, MatchPaymentRequest request, ICurrentUser user, IClientsStore store, IMessageBus bus, TimeProvider clock,
            CancellationToken ct) =>
        {
            if (!user.CanAccess(new EntityId(entityId))) return NotYourPlayer();
            var tenant = user.TenantId.Value;
            MatchPaymentResult result;
            try
            {
                result = await bus.InvokeForTenantAsync<MatchPaymentResult>(tenant, new MatchPayment(id, request.TransactionId, entityId, request.Partial), ct);
            }
            catch (Exception e) when (IsMatchCollision(e) || IsMatchCollision(e.InnerException))
            {
                return TypedResults.Problem(statusCode: StatusCodes.Status409Conflict, title: "That deposit was just matched to another payment.");
            }

            return result.Outcome switch
            {
                MatchOutcome.NotFound => TypedResults.NotFound(),
                MatchOutcome.Conflict => TypedResults.Problem(statusCode: StatusCodes.Status409Conflict, title: result.Why),
                MatchOutcome.Invalid => TypedResults.ValidationProblem(result.Errors!),
                _ => await PaymentResponse(store, tenant, id, clock, ct) is { } saved ? TypedResults.Ok(saved) : TypedResults.NotFound(),
            };
        }).WithName("MatchExpectedPayment");
    }

    private static bool IsMatchCollision(Exception? e) => e is DocumentAlreadyExistsException or ConcurrencyException;

    /// <summary>The deposits <paramref name="query"/> finds that pay no expected payment yet.</summary>
    private static async Task<List<Deposit>> UnmatchedDeposits(IQuerySession session, IQueryable<Deposit> query, CancellationToken ct)
    {
        var deposits = (await query.ToListAsync(ct)).ToList();
        if (deposits.Count == 0) return deposits;
        var ids = deposits.Select(d => d.Id).ToArray();
        var matched = (await session.Query<PaymentMatch>().Where(m => m.Id.IsOneOf(ids)).Select(m => m.Id).ToListAsync(ct)).ToHashSet();
        return deposits.Where(d => !matched.Contains(d.Id)).ToList();
    }

    /// <summary>The deposits confirmed against each of <paramref name="payments"/>.</summary>
    internal static async Task<ILookup<Guid, ReceivedDepositResponse>> MatchesOf(
        IQuerySession session, IReadOnlyCollection<ExpectedPayment> payments, CancellationToken ct)
    {
        var ids = payments.Where(p => p.ReceivedCents > 0 || p.Status == ExpectedPaymentStatus.Received).Select(p => p.Id).ToArray();
        if (ids.Length == 0) return Array.Empty<ReceivedDepositResponse>().ToLookup(_ => Guid.Empty);
        var matches = await session.Query<PaymentMatch>().Where(m => m.ExpectedPaymentId.IsOneOf(ids)).ToListAsync(ct);
        var deposits = matches.Count == 0 ? [] : (await session.LoadManyAsync<Deposit>(ct, matches.Select(m => m.Id).ToArray())).ToDictionary(d => d.Id);
        return matches.ToLookup(m => m.ExpectedPaymentId, m => ReceivedDepositResponse.From(m, deposits.GetValueOrDefault(m.Id)));
    }

    /// <summary>The expected payments as listed, with the deposits confirmed against them.</summary>
    internal static async Task<List<ExpectedPaymentResponse>> PaymentResponses(
        IQuerySession session, IReadOnlyCollection<ExpectedPayment> payments, DateOnly today, CancellationToken ct)
    {
        var received = await MatchesOf(session, payments, ct);
        return payments.Select(p => ExpectedPaymentResponse.From(p, today, received[p.Id])).ToList();
    }

    private static async Task<ExpectedPaymentResponse?> PaymentResponse(IClientsStore store, string tenant, Guid id, TimeProvider clock, CancellationToken ct)
    {
        await using var session = store.QuerySession(tenant);
        return await session.LoadAsync<ExpectedPayment>(id, ct) is { } p ? (await PaymentResponses(session, [p], Today(clock), ct))[0] : null;
    }

    /// <summary>
    /// One deposit is matched, moved and rejected one at a time: a transaction-scoped advisory lock per deposit. A match takes
    /// its contract's lock first, then this one; nothing takes them the other way round.
    /// </summary>
    internal static async Task LockDeposit(IDocumentSession session, Guid transactionId, CancellationToken ct) =>
        await session.QueryAsync<int>("select 1 from (select pg_advisory_xact_lock(?)) as l", ct,
            BitConverter.ToInt64(transactionId.ToByteArray(), 0) ^ 0x4465706F736974L);
}

/// <summary>Confirm that a deposit pays an expected payment (in full, or <paramref name="Partial"/>ly). Run for the tenant.</summary>
public sealed record MatchPayment(Guid ExpectedPaymentId, Guid TransactionId, Guid EntityId, bool Partial);

/// <summary>Take a deposit off the expected payment it was confirmed against. <paramref name="EntityId"/>: only if it is that entity's.</summary>
public sealed record UnmatchPayment(Guid TransactionId, Guid EntityId);

public enum MatchOutcome
{
    Done,
    NotFound,
    Conflict,
    Invalid,
}

/// <param name="ExpectedPaymentId">The payment that was matched or unmatched.</param>
/// <param name="Why">Conflict: the reason, for a 409.</param>
/// <param name="Errors">Invalid: the validation problem.</param>
public sealed record MatchPaymentResult(MatchOutcome Outcome, Guid? ExpectedPaymentId = null, string? Why = null, Dictionary<string, string[]>? Errors = null);

[MartenStore(typeof(IClientsStore))]
public static class PaymentMatchHandler
{
    /// <summary>
    /// Under the contract's lock (so making its expected payments again can't undo it) and the deposit's: checks the deposit
    /// and the payment are the entity's and open, saves the match, marks the payment received (or adds the part received),
    /// appends <see cref="PaymentReceived"/> to the contract's stream and returns it to publish through the outbox.
    /// </summary>
    [Transactional]
    public static async Task<(MatchPaymentResult, OutgoingMessages)> Handle(
        MatchPayment command, IDocumentSession session, TimeProvider clock, CancellationToken ct)
    {
        var messages = new OutgoingMessages();
        var notFound = (new MatchPaymentResult(MatchOutcome.NotFound), messages);
        if (await session.LoadAsync<ExpectedPayment>(command.ExpectedPaymentId, ct) is not { } peek || peek.EntityId != command.EntityId) return notFound;
        await ClientsModule.LockPaymentsOf(session, peek.ContractId, ct);
        await ClientsModule.LockDeposit(session, command.TransactionId, ct);
        // Read again under the locks: the sweep, a contract change or a move may have just changed them.
        if (await session.LoadAsync<ExpectedPayment>(command.ExpectedPaymentId, ct) is not { } p || p.EntityId != command.EntityId) return notFound;
        if (await session.LoadAsync<Deposit>(command.TransactionId, ct) is not { } d || d.EntityId != command.EntityId) return notFound;
        var taken = await session.LoadAsync<PaymentMatch>(command.TransactionId, ct) is not null;
        if (PaymentMatching.CannotMatch(d, p, taken) is { } why) return (new(MatchOutcome.Conflict, p.Id, why), messages);
        var errors = PaymentMatching.ValidateMatch(d, p, command.Partial);
        if (errors.Count > 0) return (new(MatchOutcome.Invalid, p.Id, Errors: errors), messages);

        var now = clock.GetUtcNow();
        session.Insert(new PaymentMatch
        {
            Id = d.Id, EntityId = p.EntityId, ClientId = p.ClientId, ContractId = p.ContractId, ExpectedPaymentId = p.Id,
            AmountCents = d.AmountCents, ReceivedOn = d.PostedOn, Partial = command.Partial, MatchedAt = now,
        });
        p.ReceivedCents += d.AmountCents;
        if (!command.Partial)
        {
            p.Status = ExpectedPaymentStatus.Received;
            p.ReceivedOn = d.PostedOn;
        }
        p.UpdatedAt = now;
        session.Store(p);

        var received = new PaymentReceived(session.TenantId, p.EntityId, p.ClientId, p.ContractId, p.Id, d.Id, d.AmountCents, d.PostedOn, command.Partial);
        session.Events.Append(p.ContractId, received);
        messages.Add(received);
        return (new(MatchOutcome.Done, p.Id), messages);
    }

    /// <summary>
    /// Under the contract's lock: removes the match, takes its amount off what the payment has received (expected again if it
    /// was the full match), appends <see cref="PaymentUnmatched"/> to the contract's stream and returns it to publish.
    /// </summary>
    [Transactional]
    public static async Task<(MatchPaymentResult, OutgoingMessages)> Handle(
        UnmatchPayment command, IDocumentSession session, TimeProvider clock, CancellationToken ct)
    {
        var messages = new OutgoingMessages();
        var notFound = (new MatchPaymentResult(MatchOutcome.NotFound), messages);
        if (await session.LoadAsync<PaymentMatch>(command.TransactionId, ct) is not { } peek || peek.EntityId != command.EntityId) return notFound;
        await ClientsModule.LockPaymentsOf(session, peek.ContractId, ct);
        if (await session.LoadAsync<PaymentMatch>(command.TransactionId, ct) is not { } m || m.EntityId != command.EntityId) return notFound;

        var now = clock.GetUtcNow();
        if (await session.LoadAsync<ExpectedPayment>(m.ExpectedPaymentId, ct) is { } p)
        {
            p.ReceivedCents = Math.Max(0, p.ReceivedCents - m.AmountCents);
            if (!m.Partial && p.Status == ExpectedPaymentStatus.Received)
            {
                p.Status = ExpectedPaymentStatus.Expected;
                p.ReceivedOn = null;
            }
            p.UpdatedAt = now;
            session.Store(p);
        }
        session.Delete(m);

        var unmatched = new PaymentUnmatched(session.TenantId, m.EntityId, m.ClientId, m.ContractId, m.ExpectedPaymentId, m.Id, m.AmountCents);
        session.Events.Append(m.ContractId, unmatched);
        messages.Add(unmatched);
        return (new(MatchOutcome.Done, m.ExpectedPaymentId), messages);
    }
}

/// <summary>
/// Keeps Clients' copy of the ledger's deposits. Money out is never a client's payment, so only money in is kept. Both
/// messages come through one sequential local queue, in order.
/// </summary>
public static class DepositHandler
{
    /// <summary>Saves the deposit once: a redelivery finds it and changes nothing (a move since then included).</summary>
    public static async Task Handle(TransactionRecorded message, IClientsStore store, CancellationToken ct)
    {
        if (message.AmountCents <= 0) return;
        await using var session = store.LightweightSession(message.TenantId);
        if (await session.LoadAsync<Deposit>(message.TransactionId, ct) is not null) return;
        session.Insert(Deposit.From(message));
        try
        {
            await session.SaveChangesAsync(ct);
        }
        catch (DocumentAlreadyExistsException)
        {
            // Saved by a delivery at the same moment.
        }
    }

    /// <summary>
    /// The deposit follows the ledger to the other entity, and its rejections (the old entity's) are cleared. A match made for
    /// the old entity is undone, so money never pays across entities. Run again, it finds nothing left to do.
    /// </summary>
    public static async Task Handle(TransactionMovedToEntity message, IClientsStore store, IMessageBus bus, CancellationToken ct)
    {
        await using (var session = store.LightweightSession(message.TenantId))
        {
            await session.BeginTransactionAsync(ct);
            await ClientsModule.LockDeposit(session, message.TransactionId, ct);
            if (await session.LoadAsync<Deposit>(message.TransactionId, ct) is not { } d) return;
            if (d.EntityId != message.ToEntityId)
            {
                d.EntityId = message.ToEntityId;
                d.Rejected = [];
                session.Store(d);
            }
            await session.SaveChangesAsync(ct);
        }

        await using var query = store.QuerySession(message.TenantId);
        if (await query.LoadAsync<PaymentMatch>(message.TransactionId, ct) is { } m && m.EntityId != message.ToEntityId)
            await bus.InvokeForTenantAsync<MatchPaymentResult>(message.TenantId, new UnmatchPayment(m.Id, m.EntityId), ct);
    }
}
