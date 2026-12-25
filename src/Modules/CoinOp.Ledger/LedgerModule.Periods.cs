using System.Globalization;
using CoinOp.Ledger.Reconciliation;
using CoinOp.SharedKernel.Tenancy;
using JasperFx;
using JasperFx.Events;
using Marten;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;

namespace CoinOp.Ledger;

// Coins (#14): reconcile and close a month. Per account per month, the user enters the statement's ending balance;
// opening balance plus the month's imported rows must equal it to mark the month reconciled (PeriodReconciled).
// A reconciled month can be closed (PeriodClosed): imports, categorizing and moves into it are then refused until
// it is reopened with a reason (PeriodReopened). All of it lives on the same account-period stream as the rows.
// A month's opening balance is entered for the first month and carried from the month before after that.
public sealed partial class LedgerModule
{
    private static void ConfigurePeriods(StoreOptions opts)
    {
        opts.Events.AddEventType<StatementBalanceEntered>();
        opts.Events.AddEventType<PeriodReconciled>();
        opts.Events.AddEventType<PeriodClosed>();
        opts.Events.AddEventType<PeriodReopened>();
    }

    private static void MapPeriodRoutes(RouteGroupBuilder accounts)
    {
        accounts.MapGet("/{id:guid}/periods", async Task<Results<Ok<List<AccountPeriodResponse>>, NotFound>> (
            Guid id, ICurrentUser user, ILedgerStore store, CancellationToken ct) =>
        {
            await using var session = store.QuerySession(user.TenantId.Value);
            var account = await session.LoadAsync<Account>(id, ct);
            if (account is null || !user.CanAccess(new EntityId(account.EntityId))) return TypedResults.NotFound();

            var periods = await PeriodsOf(session, id, ct);
            var chain = PeriodBalances.Chain(periods.Select(Facts)).ToDictionary(b => b.Period);
            return TypedResults.Ok(periods
                .OrderByDescending(p => p.Period, StringComparer.Ordinal)
                .Select(p => AccountPeriodResponse.From(p, chain[p.Period]))
                .ToList());
        }).WithName("ListAccountPeriods");

        // The statement's ending balance, and the opening balance when the month has none to carry in.
        accounts.MapPut("/{id:guid}/periods/{month}/balance", async Task<Results<Ok<AccountPeriodResponse>, NotFound, ValidationProblem, ProblemHttpResult>> (
            Guid id, string month, StatementBalanceRequest request, ICurrentUser user, ILedgerStore store, TimeProvider clock, CancellationToken ct) =>
        {
            if (!MonthPattern().IsMatch(month)) return BadMonth();
            await using var session = store.LightweightSession(user.TenantId.Value);
            if (await LoadPeriod(session, id, month, user, ct) is not { } loaded) return TypedResults.NotFound();
            var (account, stream, others) = loaded;
            if (stream.Aggregate?.Closed == true) return MonthClosed(month);

            var errors = new Dictionary<string, string[]>();
            if (PeriodBalances.BalanceProblem(request.EndingCents, "ending balance") is { } ending) errors["endingCents"] = [ending];
            if (PeriodBalances.BalanceProblem(request.OpeningCents, "opening balance") is { } opening) errors["openingCents"] = [opening];
            if (request.OpeningCents is null && stream.Aggregate?.OpeningCents is null && PeriodBalances.CarriedInto(others.Select(Facts), month) is null)
                errors["openingCents"] = ["Enter the opening balance: there is no earlier month to carry it from."];
            if (errors.Count > 0) return TypedResults.ValidationProblem(errors);

            stream.AppendOne(new StatementBalanceEntered(account.Id, account.EntityId, month, request.OpeningCents, request.EndingCents, clock.GetUtcNow()));
            return await SavePeriod(session, account.Id, month, ct) is { } saved ? TypedResults.Ok(saved) : PeriodJustChanged();
        }).WithName("EnterStatementBalance");

        accounts.MapPost("/{id:guid}/periods/{month}/reconcile", async Task<Results<Ok<AccountPeriodResponse>, NotFound, ValidationProblem, ProblemHttpResult>> (
            Guid id, string month, ICurrentUser user, ILedgerStore store, TimeProvider clock, CancellationToken ct) =>
        {
            if (!MonthPattern().IsMatch(month)) return BadMonth();
            await using var session = store.LightweightSession(user.TenantId.Value);
            if (await LoadPeriod(session, id, month, user, ct) is not { } loaded) return TypedResults.NotFound();
            var (account, stream, others) = loaded;
            if (stream.Aggregate is not { } period || period.StatementEndingCents is null)
                return Conflict("Enter the statement's ending balance first.");
            if (period.Closed) return MonthClosed(month);

            var balance = BalanceOf(period, others);
            if (balance.Status == PeriodStatus.Reconciled) return TypedResults.Ok(AccountPeriodResponse.From(period, balance));
            if (balance.DifferenceCents is not 0)
                return Conflict(balance.DifferenceCents is { } d
                    ? $"The month is off by {Dollars(d)}: it can only be reconciled when the difference is zero."
                    : "The month has no opening balance yet.");

            stream.AppendOne(new PeriodReconciled(account.Id, account.EntityId, month, balance.OpeningCents!.Value, period.StatementEndingCents.Value, clock.GetUtcNow()));
            return await SavePeriod(session, account.Id, month, ct) is { } saved ? TypedResults.Ok(saved) : PeriodJustChanged();
        }).WithName("ReconcilePeriod");

        accounts.MapPost("/{id:guid}/periods/{month}/close", async Task<Results<Ok<AccountPeriodResponse>, NotFound, ValidationProblem, ProblemHttpResult>> (
            Guid id, string month, ICurrentUser user, ILedgerStore store, TimeProvider clock, CancellationToken ct) =>
        {
            if (!MonthPattern().IsMatch(month)) return BadMonth();
            await using var session = store.LightweightSession(user.TenantId.Value);
            if (await LoadPeriod(session, id, month, user, ct) is not { } loaded) return TypedResults.NotFound();
            var (account, stream, others) = loaded;
            if (stream.Aggregate is not { } period) return Conflict("Reconcile the month before closing it.");
            if (period.Closed) return Conflict($"{MonthName(month)} is already closed.");

            var balance = BalanceOf(period, others);
            if (balance.Status != PeriodStatus.Reconciled) return Conflict("Reconcile the month before closing it.");

            stream.AppendOne(new PeriodClosed(account.Id, account.EntityId, month, balance.ClosingCents!.Value, clock.GetUtcNow()));
            return await SavePeriod(session, account.Id, month, ct) is { } saved ? TypedResults.Ok(saved) : PeriodJustChanged();
        }).WithName("ClosePeriod");

        accounts.MapPost("/{id:guid}/periods/{month}/reopen", async Task<Results<Ok<AccountPeriodResponse>, NotFound, ValidationProblem, ProblemHttpResult>> (
            Guid id, string month, ReopenPeriodRequest request, ICurrentUser user, ILedgerStore store, TimeProvider clock, CancellationToken ct) =>
        {
            if (!MonthPattern().IsMatch(month)) return BadMonth();
            if (PeriodBalances.ReasonProblem(request.Reason) is { } problem)
                return TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["reason"] = [problem] });
            await using var session = store.LightweightSession(user.TenantId.Value);
            if (await LoadPeriod(session, id, month, user, ct) is not { } loaded) return TypedResults.NotFound();
            var (account, stream, _) = loaded;
            if (stream.Aggregate?.Closed != true) return Conflict($"{MonthName(month)} is not closed.");

            stream.AppendOne(new PeriodReopened(account.Id, account.EntityId, month, request.Reason.Trim(), clock.GetUtcNow()));
            return await SavePeriod(session, account.Id, month, ct) is { } saved ? TypedResults.Ok(saved) : PeriodJustChanged();
        }).WithName("ReopenPeriod");
    }

    /// <summary>The account, its month's stream ready to append to, and its other months for the balance chain.</summary>
    private static async Task<(Account Account, IEventStream<AccountPeriod> Stream, List<AccountPeriod> Others)?> LoadPeriod(
        IDocumentSession session, Guid accountId, string month, ICurrentUser user, CancellationToken ct)
    {
        var account = await session.LoadAsync<Account>(accountId, ct);
        if (account is null || !user.CanAccess(new EntityId(account.EntityId))) return null;
        var stream = await session.Events.FetchForWriting<AccountPeriod>(AccountPeriod.StreamId(accountId, month), ct);
        var others = (await PeriodsOf(session, accountId, ct)).Where(p => p.Period != month).ToList();
        return (account, stream, others);
    }

    private static async Task<List<AccountPeriod>> PeriodsOf(IQuerySession session, Guid accountId, CancellationToken ct) =>
        [.. await session.Query<AccountPeriod>().Where(p => p.AccountId == accountId).ToListAsync(ct)];

    private static PeriodFacts Facts(AccountPeriod p) =>
        new(p.Period, p.OpeningCents, p.ActivityCents(), p.StatementEndingCents, p.Reconciled, p.Closed);

    private static PeriodBalance BalanceOf(AccountPeriod period, IEnumerable<AccountPeriod> others) =>
        PeriodBalances.Chain([.. others.Select(Facts), Facts(period)]).Single(b => b.Period == period.Period);

    private static async Task<AccountPeriodResponse?> SavePeriod(IDocumentSession session, Guid accountId, string month, CancellationToken ct)
    {
        try
        {
            await session.SaveChangesAsync(ct);
        }
        catch (Exception e) when (e is ConcurrencyException or ExistingStreamIdCollisionException)
        {
            return null;
        }
        var periods = await PeriodsOf(session, accountId, ct);
        var period = periods.Single(p => p.Period == month);
        return AccountPeriodResponse.From(period, BalanceOf(period, periods.Where(p => p.Period != month)));
    }

    /// <summary>Null when the account's month is open to changes; otherwise the 409 to return.</summary>
    private static ProblemHttpResult? RefuseIfClosed(AccountPeriod? period) =>
        period?.Closed == true ? MonthClosed(period.Period) : null;

    private static ProblemHttpResult MonthClosed(string month) =>
        Conflict($"{MonthName(month)} is closed for this account. Reopen it to make changes.");

    private static ProblemHttpResult PeriodJustChanged() => Conflict("That month just changed. Reload and try again.");

    private static ProblemHttpResult Conflict(string title) =>
        TypedResults.Problem(statusCode: StatusCodes.Status409Conflict, title: title);

    private static string MonthName(string month) =>
        DateOnly.ParseExact(month + "-01", "yyyy-MM-dd", CultureInfo.InvariantCulture).ToString("MMMM yyyy", CultureInfo.InvariantCulture);

    private static string Dollars(long cents) => (cents / 100m).ToString("$#,##0.00;-$#,##0.00", CultureInfo.InvariantCulture);
}

