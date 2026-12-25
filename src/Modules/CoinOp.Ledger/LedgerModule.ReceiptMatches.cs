using CoinOp.Contracts.Documents;
using CoinOp.Contracts.Ledger;
using CoinOp.Ledger.Transactions;
using CoinOp.SharedKernel.Tenancy;
using JasperFx;
using Marten;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Wolverine;
using Wolverine.Attributes;
using Wolverine.Marten;

namespace CoinOp.Ledger;

// Receipts (#20): matching a receipt to the charge it paid for. Each confirmed receipt is suggested against charges of
// the same entity with the same amount, posted within a few days of the receipt date (ReceiptMatchingOptions). When the
// owner confirms one, the ledger records ReceiptMatched on the charge's account-period stream and publishes
// ReceiptMatchedToTransaction in the same transaction (outbox), so the Documents module marks the receipt matched. The
// ledger never touches Documents: it asks about receipts with FindReceipt and ListConfirmedReceipts. A charge that
// needs no receipt (a bank fee, a card payment) can be dismissed from the to-do list. Neither changes any money, so
// both are allowed in a closed month.
public sealed partial class LedgerModule
{
    private static void AddReceiptMatching(IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<ReceiptMatchingOptions>().Bind(configuration.GetSection(ReceiptMatchingOptions.Section));
    }

    private static void ConfigureReceiptMatches(StoreOptions opts)
    {
        opts.Events.AddEventType<ReceiptMatched>();
        opts.Events.AddEventType<ReceiptUnmatched>();
        opts.Events.AddEventType<ReceiptNotNeeded>();
        opts.Events.AddEventType<ReceiptNeededAgain>();
    }

