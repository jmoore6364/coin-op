using CoinOp.Ledger.Transfers;
using CoinOp.SharedKernel.Tenancy;
using JasperFx;
using JasperFx.Events;
using JasperFx.Events.Projections;
using Marten;
using Marten.Metadata;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;

namespace CoinOp.Ledger;

// Coins (#13): typed transfers, the only place money crosses between a business and Personal.
// Each transfer is its own stream, started with one TransferRecorded event that carries both sides, so the
// business and Personal halves are written together or not at all. The category totals projection fans it
// out into one line per entity, so each entity's totals still show only its own side.
public sealed partial class LedgerModule
{
    /// <summary>Transfers have no bank account: their totals are kept under this one.</summary>
    public static readonly Guid TransferAccountId = Guid.Empty;

    private static void ConfigureTransfers(StoreOptions opts)
    {
        opts.Events.AddEventType<TransferRecorded>();
        opts.Events.AddEventType<ReimbursementPaid>();
        opts.Projections.Snapshot<Transfer>(SnapshotLifecycle.Inline);
        opts.Schema.For<Transfer>()
            .Index(x => x.BusinessEntityId)
            .Index(x => x.PersonalEntityId);
        opts.Schema.For<MileageRateSet>().Identity(x => x.Id);
    }

    private static void MapTransferRoutes(RouteGroupBuilder group, RouteGroupBuilder transactions)
    {
        var transfers = group.MapGroup("/transfers");

        transfers.MapGet("/", async Task<Results<Ok<List<TransferResponse>>, ProblemHttpResult>> (
            Guid entityId, bool? owedOnly, ICurrentUser user, ILedgerStore store, CancellationToken ct) =>
        {
            if (Player(user, entityId) is null) return NotYourPlayer();
            await using var session = store.QuerySession(user.TenantId.Value);
            var list = await session.Query<Transfer>()
                .Where(t => t.BusinessEntityId == entityId || t.PersonalEntityId == entityId)
                .ToListAsync(ct);
            // Status is filtered here: enums are stored as strings.
            // The same rule as reading one transfer: both sides must be on the user's account.
            return TypedResults.Ok(list
                .Where(t => CanSee(user, t))
                .Where(t => owedOnly != true || t.Status == TransferStatus.Owed)
                .OrderByDescending(t => t.On)
                .ThenByDescending(t => t.RecordedAt)
                .Select(TransferResponse.From)
                .ToList());
        }).WithName("ListTransfers");

        transfers.MapGet("/{id:guid}", async Task<Results<Ok<TransferResponse>, NotFound>> (
            Guid id, ICurrentUser user, ILedgerStore store, CancellationToken ct) =>
        {
            await using var session = store.QuerySession(user.TenantId.Value);
            var t = await session.LoadAsync<Transfer>(id, ct);
            return t is null || !CanSee(user, t) ? TypedResults.NotFound() : TypedResults.Ok(TransferResponse.From(t));
        }).WithName("GetTransfer");

        transfers.MapPost("/", async Task<Results<Created<TransferResponse>, ValidationProblem, ProblemHttpResult>> (
            CreateTransferRequest request, ICurrentUser user, ILedgerStore store, TimeProvider clock, CancellationToken ct) =>
        {
            if (Player(user, request.BusinessEntityId) is not { } business || Player(user, request.PersonalEntityId) is not { } personal)
                return NotYourPlayer();

            await using var session = store.LightweightSession(user.TenantId.Value);
            var errors = ValidateTransfer(request, business, personal);
            long amount = request.AmountCents ?? 0;
            MileageRate? rate = null;
            if (errors.Count == 0 && request.Kind == TransferKind.Mileage)
            {
                rate = TransferRules.RateOn(await MileageRates(session, ct), request.On);
                if (rate is null) errors["on"] = ["No mileage rate applies on that day. Add one that starts on or before it."];
                else amount = TransferRules.MileageCents(request.Miles!.Value, rate.CentsPerMile);
            }
            if (errors.Count > 0) return TypedResults.ValidationProblem(errors);

            var e = new TransferRecorded(Guid.CreateVersion7(), request.Kind, business.Id.Value, personal.Id.Value, request.On, amount,
                request.Kind == TransferKind.Mileage ? request.Miles : null, rate?.CentsPerMile, CleanMemo(request.Memo), null, clock.GetUtcNow());
            session.Events.StartStream<Transfer>(e.TransferId, e);
            await session.SaveChangesAsync(ct);

            var saved = await session.LoadAsync<Transfer>(e.TransferId, ct);
            return TypedResults.Created($"/api/ledger/transfers/{e.TransferId}", TransferResponse.From(saved!));
        }).WithName("CreateTransfer");

        transfers.MapPost("/{id:guid}/paid", async Task<Results<Ok<TransferResponse>, NotFound, ValidationProblem, ProblemHttpResult>> (
            Guid id, MarkPaidRequest request, ICurrentUser user, ILedgerStore store, TimeProvider clock, CancellationToken ct) =>
        {
            await using var session = store.LightweightSession(user.TenantId.Value);
            var stream = await session.Events.FetchForWriting<Transfer>(id, ct);
            if (stream.Aggregate is not { } t || !CanSee(user, t)) return TypedResults.NotFound();
            if (t.Status != TransferStatus.Owed)
                return TypedResults.Problem(statusCode: StatusCodes.Status409Conflict,
                    title: t.Status == TransferStatus.Paid ? "That reimbursement is already paid." : "Only a reimbursement or mileage can be paid.");

            // Left out: today, or the transfer's own day when that is still ahead (a reimbursement is never paid before it is owed).
            var today = DateOnly.FromDateTime(clock.GetLocalNow().DateTime);
            var paidOn = request.PaidOn ?? (today < t.On ? t.On : today);
            if (paidOn < t.On)
                return TypedResults.ValidationProblem(new Dictionary<string, string[]>
                {
                    ["paidOn"] = [$"It can't be paid before the day it was owed ({t.On:yyyy-MM-dd})."],
                });
            stream.AppendOne(new ReimbursementPaid(id, paidOn, clock.GetUtcNow()));
            try
            {
                await session.SaveChangesAsync(ct);
            }
            catch (ConcurrencyException)
            {
                return TypedResults.Problem(statusCode: StatusCodes.Status409Conflict, title: "That reimbursement just changed. Reload and try again.");
            }
            return TypedResults.Ok(TransferResponse.From((await session.LoadAsync<Transfer>(id, ct))!));
        }).WithName("MarkTransferPaid");

        group.MapGet("/mileage-rates", async Task<Ok<MileageRatesResponse>> (ICurrentUser user, ILedgerStore store, CancellationToken ct) =>
        {
            await using var session = store.QuerySession(user.TenantId.Value);
            var set = await session.LoadAsync<MileageRateSet>(MileageRateSet.TheId, ct);
            return TypedResults.Ok(new MileageRatesResponse(set?.Rates ?? [TransferRules.PlaceholderRate], set is null));
        }).WithName("GetMileageRates");

        group.MapPut("/mileage-rates", async Task<Results<Ok<MileageRatesResponse>, ValidationProblem>> (
            MileageRatesRequest request, ICurrentUser user, ILedgerStore store, TimeProvider clock, CancellationToken ct) =>
        {
            var (rates, errors) = TransferRules.CleanRates(request.Rates);
            if (errors.Count > 0) return TypedResults.ValidationProblem(errors);
            // Transfers already recorded keep the rate they were worked out with.
            await using var session = store.LightweightSession(user.TenantId.Value);
            session.Store(new MileageRateSet { Rates = rates, UpdatedAt = clock.GetUtcNow() });
            await session.SaveChangesAsync(ct);
            return TypedResults.Ok(new MileageRatesResponse(rates, false));
        }).WithName("UpdateMileageRates");

        // A business cost paid on a personal card: the charge stays on Personal's card, and the business owes it back.
        transactions.MapPost("/{id:guid}/business-charge", async Task<Results<Created<TransferResponse>, NotFound, ValidationProblem, ProblemHttpResult>> (
            Guid id, BusinessChargeRequest request, ICurrentUser user, ILedgerStore store, TimeProvider clock, CancellationToken ct) =>
        {
            await using var session = store.LightweightSession(user.TenantId.Value);
            var t = await session.LoadAsync<LedgerTransaction>(id, ct);
            if (t is null || !user.CanAccess(new EntityId(t.EntityId))) return TypedResults.NotFound();
            if (Player(user, request.BusinessEntityId) is not { } business) return NotYourPlayer();

            var personal = Player(user, t.EntityId)!;
            var errors = new Dictionary<string, string[]>();
            if (business.Kind != EntityKind.Business) errors["businessEntityId"] = ["Pick a business to owe the reimbursement."];
            if (personal.Kind != EntityKind.Personal || t.HomeEntityId != t.EntityId)
                errors["transaction"] = ["Only a charge on a Personal account can become a business charge."];
            else if (t.AmountCents >= 0) errors["transaction"] = ["Only a charge (money out) can become a business charge."];
            if (request.Memo?.Trim().Length > TransferRules.MaxMemoLength) errors["memo"] = [$"Keep the note to {TransferRules.MaxMemoLength} characters."];
            if (errors.Count > 0) return TypedResults.ValidationProblem(errors);

            // It changes what the month's charge counts as, so a closed month refuses it like a recategorize.
            if (RefuseIfClosed(await session.LoadAsync<AccountPeriod>(AccountPeriod.StreamId(t.AccountId, t.Period), ct)) is { } closed) return closed;

            var transferId = TransferRules.ReimbursementIdFor(t.Id);
            if (await session.LoadAsync<Transfer>(transferId, ct) is not null) return AlreadyReimbursed();

            var e = new TransferRecorded(transferId, TransferKind.Reimbursement, business.Id.Value, personal.Id.Value, t.PostedOn, -t.AmountCents,
                null, null, CleanMemo(request.Memo) ?? t.Description, t.Id, clock.GetUtcNow());
            session.Events.StartStream<Transfer>(transferId, e);
            try
            {
                await session.SaveChangesAsync(ct);
            }
            catch (Exception ex) when (ex is ExistingStreamIdCollisionException or ConcurrencyException)
            {
                return AlreadyReimbursed();
            }
            var saved = await session.LoadAsync<Transfer>(transferId, ct);
            return TypedResults.Created($"/api/ledger/transfers/{transferId}", TransferResponse.From(saved!));
        }).WithName("MarkBusinessCharge");
    }

