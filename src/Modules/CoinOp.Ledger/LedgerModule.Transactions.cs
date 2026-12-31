using System.Text.RegularExpressions;
using System.Globalization;
using CoinOp.Contracts.Ledger;
using CoinOp.Ledger.Transactions;
using CoinOp.Ledger.Transfers;
using CoinOp.SharedKernel.Tenancy;
using JasperFx;
using JasperFx.Events;
using JasperFx.Events.Grouping;
using JasperFx.Events.Projections;
using Marten;
using Marten.Events.Projections;
using Marten.Metadata;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Wolverine;
using Wolverine.Attributes;
using Wolverine.Marten;

namespace CoinOp.Ledger;

// Coins (#12): the transaction stream. Every statement row is a transaction. Categorizing, splitting and moving
// one to another entity are events on the same account-period stream the row was imported onto, so one
// account-month is one consistency boundary. Two inline projections read them: the transaction list
// (one document per transaction) and monthly category totals (one document per entity, account and month).
// Totals are only ever read for one entity: money never mixes between entities.
public sealed partial class LedgerModule
{
    private static void ConfigureTransactions(StoreOptions opts)
    {
        opts.Events.AddEventType<TransactionCategorized>();
        opts.Events.AddEventType<TransactionEntityChanged>();

        opts.Projections.Add<TransactionListProjection>(ProjectionLifecycle.Inline);
        opts.Projections.Add<CategoryTotalsProjection>(ProjectionLifecycle.Inline);

        opts.Schema.For<LedgerTransaction>()
            .Identity(x => x.Id)
            .Index(x => x.EntityId)
            .Index(x => x.AccountId)
            .Index(x => x.Period)
            .Index(x => x.ReceiptId);
        opts.Schema.For<CategoryMonth>()
            .Identity(x => x.Id)
            .Index(x => x.EntityId)
            .Index(x => x.Period);
        opts.Schema.For<CategorySet>().Identity(x => x.Id);
    }