    private static void MapReceiptMatchRoutes(RouteGroupBuilder group, RouteGroupBuilder transactions)
    {
        // One player's to-do list: confirmed receipts without a charge (with suggestions), and the month's charges without a receipt.
        group.MapGet("/receipt-matches", async Task<Results<Ok<ReceiptToDoResponse>, ValidationProblem, ProblemHttpResult>> (
            Guid entityId, string? month, ICurrentUser user, ILedgerStore store, IMessageBus bus,
            IOptions<ReceiptMatchingOptions> options, TimeProvider clock, CancellationToken ct) =>
        {
            if (Player(user, entityId) is null) return NotYourPlayer();
            if (month is not null && !MonthPattern().IsMatch(month)) return BadMonth();
            month ??= DateOnly.FromDateTime(clock.GetLocalNow().DateTime).ToString("yyyy-MM", System.Globalization.CultureInfo.InvariantCulture);

            var tenant = user.TenantId.Value;
            var window = options.Value;
            var confirmed = await bus.InvokeAsync<ConfirmedReceipts>(new ListConfirmedReceipts(tenant, entityId), ct);

            await using var session = store.QuerySession(tenant);
            // The ledger owns the matches: Documents hears of a match or an unmatch a moment later.
            var matched = (await session.Query<LedgerTransaction>()
                    .Where(t => t.EntityId == entityId && t.ReceiptId != null)
                    .ToListAsync(ct))
                .Select(t => t.ReceiptId!.Value).ToHashSet();
            var receipts = confirmed.Receipts.Where(r => r.EntityId == entityId && !matched.Contains(r.ReceiptId)).ToList();

            var candidates = new List<LedgerTransaction>();
            if (receipts.Count > 0)
            {
                var from = receipts.Min(r => r.PurchaseDate).AddDays(-Math.Max(0, window.DaysBefore));
                var to = receipts.Max(r => r.PurchaseDate).AddDays(Math.Max(0, window.DaysAfter));
                candidates = (await session.Query<LedgerTransaction>()
                    .Where(t => t.EntityId == entityId && t.AmountCents < 0 && t.ReceiptId == null && t.PostedOn >= from && t.PostedOn <= to)
                    .ToListAsync(ct)).ToList();
            }

            var charges = (await session.Query<LedgerTransaction>()
                    .Where(t => t.EntityId == entityId && t.Period == month && t.AmountCents < 0 && t.ReceiptId == null)
                    .ToListAsync(ct))
                .OrderBy(t => t.PostedOn).ThenBy(t => t.Description, StringComparer.OrdinalIgnoreCase)
                .ToList();

            var all = candidates.Concat(charges).DistinctBy(t => t.Id).ToList();
            var responses = (await Responses(session, all, ct)).ToDictionary(r => r.Id);
            var currencies = await Currencies(session, all, ct);
            var pool = candidates.Select(t => Candidate(t, currencies)).ToList();

            return TypedResults.Ok(new ReceiptToDoResponse(
                entityId,
                month,
                window.DaysBefore,
                window.DaysAfter,
                receipts.Select(r => new ReceiptToMatch(r.ReceiptId, r.FileName, r.Merchant, r.PurchaseDate, r.TotalCents, r.Currency,
                    ReceiptMatching.Suggest(r, pool, window)
                        .Select(s => new ReceiptSuggestion(responses[s.TransactionId], s.DaysAfter))
                        .ToList())).ToList(),
                charges.Select(t => responses[t.Id]).ToList()));
        }).WithName("GetReceiptToDo");

        transactions.MapPut("/{id:guid}/receipt", async Task<Results<Ok<TransactionResponse>, NotFound, ProblemHttpResult>> (
            Guid id, MatchReceiptRequest request, ICurrentUser user, ILedgerStore store, IMessageBus bus, CancellationToken ct) =>
        {
            var tenant = user.TenantId.Value;
            if (await Readable(store, tenant, id, user, ct) is not { } t) return TypedResults.NotFound();

            var found = await bus.InvokeAsync<FoundReceipt>(new FindReceipt(tenant, request.ReceiptId), ct);
            if (!found.Found || !user.CanAccess(new EntityId(found.EntityId))) return TypedResults.NotFound();

            await using (var session = store.QuerySession(tenant))
            {
                var currencies = await Currencies(session, [t], ct);
                var other = await OtherChargeWith(session, request.ReceiptId, t.Id, ct);
                if (ReceiptMatching.Refusal(Candidate(t, currencies), t.ReceiptId, found, other) is { } why) return Conflict(why);
            }

            return await SetMatch(store, bus, user, new SetReceiptMatch(id, request.ReceiptId, t.EntityId), ct);
        }).WithName("MatchReceipt");

        transactions.MapDelete("/{id:guid}/receipt", async Task<Results<Ok<TransactionResponse>, NotFound, ProblemHttpResult>> (
            Guid id, ICurrentUser user, ILedgerStore store, IMessageBus bus, CancellationToken ct) =>
        {
            if (await Readable(store, user.TenantId.Value, id, user, ct) is not { } t) return TypedResults.NotFound();
            return await SetMatch(store, bus, user, new SetReceiptMatch(id, null, t.EntityId), ct);
        }).WithName("UnmatchReceipt");

        transactions.MapPut("/{id:guid}/no-receipt-needed", (Guid id, ICurrentUser user, ILedgerStore store, TimeProvider clock, CancellationToken ct) =>
            SetNoReceiptNeeded(id, true, user, store, clock, ct)).WithName("MarkNoReceiptNeeded");

        transactions.MapDelete("/{id:guid}/no-receipt-needed", (Guid id, ICurrentUser user, ILedgerStore store, TimeProvider clock, CancellationToken ct) =>
            SetNoReceiptNeeded(id, false, user, store, clock, ct)).WithName("ClearNoReceiptNeeded");
    }