    private static ProblemHttpResult AlreadyReimbursed() =>
        TypedResults.Problem(statusCode: StatusCodes.Status409Conflict, title: "That charge is already a reimbursement owed by a business.");

    private static bool CanSee(ICurrentUser user, Transfer t) =>
        user.CanAccess(new EntityId(t.BusinessEntityId)) && user.CanAccess(new EntityId(t.PersonalEntityId));

    private static async Task<IReadOnlyList<MileageRate>> MileageRates(IQuerySession session, CancellationToken ct) =>
        (await session.LoadAsync<MileageRateSet>(MileageRateSet.TheId, ct))?.Rates ?? [TransferRules.PlaceholderRate];

    private static string? CleanMemo(string? memo) => string.IsNullOrWhiteSpace(memo) ? null : memo.Trim();

    internal static Dictionary<string, string[]> ValidateTransfer(CreateTransferRequest r, EntityInfo business, EntityInfo personal)
    {
        var errors = new Dictionary<string, string[]>();
        if (!Enum.IsDefined(r.Kind)) errors["kind"] = ["Pick contribution, distribution, reimbursement or mileage."];
        if (business.Kind != EntityKind.Business) errors["businessEntityId"] = ["Pick a business for the business side."];
        if (personal.Kind != EntityKind.Personal) errors["personalEntityId"] = ["Pick Personal for the personal side."];
        if (r.On == default) errors["on"] = ["Enter the day of the transfer."];
        if (r.Kind == TransferKind.Mileage)
        {
            if (TransferRules.MilesProblem(r.Miles) is { } problem) errors["miles"] = [problem];
        }
        else if (r.AmountCents is not { } cents || cents <= 0) errors["amountCents"] = ["Enter an amount more than zero."];
        else if (cents > TransferRules.MaxAmountCents) errors["amountCents"] = ["That amount is too big for one transfer."];
        if (r.Memo?.Trim().Length > TransferRules.MaxMemoLength) errors["memo"] = [$"Keep the note to {TransferRules.MaxMemoLength} characters."];
        return errors;
    }
}