    private static void MapTransactionRoutes(RouteGroupBuilder group)
    {
        group.MapGet("/categories/{entityId:guid}", async Task<Results<Ok<CategorySetResponse>, ProblemHttpResult>> (
            Guid entityId, ICurrentUser user, ILedgerStore store, CancellationToken ct) =>
        {
            if (Player(user, entityId) is not { } player) return NotYourPlayer();
            await using var session = store.QuerySession(user.TenantId.Value);
            var set = await session.LoadAsync<CategorySet>(entityId, ct);
            return TypedResults.Ok(new CategorySetResponse(entityId, CategoriesOf(set, player), set is null));
        }).WithName("GetCategories");

        group.MapPut("/categories/{entityId:guid}", async Task<Results<Ok<CategorySetResponse>, ValidationProblem, ProblemHttpResult>> (
            Guid entityId, UpdateCategoriesRequest request, ICurrentUser user, ILedgerStore store, TimeProvider clock, CancellationToken ct) =>
        {
            if (Player(user, entityId) is null) return NotYourPlayer();
            var (names, errors) = CategoryRules.CleanSet(request.Categories);
            if (errors.Count > 0) return TypedResults.ValidationProblem(errors);

            // Transactions already in a removed category keep it; it just can't be picked again.
            await using var session = store.LightweightSession(user.TenantId.Value);
            session.Store(new CategorySet { Id = entityId, Categories = names, UpdatedAt = clock.GetUtcNow() });
            await session.SaveChangesAsync(ct);
            return TypedResults.Ok(new CategorySetResponse(entityId, names, false));
        }).WithName("UpdateCategories");

        var transactions = group.MapGroup("/transactions");

        transactions.MapGet("/", async Task<Results<Ok<List<TransactionResponse>>, ValidationProblem, ProblemHttpResult>> (
            Guid entityId, Guid? accountId, string? month, ICurrentUser user, ILedgerStore store, CancellationToken ct) =>
        {
            if (Player(user, entityId) is null) return NotYourPlayer();
            if (month is not null && !MonthPattern().IsMatch(month)) return BadMonth();

            await using var session = store.QuerySession(user.TenantId.Value);
            var query = session.Query<LedgerTransaction>().Where(t => t.EntityId == entityId);
            if (accountId is { } a) query = query.Where(t => t.AccountId == a);
            if (month is not null) query = query.Where(t => t.Period == month);
            var list = await query.OrderByDescending(t => t.PostedOn).ThenBy(t => t.Description).Take(2000).ToListAsync(ct);
            return TypedResults.Ok(await Responses(session, list, ct));
        }).WithName("ListTransactions");

        transactions.MapGet("/months", async Task<Results<Ok<List<string>>, ProblemHttpResult>> (
            Guid entityId, Guid? accountId, ICurrentUser user, ILedgerStore store, CancellationToken ct) =>
        {
            if (Player(user, entityId) is null) return NotYourPlayer();
            await using var session = store.QuerySession(user.TenantId.Value);
            var query = session.Query<LedgerTransaction>().Where(t => t.EntityId == entityId);
            if (accountId is { } a) query = query.Where(t => t.AccountId == a);
            var months = (await query.Select(t => t.Period).Distinct().ToListAsync(ct)).ToList();
            // Across all accounts, a month with only transfers (#13) has totals to show too.
            if (accountId is null)
                months.AddRange(await session.Query<CategoryMonth>()
                    .Where(m => m.EntityId == entityId && m.AccountId == TransferAccountId)
                    .Select(m => m.Period).Distinct().ToListAsync(ct));
            return TypedResults.Ok(months.Distinct().OrderDescending(StringComparer.Ordinal).ToList());
        }).WithName("ListTransactionMonths");

        transactions.MapGet("/{id:guid}", async Task<Results<Ok<TransactionResponse>, NotFound>> (
            Guid id, ICurrentUser user, ILedgerStore store, CancellationToken ct) =>
        {
            await using var session = store.QuerySession(user.TenantId.Value);
            var t = await session.LoadAsync<LedgerTransaction>(id, ct);
            if (t is null || !user.CanAccess(new EntityId(t.EntityId))) return TypedResults.NotFound();
            return TypedResults.Ok((await Responses(session, [t], ct))[0]);
        }).WithName("GetTransaction");

        // One line categorizes (or recategorizes); several lines split it; no lines clears it.
        transactions.MapPut("/{id:guid}/lines", async Task<Results<Ok<TransactionResponse>, NotFound, ValidationProblem, ProblemHttpResult>> (
            Guid id, CategorizeRequest request, ICurrentUser user, ILedgerStore store, TimeProvider clock, CancellationToken ct) =>
        {
            await using var session = store.LightweightSession(user.TenantId.Value);
            if (await LoadForWriting(session, id, user, ct) is not { } loaded) return TypedResults.NotFound();
            var (stream, t) = loaded;
            if (RefuseIfClosed(stream.Aggregate) is { } closed) return closed;

            var player = Player(user, t.EntityId)!;
            var set = await session.LoadAsync<CategorySet>(t.EntityId, ct);
            var (lines, errors) = CategoryRules.CleanLines(t.AmountCents, request.Lines, CategoriesOf(set, player));
            if (errors.Count > 0) return TypedResults.ValidationProblem(errors);

            stream.AppendOne(new TransactionCategorized(t.Id, t.AccountId, t.EntityId, t.Period, t.AmountCents, t.Lines, lines, clock.GetUtcNow()));
            return await SaveAndRead(session, id, ct) is { } saved ? TypedResults.Ok(saved) : JustChanged();
        }).WithName("CategorizeTransaction");

        // Moves it to another entity on the same account (a personal charge on the business card, say).
        // The category is cleared: categories belong to an entity.
        transactions.MapPost("/{id:guid}/move", async Task<Results<Ok<TransactionResponse>, NotFound, ProblemHttpResult>> (
            Guid id, MoveTransactionRequest request, ICurrentUser user, ILedgerStore store, IMessageBus bus, CancellationToken ct) =>
        {
            await using var session = store.LightweightSession(user.TenantId.Value);
            if (await LoadForWriting(session, id, user, ct) is not { } loaded) return TypedResults.NotFound();
            var (stream, t) = loaded;
            if (Player(user, request.EntityId) is null) return NotYourPlayer();
            if (RefuseIfClosed(stream.Aggregate) is { } closed) return closed;
            if (request.EntityId == t.EntityId)
                return TypedResults.Problem(statusCode: StatusCodes.Status409Conflict, title: "The transaction is already under that player.");
            // A business charge already stays on Personal's card with the business owing it back: moving it too would count the cost twice.
            if (await session.LoadAsync<Transfer>(TransferRules.ReimbursementIdFor(t.Id), ct) is not null)
                return TypedResults.Problem(statusCode: StatusCodes.Status409Conflict, title: "That charge is already a reimbursement owed by a business, so it stays on Personal.");
            // A subscription belongs to one entity (#15): the link would end up crossing entities.
            if (t.SubscriptionId is not null)
                return TypedResults.Problem(statusCode: StatusCodes.Status409Conflict, title: "That charge is linked to a subscription. Unlink it first.");
            // A receipt belongs to one entity too (#20).
            if (t.ReceiptId is not null)
                return TypedResults.Problem(statusCode: StatusCodes.Status409Conflict, title: "That charge is matched to a receipt. Unmatch it first.");

            // A handler appends the move, so TransactionMovedToEntity goes out through the outbox with it (#40).
            bool moved;
            try
            {
                moved = await bus.InvokeForTenantAsync<bool>(user.TenantId.Value, new MoveTransactionToEntity(t.Id, t.EntityId, request.EntityId), ct);
            }
            catch (Exception e) when (e is ConcurrencyException || e.InnerException is ConcurrencyException)
            {
                return JustChanged();
            }
            if (!moved) return JustChanged();
            await using var read = store.QuerySession(user.TenantId.Value);
            return await read.LoadAsync<LedgerTransaction>(id, ct) is { } saved ? TypedResults.Ok((await Responses(read, [saved], ct))[0]) : TypedResults.NotFound();
        }).WithName("MoveTransaction");

        group.MapGet("/category-totals", async Task<Results<Ok<CategoryTotalsResponse>, ValidationProblem, ProblemHttpResult>> (
            Guid entityId, string month, Guid? accountId, ICurrentUser user, ILedgerStore store, CancellationToken ct) =>
        {
            if (Player(user, entityId) is null) return NotYourPlayer();
            if (!MonthPattern().IsMatch(month ?? "")) return BadMonth();

            await using var session = store.QuerySession(user.TenantId.Value);
            var query = session.Query<CategoryMonth>().Where(m => m.EntityId == entityId && m.Period == month);
            if (accountId is { } a) query = query.Where(m => m.AccountId == a);
            var docs = await query.ToListAsync(ct);

            var cents = new Dictionary<string, long>();
            var counts = new Dictionary<string, int>();
            var ins = new Dictionary<string, long>();
            var outs = new Dictionary<string, long>();
            foreach (var doc in docs)
            {
                // A month saved before in and out were kept apart has only its net: count that by its sign.
                var split = doc.InCents.Count > 0 || doc.OutCents.Count > 0;
                foreach (var (category, c) in doc.Cents)
                {
                    cents[category] = cents.GetValueOrDefault(category) + c;
                    counts[category] = counts.GetValueOrDefault(category) + doc.Counts.GetValueOrDefault(category);
                    var i = split ? doc.InCents.GetValueOrDefault(category) : Math.Max(c, 0);
                    var o = split ? doc.OutCents.GetValueOrDefault(category) : Math.Min(c, 0);
                    ins[category] = ins.GetValueOrDefault(category) + i;
                    outs[category] = outs.GetValueOrDefault(category) + o;
                }
            }

            var totals = cents
                .Select(kv => new CategoryTotal(kv.Key == CategoryTotals.Uncategorized ? null : kv.Key, kv.Value, counts.GetValueOrDefault(kv.Key),
                    ins.GetValueOrDefault(kv.Key), outs.GetValueOrDefault(kv.Key)))
                .OrderBy(t => t.Category is null)
                .ThenByDescending(t => Math.Abs(t.Cents))
                .ThenBy(t => t.Category, StringComparer.OrdinalIgnoreCase)
                .ToList();
            return TypedResults.Ok(new CategoryTotalsResponse(entityId, month!,
                totals.Sum(t => t.InCents),
                totals.Sum(t => t.OutCents),
                totals));
        }).WithName("GetCategoryTotals");

        MapTransferRoutes(group, transactions);
        MapSubscriptionLinkRoutes(transactions);
        MapReceiptMatchRoutes(group, transactions);
    }