    private static async Task<Results<Ok<TransactionResponse>, NotFound, ProblemHttpResult>> SetNoReceiptNeeded(
        Guid id, bool notNeeded, ICurrentUser user, ILedgerStore store, TimeProvider clock, CancellationToken ct)
    {
        await using var session = store.LightweightSession(user.TenantId.Value);
        if (await LoadForWriting(session, id, user, ct) is not { } loaded) return TypedResults.NotFound();
        var (stream, t) = loaded;
        if (t.AmountCents >= 0) return Conflict("Only a charge (money out) needs a receipt.");
        if (notNeeded && t.ReceiptId is not null) return Conflict("That charge already has a receipt.");
        if (t.NoReceiptNeeded == notNeeded) return TypedResults.Ok((await Responses(session, [t], ct))[0]);

        var now = clock.GetUtcNow();
        stream.AppendOne(notNeeded
            ? new ReceiptNotNeeded(t.Id, t.AccountId, t.EntityId, now)
            : new ReceiptNeededAgain(t.Id, t.AccountId, t.EntityId, now));
        return await SaveAndRead(session, id, ct) is { } saved ? TypedResults.Ok(saved) : JustChanged();
    }

    private static async Task<Guid?> OtherChargeWith(IQuerySession session, Guid receiptId, Guid except, CancellationToken ct)
    {
        var holders = await session.Query<LedgerTransaction>().Where(x => x.ReceiptId == receiptId).Select(x => x.Id).ToListAsync(ct);
        return holders.Where(x => x != except).Select(x => (Guid?)x).FirstOrDefault();
    }

    private static async Task<Dictionary<Guid, string>> Currencies(IQuerySession session, IReadOnlyList<LedgerTransaction> list, CancellationToken ct)
    {
        var ids = list.Select(t => t.AccountId).Distinct().ToArray();
        return ids.Length == 0 ? [] : (await session.LoadManyAsync<Account>(ct, ids)).ToDictionary(a => a.Id, a => a.Currency);
    }

    private static MatchCandidate Candidate(LedgerTransaction t, Dictionary<Guid, string> currencies) =>
        new(t.Id, t.EntityId, t.PostedOn, t.AmountCents, currencies.GetValueOrDefault(t.AccountId, "USD"), t.Description);

    private static async Task<Results<Ok<TransactionResponse>, NotFound, ProblemHttpResult>> SetMatch(
        ILedgerStore store, IMessageBus bus, ICurrentUser user, SetReceiptMatch command, CancellationToken ct)
    {
        var tenant = user.TenantId.Value;
        SetReceiptMatchResult result;
        try
        {
            result = await bus.InvokeForTenantAsync<SetReceiptMatchResult>(tenant, command, ct);
        }
        catch (Exception e) when (e is ConcurrencyException || e.InnerException is ConcurrencyException)
        {
            return JustChanged();
        }

        switch (result.Outcome)
        {
            case SetReceiptMatchOutcome.NotFound:
                return TypedResults.NotFound();
            case SetReceiptMatchOutcome.Changed:
                return JustChanged();
            case SetReceiptMatchOutcome.ReceiptTaken:
                return Conflict(ReceiptMatching.ReceiptTaken);
        }

        await using var session = store.QuerySession(tenant);
        var t = await session.LoadAsync<LedgerTransaction>(command.TransactionId, ct);
        return t is null ? TypedResults.NotFound() : TypedResults.Ok((await Responses(session, [t], ct))[0]);
    }
}

public sealed record MatchReceiptRequest(Guid ReceiptId);

/// <summary>A charge that may be the one the receipt paid for.</summary>
/// <param name="DaysAfter">How many days after the receipt date it posted (negative: before).</param>
public sealed record ReceiptSuggestion(TransactionResponse Transaction, int DaysAfter);

/// <summary>A confirmed receipt of the player without a charge yet, with the charges it may belong to, closest first.</summary>
public sealed record ReceiptToMatch(
    Guid ReceiptId,
    string FileName,
    string? Merchant,
    DateOnly PurchaseDate,
    long TotalCents,
    string Currency,
    List<ReceiptSuggestion> Suggestions);

/// <summary>
/// One player's receipt to-do list (#20). <paramref name="Charges"/> are the month's charges without a receipt,
/// including those marked as needing none (<see cref="TransactionResponse.NoReceiptNeeded"/>), oldest first.
/// </summary>
/// <param name="DaysBefore">The suggestion window: charges posted from this many days before the receipt date...</param>
/// <param name="DaysAfter">...to this many days after it.</param>
public sealed record ReceiptToDoResponse(
    Guid EntityId,
    string Month,
    int DaysBefore,
    int DaysAfter,
    List<ReceiptToMatch> Receipts,
    List<TransactionResponse> Charges);