/// <param name="AmountCents">Leave out for mileage: it is worked out from the miles and the rate on that day.</param>
public sealed record CreateTransferRequest(
    TransferKind Kind,
    Guid BusinessEntityId,
    Guid PersonalEntityId,
    DateOnly On,
    long? AmountCents,
    decimal? Miles,
    string? Memo);

/// <param name="PaidOn">Leave out for today (or the transfer's own day, when that is later). Never before the transfer's day.</param>
public sealed record MarkPaidRequest(DateOnly? PaidOn);

public sealed record BusinessChargeRequest(Guid BusinessEntityId, string? Memo);

public sealed record MileageRatesRequest(List<MileageRate> Rates);

/// <param name="IsDefault">True while the placeholder rate is still in use (nothing saved yet).</param>
public sealed record MileageRatesResponse(List<MileageRate> Rates, bool IsDefault);

/// <param name="AmountCents">How much moved, always positive.</param>
/// <param name="BusinessCents">The business side: positive is money in for the business.</param>
/// <param name="PersonalCents">The Personal side. Always the opposite of the business side.</param>
public sealed record TransferResponse(
    Guid Id,
    TransferKind Kind,
    DateOnly On,
    Guid BusinessEntityId,
    Guid PersonalEntityId,
    long AmountCents,
    long BusinessCents,
    long PersonalCents,
    decimal? Miles,
    long? CentsPerMile,
    string? Memo,
    TransferStatus Status,
    DateOnly? PaidOn,
    Guid? SourceTransactionId)
{
    public static TransferResponse From(Transfer t)
    {
        var (business, personal) = TransferRules.Sides(t.Kind, t.AmountCents);
        return new(t.Id, t.Kind, t.On, t.BusinessEntityId, t.PersonalEntityId, t.AmountCents, business, personal,
            t.Miles, t.CentsPerMile, t.Memo, t.Status, t.PaidOn, t.SourceTransactionId);
    }
}