    private static EntityInfo? Player(ICurrentUser user, Guid entityId) =>
        user.Entities.FirstOrDefault(e => e.Id.Value == entityId);

    private static IReadOnlyList<string> CategoriesOf(CategorySet? set, EntityInfo player) =>
        set?.Categories ?? DefaultCategories.For(player.Kind);

    private static ValidationProblem BadMonth() =>
        TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["month"] = ["Give the month as yyyy-MM."] });

    /// <summary>
    /// The transaction and its account-period stream, ready to append to. The stream is fetched first so that if
    /// anything else is appended after the transaction is read, saving fails instead of acting on stale lines.
    /// </summary>
    private static async Task<(IEventStream<AccountPeriod> Stream, LedgerTransaction Transaction)?> LoadForWriting(
        IDocumentSession session, Guid id, ICurrentUser user, CancellationToken ct)
    {
        var peek = await session.LoadAsync<LedgerTransaction>(id, ct);
        if (peek is null || !user.CanAccess(new EntityId(peek.EntityId))) return null;
        var stream = await session.Events.FetchForWriting<AccountPeriod>(AccountPeriod.StreamId(peek.AccountId, peek.Period), ct);
        var t = await session.LoadAsync<LedgerTransaction>(id, ct);
        return t is null || !user.CanAccess(new EntityId(t.EntityId)) ? null : (stream, t);
    }

    /// <summary>Saves the appended event; null if something else was appended to the stream first.</summary>
    private static async Task<TransactionResponse?> SaveAndRead(IDocumentSession session, Guid id, CancellationToken ct)
    {
        try
        {
            await session.SaveChangesAsync(ct);
        }
        catch (ConcurrencyException)
        {
            return null;
        }
        var t = await session.LoadAsync<LedgerTransaction>(id, ct);
        return (await Responses(session, [t!], ct))[0];
    }

    private static ProblemHttpResult JustChanged() =>
        TypedResults.Problem(statusCode: StatusCodes.Status409Conflict, title: "That transaction just changed. Reload and try again.");

    private static async Task<List<TransactionResponse>> Responses(IQuerySession session, IReadOnlyList<LedgerTransaction> list, CancellationToken ct)
    {
        var ids = list.Select(t => t.AccountId).Distinct().ToArray();
        var accounts = ids.Length == 0 ? [] : (await session.LoadManyAsync<Account>(ct, ids)).ToDictionary(a => a.Id);
        // A business charge on a personal card has a reimbursement with an id worked out from the transaction's.
        var charges = list.Where(t => t.AmountCents < 0 && t.EntityId == t.HomeEntityId).Select(t => TransferRules.ReimbursementIdFor(t.Id)).ToArray();
        var reimbursed = charges.Length == 0 ? [] : (await session.LoadManyAsync<Transfer>(ct, charges))
            .Where(r => r.SourceTransactionId is not null).ToDictionary(r => r.SourceTransactionId!.Value);
        return list.Select(t =>
        {
            var account = accounts.GetValueOrDefault(t.AccountId);
            var reimbursement = reimbursed.GetValueOrDefault(t.Id);
            return new TransactionResponse(t.Id, t.AccountId, account?.Name ?? "", account?.Last4 ?? "", t.EntityId,
                t.HomeEntityId, t.PostedOn, t.Period, t.Description, t.AmountCents, t.Lines,
                reimbursement?.Id, reimbursement?.Status, t.SubscriptionId, t.ReceiptId, t.NoReceiptNeeded);
        }).ToList();
    }

    [GeneratedRegex(@"^\d{4}-(0[1-9]|1[0-2])$")]
    private static partial Regex MonthPattern();
}