/// <summary>
/// Match the transaction to <paramref name="ReceiptId"/>, or unmatch it when null. Run for the account's tenant.
/// <paramref name="EntityId"/> is the entity the checks were made against: if the transaction has moved since, nothing changes.
/// </summary>
public sealed record SetReceiptMatch(Guid TransactionId, Guid? ReceiptId, Guid EntityId);

public enum SetReceiptMatchOutcome
{
    Done,
    NotFound,
    Changed,
    ReceiptTaken,
}

public sealed record SetReceiptMatchResult(SetReceiptMatchOutcome Outcome);

/// <summary>A receipt confirmed against this charge (#20). Only ever the same entity as the transaction.</summary>
public sealed record ReceiptMatched(Guid TransactionId, Guid AccountId, Guid EntityId, Guid ReceiptId, DateTimeOffset At);

/// <summary>A charge's receipt taken off it.</summary>
public sealed record ReceiptUnmatched(Guid TransactionId, Guid AccountId, Guid EntityId, Guid ReceiptId, DateTimeOffset At);

/// <summary>The owner said this charge needs no receipt (a bank fee, a card payment): it leaves the to-do list.</summary>
public sealed record ReceiptNotNeeded(Guid TransactionId, Guid AccountId, Guid EntityId, DateTimeOffset At);

/// <summary>Undoes <see cref="ReceiptNotNeeded"/>.</summary>
public sealed record ReceiptNeededAgain(Guid TransactionId, Guid AccountId, Guid EntityId, DateTimeOffset At);

[MartenStore(typeof(ILedgerStore))]
public static class SetReceiptMatchHandler
{
    [Transactional]
    public static async Task<(SetReceiptMatchResult, OutgoingMessages)> Handle(
        SetReceiptMatch command, IDocumentSession session, TimeProvider clock, CancellationToken ct)
    {
        var messages = new OutgoingMessages();
        var peek = await session.LoadAsync<LedgerTransaction>(command.TransactionId, ct);
        if (peek is null) return (new(SetReceiptMatchOutcome.NotFound), messages);

        // The stream first, then the transaction again: if anything is appended in between, saving fails.
        var stream = await session.Events.FetchForWriting<AccountPeriod>(AccountPeriod.StreamId(peek.AccountId, peek.Period), ct);
        var t = await session.LoadAsync<LedgerTransaction>(command.TransactionId, ct);
        if (t is null) return (new(SetReceiptMatchOutcome.NotFound), messages);
        if (t.EntityId != command.EntityId) return (new(SetReceiptMatchOutcome.Changed), messages);
        if (t.ReceiptId == command.ReceiptId) return (new(SetReceiptMatchOutcome.Done), messages);
        if (command.ReceiptId is { } wanted
            && (await session.Query<LedgerTransaction>().Where(x => x.ReceiptId == wanted).Select(x => x.Id).ToListAsync(ct)).Any(x => x != t.Id))
            return (new(SetReceiptMatchOutcome.ReceiptTaken), messages);

        var now = clock.GetUtcNow();
        if (t.ReceiptId is { } had)
        {
            stream.AppendOne(new ReceiptUnmatched(t.Id, t.AccountId, t.EntityId, had, now));
            messages.Add(new ReceiptUnmatchedFromTransaction(had, t.Id, session.TenantId, t.EntityId, now));
        }
        if (command.ReceiptId is { } receipt)
        {
            stream.AppendOne(new ReceiptMatched(t.Id, t.AccountId, t.EntityId, receipt, now));
            messages.Add(new ReceiptMatchedToTransaction(receipt, t.Id, session.TenantId, t.EntityId, t.PostedOn, t.AmountCents, t.Description, now));
        }

        return (new(SetReceiptMatchOutcome.Done), messages);
    }
}