/// <summary>
/// A transfer between a business and Personal, with both sides in the one event. Mileage carries the miles and
/// the rate it was worked out with; a business charge carries the personal-card transaction it came from.
/// </summary>
public sealed record TransferRecorded(
    Guid TransferId,
    TransferKind Kind,
    Guid BusinessEntityId,
    Guid PersonalEntityId,
    DateOnly On,
    long AmountCents,
    decimal? Miles,
    long? CentsPerMile,
    string? Memo,
    Guid? SourceTransactionId,
    DateTimeOffset At);

/// <summary>The business paid back a reimbursement or mileage. It changes neither side's totals.</summary>
public sealed record ReimbursementPaid(Guid TransferId, DateOnly PaidOn, DateTimeOffset At);

/// <summary>A transfer as it stands. The snapshot of its own stream.</summary>
public sealed class Transfer : ITenanted
{
    public Guid Id { get; set; }
    public string? TenantId { get; set; }
    public TransferKind Kind { get; set; }
    public Guid BusinessEntityId { get; set; }
    public Guid PersonalEntityId { get; set; }
    public DateOnly On { get; set; }
    public long AmountCents { get; set; }
    public decimal? Miles { get; set; }
    public long? CentsPerMile { get; set; }
    public string? Memo { get; set; }
    public Guid? SourceTransactionId { get; set; }
    public TransferStatus Status { get; set; }
    public DateOnly? PaidOn { get; set; }
    public DateTimeOffset RecordedAt { get; set; }

    public void Apply(TransferRecorded e)
    {
        Id = e.TransferId;
        Kind = e.Kind;
        BusinessEntityId = e.BusinessEntityId;
        PersonalEntityId = e.PersonalEntityId;
        On = e.On;
        AmountCents = e.AmountCents;
        Miles = e.Miles;
        CentsPerMile = e.CentsPerMile;
        Memo = e.Memo;
        SourceTransactionId = e.SourceTransactionId;
        Status = TransferRules.StartingStatus(e.Kind);
        RecordedAt = e.At;
    }

    public void Apply(ReimbursementPaid e)
    {
        Status = TransferStatus.Paid;
        PaidOn = e.PaidOn;
    }
}

/// <summary>The account's mileage rates, once edited. Until then the placeholder rate applies.</summary>
public sealed class MileageRateSet : ITenanted
{
    public const string TheId = "mileage-rates";
    public string Id { get; set; } = TheId;
    public string? TenantId { get; set; }
    public List<MileageRate> Rates { get; set; } = [];
    public DateTimeOffset UpdatedAt { get; set; }
}