public sealed record UpdateCategoriesRequest(List<string> Categories);

/// <param name="IsDefault">True while the entity still has the starting set (nothing saved yet).</param>
public sealed record CategorySetResponse(Guid EntityId, IReadOnlyList<string> Categories, bool IsDefault);

public sealed record CategorizeRequest(List<CategoryLine> Lines);

public sealed record MoveTransactionRequest(Guid EntityId);

/// <param name="HomeEntityId">The entity that owns the account. Differs from EntityId after a move.</param>
/// <param name="ReimbursementId">Set when this personal-card charge was marked as a business charge (#13).</param>
/// <param name="SubscriptionId">The subscription this charge is linked to (#15), under the same entity.</param>
/// <param name="ReceiptId">The receipt matched to this charge (#20), under the same entity.</param>
/// <param name="NoReceiptNeeded">The owner said this charge needs no receipt (#20).</param>
public sealed record TransactionResponse(
    Guid Id,
    Guid AccountId,
    string AccountName,
    string AccountLast4,
    Guid EntityId,
    Guid HomeEntityId,
    DateOnly PostedOn,
    string Period,
    string Description,
    long AmountCents,
    List<CategoryLine> Lines,
    Guid? ReimbursementId = null,
    TransferStatus? ReimbursementStatus = null,
    Guid? SubscriptionId = null,
    Guid? ReceiptId = null,
    bool NoReceiptNeeded = false);