/// <param name="OpeningCents">Leave out to keep the opening already entered, or to carry it from the month before.</param>
/// <param name="EndingCents">The statement's ending balance. On a card, what is owed is negative.</param>
public sealed record StatementBalanceRequest(long? OpeningCents, long EndingCents);

public sealed record ReopenPeriodRequest(string Reason);

/// <summary>One account's month: its cash balance and where it stands against the statement.</summary>
/// <param name="ClosingCents">The cash balance at the end of the month: opening plus the month's rows.</param>
/// <param name="DifferenceCents">Statement ending balance less the closing balance.</param>
public sealed record AccountPeriodResponse(
    Guid AccountId,
    string Period,
    int RowCount,
    long? OpeningCents,
    bool OpeningEntered,
    long ActivityCents,
    long? ClosingCents,
    long? StatementEndingCents,
    long? DifferenceCents,
    PeriodStatus Status,
    DateTimeOffset? ReconciledAt,
    DateTimeOffset? ClosedAt,
    string? ReopenReason)
{
    public static AccountPeriodResponse From(AccountPeriod p, PeriodBalance b) =>
        new(p.AccountId, p.Period, p.Rows.Count, b.OpeningCents, b.OpeningEntered, b.ActivityCents, b.ClosingCents,
            b.StatementEndingCents, b.DifferenceCents, b.Status, p.ReconciledAt, p.ClosedAt, p.ReopenReason);
}

/// <summary>The statement's ending balance for a month, and the opening balance when one is entered.</summary>
public sealed record StatementBalanceEntered(Guid AccountId, Guid EntityId, string Period, long? OpeningCents, long EndingCents, DateTimeOffset At);

/// <summary>Opening plus the month's rows equalled the statement's ending balance.</summary>
public sealed record PeriodReconciled(Guid AccountId, Guid EntityId, string Period, long OpeningCents, long EndingCents, DateTimeOffset At);

/// <summary>The month is closed: no more imports, categorizing or moves until it is reopened.</summary>
public sealed record PeriodClosed(Guid AccountId, Guid EntityId, string Period, long ClosingCents, DateTimeOffset At);

/// <summary>A closed month opened again for changes, and why.</summary>
public sealed record PeriodReopened(Guid AccountId, Guid EntityId, string Period, string Reason, DateTimeOffset At);