/// <param name="Category">Null for uncategorized.</param>
/// <param name="Cents">Net: in plus out.</param>
/// <param name="Lines">How many transactions or split lines make it up.</param>
/// <param name="InCents">Money in under this category (zero or more).</param>
/// <param name="OutCents">Money out under this category (zero or less).</param>
public sealed record CategoryTotal(string? Category, long Cents, int Lines, long InCents, long OutCents);

/// <summary>One entity's month. In and out are summed line by line, so a refund doesn't hide a charge.</summary>
public sealed record CategoryTotalsResponse(Guid EntityId, string Month, long InCents, long OutCents, List<CategoryTotal> Categories);

/// <summary>
/// A transaction's category lines set, replacing what it had (<see cref="Before"/>). One line categorizes,
/// several split it, none clears it. Carries the amount and the lines before so totals can be adjusted.
/// </summary>
public sealed record TransactionCategorized(
    Guid TransactionId,
    Guid AccountId,
    Guid EntityId,
    string Period,
    long AmountCents,
    List<CategoryLine> Before,
    List<CategoryLine> Lines,
    DateTimeOffset At);

/// <summary>A transaction moved from one entity to another on the same account. Its category lines are cleared.</summary>
public sealed record TransactionEntityChanged(
    Guid TransactionId,
    Guid AccountId,
    string Period,
    long AmountCents,
    Guid FromEntityId,
    Guid ToEntityId,
    List<CategoryLine> Before,
    DateTimeOffset At);

/// <summary>Move a transaction from one entity to another on its account. The route has checked it may move. Run for the tenant.</summary>
public sealed record MoveTransactionToEntity(Guid TransactionId, Guid FromEntityId, Guid ToEntityId);

[MartenStore(typeof(ILedgerStore))]
public static class MoveTransactionToEntityHandler
{
    /// <summary>
    /// Appends <see cref="TransactionEntityChanged"/> and returns <see cref="TransactionMovedToEntity"/>, sent through the outbox
    /// when it is saved. False (nothing appended) when the transaction is gone, is no longer under the entity it was moved from,
    /// or was linked or matched meanwhile.
    /// </summary>
    [Transactional]
    public static async Task<(bool, OutgoingMessages)> Handle(
        MoveTransactionToEntity command, IDocumentSession session, TimeProvider clock, CancellationToken ct)
    {
        var messages = new OutgoingMessages();
        var peek = await session.LoadAsync<LedgerTransaction>(command.TransactionId, ct);
        if (peek is null) return (false, messages);
        // The stream first, then the transaction again: if anything is appended in between, saving fails.
        var stream = await session.Events.FetchForWriting<AccountPeriod>(AccountPeriod.StreamId(peek.AccountId, peek.Period), ct);
        var t = await session.LoadAsync<LedgerTransaction>(command.TransactionId, ct);
        if (t is null || t.EntityId != command.FromEntityId || t.SubscriptionId is not null || t.ReceiptId is not null
            || stream.Aggregate?.Closed == true) return (false, messages);

        var now = clock.GetUtcNow();
        stream.AppendOne(new TransactionEntityChanged(t.Id, t.AccountId, t.Period, t.AmountCents, t.EntityId, command.ToEntityId, t.Lines, now));
        messages.Add(new TransactionMovedToEntity(session.TenantId, t.Id, t.EntityId, command.ToEntityId, now));
        return (true, messages);
    }
}

// Not stored: what the projections fan the stored events out into.
public sealed record TransactionImported(Guid TransactionId, Guid AccountId, Guid EntityId, string Period, StatementRow Row, DateTimeOffset ImportedAt);
public sealed record TotalsShift(Guid EntityId, Guid AccountId, string Period, List<CategoryLine> Remove, List<CategoryLine> Add);

/// <summary>The transaction list: one document per transaction, under the entity it currently belongs to.</summary>
public sealed class TransactionListProjection : MultiStreamProjection<LedgerTransaction, Guid>
{
    public TransactionListProjection()
    {
        FanOut<StatementImported, TransactionImported>(e =>
            e.Rows.Select(r => new TransactionImported(TransactionIds.For(e.AccountId, r.Hash), e.AccountId, e.EntityId, e.Period, r, e.ImportedAt)), FanoutMode.BeforeGrouping);
        Identity<TransactionImported>(e => e.TransactionId);
        Identity<TransactionCategorized>(e => e.TransactionId);
        Identity<TransactionEntityChanged>(e => e.TransactionId);
        Identity<TransactionSubscriptionLinked>(e => e.TransactionId);
        Identity<TransactionSubscriptionUnlinked>(e => e.TransactionId);
        Identity<ReceiptMatched>(e => e.TransactionId);
        Identity<ReceiptUnmatched>(e => e.TransactionId);
        Identity<ReceiptNotNeeded>(e => e.TransactionId);
        Identity<ReceiptNeededAgain>(e => e.TransactionId);
    }

    public LedgerTransaction Create(TransactionImported e) => new()
    {
        Id = e.TransactionId,
        AccountId = e.AccountId,
        EntityId = e.EntityId,
        HomeEntityId = e.EntityId,
        Period = e.Period,
        PostedOn = e.Row.PostedOn,
        Description = e.Row.Description,
        AmountCents = e.Row.AmountCents,
        ImportedAt = e.ImportedAt,
    };

    public void Apply(TransactionCategorized e, LedgerTransaction t) => t.Lines = e.Lines;

    public void Apply(TransactionSubscriptionLinked e, LedgerTransaction t) => t.SubscriptionId = e.SubscriptionId;

    public void Apply(TransactionSubscriptionUnlinked e, LedgerTransaction t)
    {
        if (t.SubscriptionId == e.SubscriptionId) t.SubscriptionId = null;
    }

    public void Apply(ReceiptMatched e, LedgerTransaction t)
    {
        t.ReceiptId = e.ReceiptId;
        t.NoReceiptNeeded = false;
    }

    public void Apply(ReceiptUnmatched e, LedgerTransaction t)
    {
        if (t.ReceiptId == e.ReceiptId) t.ReceiptId = null;
    }

    public void Apply(ReceiptNotNeeded e, LedgerTransaction t) => t.NoReceiptNeeded = true;

    public void Apply(ReceiptNeededAgain e, LedgerTransaction t) => t.NoReceiptNeeded = false;

    public void Apply(TransactionEntityChanged e, LedgerTransaction t)
    {
        t.EntityId = e.ToEntityId;
        t.Lines = [];
        // "No receipt needed" was the old entity's call: the new one decides for itself.
        t.NoReceiptNeeded = false;
    }
}

/// <summary>Monthly category totals, kept per entity, account and month so one account can be shown on its own.</summary>
public sealed class CategoryTotalsProjection : MultiStreamProjection<CategoryMonth, string>
{
    public CategoryTotalsProjection()
    {
        // Every change becomes "take these lines away, add those", against one entity's account-month.
        FanOut<StatementImported, TotalsShift>(e =>
            [new TotalsShift(e.EntityId, e.AccountId, e.Period, [], [.. e.Rows.Select(r => new CategoryLine(CategoryTotals.Uncategorized, r.AmountCents))])], FanoutMode.BeforeGrouping);
        FanOut<TransactionCategorized, TotalsShift>(e =>
            [new TotalsShift(e.EntityId, e.AccountId, e.Period, [.. CategoryTotals.Effective(e.AmountCents, e.Before)], [.. CategoryTotals.Effective(e.AmountCents, e.Lines)])], FanoutMode.BeforeGrouping);
        FanOut<TransactionEntityChanged, TotalsShift>(e =>
        [
            new TotalsShift(e.FromEntityId, e.AccountId, e.Period, [.. CategoryTotals.Effective(e.AmountCents, e.Before)], []),
            new TotalsShift(e.ToEntityId, e.AccountId, e.Period, [], [.. CategoryTotals.Effective(e.AmountCents, [])]),
        ], FanoutMode.BeforeGrouping);
        // A transfer counts on both sides, each under its own entity: the business's half and Personal's half.
        FanOut<TransferRecorded, TotalsShift>(e =>
        {
            var (business, personal) = TransferRules.Sides(e.Kind, e.AmountCents);
            var category = TransferRules.Category(e.Kind);
            var period = e.On.ToString("yyyy-MM", CultureInfo.InvariantCulture);
            return
            [
                new TotalsShift(e.BusinessEntityId, LedgerModule.TransferAccountId, period, [], [new CategoryLine(category, business)]),
                new TotalsShift(e.PersonalEntityId, LedgerModule.TransferAccountId, period, [], [new CategoryLine(category, personal)]),
            ];
        }, FanoutMode.BeforeGrouping);
        Identity<TotalsShift>(e => CategoryMonth.Key(e.EntityId, e.AccountId, e.Period));
    }

    public void Apply(TotalsShift e, CategoryMonth m)
    {
        m.Locate(e.EntityId, e.AccountId, e.Period);
        CategoryTotals.Apply(m.Cents, m.Counts, m.InCents, m.OutCents, e.Remove, -1);
        CategoryTotals.Apply(m.Cents, m.Counts, m.InCents, m.OutCents, e.Add, 1);
    }
}

/// <summary>A transaction as listed. Built from the account-period streams; never written directly.</summary>
public sealed class LedgerTransaction : ITenanted
{
    public Guid Id { get; set; }
    public string? TenantId { get; set; }
    public Guid AccountId { get; set; }
    /// <summary>The entity it is under now.</summary>
    public Guid EntityId { get; set; }
    /// <summary>The entity that owns the account.</summary>
    public Guid HomeEntityId { get; set; }
    /// <summary>yyyy-MM, the account-period stream it lives on.</summary>
    public string Period { get; set; } = "";
    public DateOnly PostedOn { get; set; }
    public string Description { get; set; } = "";
    /// <summary>Negative cents = money out.</summary>
    public long AmountCents { get; set; }
    /// <summary>Empty = uncategorized.</summary>
    public List<CategoryLine> Lines { get; set; } = [];
    public DateTimeOffset ImportedAt { get; set; }
    /// <summary>The subscription this charge is linked to (#15), if any.</summary>
    public Guid? SubscriptionId { get; set; }
    /// <summary>The receipt matched to this charge (#20), if any.</summary>
    public Guid? ReceiptId { get; set; }
    /// <summary>The owner said this charge needs no receipt (#20).</summary>
    public bool NoReceiptNeeded { get; set; }
}

/// <summary>Category sums for one entity's account in one month. The empty key is uncategorized.</summary>
public sealed class CategoryMonth : ITenanted
{
    public string Id { get; set; } = "";
    public string? TenantId { get; set; }
    public Guid EntityId { get; set; }
    public Guid AccountId { get; set; }
    public string Period { get; set; } = "";
    public Dictionary<string, long> Cents { get; set; } = [];
    public Dictionary<string, int> Counts { get; set; } = [];
    /// <summary>Money in per category (positive lines only).</summary>
    public Dictionary<string, long> InCents { get; set; } = [];
    /// <summary>Money out per category (negative lines only, kept negative).</summary>
    public Dictionary<string, long> OutCents { get; set; } = [];

    public static string Key(Guid entityId, Guid accountId, string period) => $"{entityId:N}:{accountId:N}:{period}";

    public void Locate(Guid entityId, Guid accountId, string period)
    {
        Id = Key(entityId, accountId, period);
        EntityId = entityId;
        AccountId = accountId;
        Period = period;
    }
}

/// <summary>An entity's own categories, once edited. Until then it uses the defaults for its kind.</summary>
public sealed class CategorySet : ITenanted
{
    /// <summary>The entity id.</summary>
    public Guid Id { get; set; }
    public string? TenantId { get; set; }
    public List<string> Categories { get; set; } = [];
    public DateTimeOffset UpdatedAt { get; set; }
}
