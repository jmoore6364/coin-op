using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using CoinOp.SharedKernel.Tenancy;
using Marten;
using Marten.Metadata;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;

namespace CoinOp.Ledger;

// Coins: the bank and card accounts each entity owns. Plain Marten documents in the "ledger" schema;
// what happens in them (statements, transactions) is event sourced on top of these, from #11 on.
// Money never mixes between entities, so every query names one entity: there is no "All" view here.
public sealed partial class LedgerModule
{
    static partial void ConfigureStore(StoreOptions opts)
    {
        opts.Schema.For<Account>()
            .Identity(x => x.Id)
            .Index(x => x.EntityId);
        ConfigureStatements(opts);
        ConfigureTransactions(opts);
        ConfigureTransfers(opts);
        ConfigurePeriods(opts);
        ConfigureSubscriptionLinks(opts);
        ConfigureReceiptMatches(opts);
        ConfigureBackfill(opts);
    }

    static partial void MapRoutes(RouteGroupBuilder group)
    {
        var accounts = group.MapGroup("/accounts");

        accounts.MapGet("/", async Task<Results<Ok<List<AccountResponse>>, ProblemHttpResult>> (
            Guid entityId, bool? includeClosed, ICurrentUser user, ILedgerStore store, CancellationToken ct) =>
        {
            if (!user.CanAccess(new EntityId(entityId))) return NotYourPlayer();

            await using var session = store.QuerySession(user.TenantId.Value);
            // Status and kind are sorted and filtered here: the enums are stored as strings. One entity's list is small.
            var list = await session.Query<Account>().Where(a => a.EntityId == entityId).ToListAsync(ct);
            return TypedResults.Ok(list
                .Where(a => includeClosed == true || a.Status == AccountStatus.Open)
                .OrderBy(a => a.Status)
                .ThenBy(a => a.Kind)
                .ThenBy(a => a.Name, StringComparer.OrdinalIgnoreCase)
                .Select(AccountResponse.From)
                .ToList());
        }).WithName("ListAccounts");

        accounts.MapGet("/{id:guid}", async Task<Results<Ok<AccountResponse>, NotFound>> (
            Guid id, ICurrentUser user, ILedgerStore store, CancellationToken ct) =>
        {
            await using var session = store.QuerySession(user.TenantId.Value);
            var account = await session.LoadAsync<Account>(id, ct);
            return account is null || !user.CanAccess(new EntityId(account.EntityId))
                ? TypedResults.NotFound()
                : TypedResults.Ok(AccountResponse.From(account));
        }).WithName("GetAccount");

        accounts.MapPost("/", async Task<Results<Created<AccountResponse>, ValidationProblem, ProblemHttpResult>> (
            CreateAccountRequest request, ICurrentUser user, ILedgerStore store, TimeProvider clock, CancellationToken ct) =>
        {
            if (!user.CanAccess(new EntityId(request.EntityId))) return NotYourPlayer();
            var errors = Validate(request.Details);
            if (errors.Count > 0) return TypedResults.ValidationProblem(errors);

            await using var session = store.LightweightSession(user.TenantId.Value);
            if (await IsDuplicate(session, request.EntityId, request.Details, except: null, ct)) return AlreadyThere();

            var now = clock.GetUtcNow();
            var account = new Account { Id = Guid.CreateVersion7(), EntityId = request.EntityId, CreatedAt = now };
            account.Apply(request.Details, now);
            session.Store(account);
            await session.SaveChangesAsync(ct);

            return TypedResults.Created($"/api/ledger/accounts/{account.Id}", AccountResponse.From(account));
        }).WithName("CreateAccount");

        accounts.MapPut("/{id:guid}", async Task<Results<Ok<AccountResponse>, NotFound, ValidationProblem, ProblemHttpResult>> (
            Guid id, AccountDetails request, ICurrentUser user, ILedgerStore store, TimeProvider clock, CancellationToken ct) =>
        {
            var errors = Validate(request);
            if (errors.Count > 0) return TypedResults.ValidationProblem(errors);

            await using var session = store.LightweightSession(user.TenantId.Value);
            var account = await session.LoadAsync<Account>(id, ct);
            if (account is null || !user.CanAccess(new EntityId(account.EntityId))) return TypedResults.NotFound();
            if (await IsDuplicate(session, account.EntityId, request, except: id, ct)) return AlreadyThere();

            account.Apply(request, clock.GetUtcNow());
            session.Store(account);
            await session.SaveChangesAsync(ct);
            return TypedResults.Ok(AccountResponse.From(account));
        }).WithName("UpdateAccount");

        // Closing keeps the account and its history; it only drops out of the open list.
        accounts.MapPost("/{id:guid}/close", (Guid id, ICurrentUser user, ILedgerStore store, TimeProvider clock, CancellationToken ct) =>
            SetStatus(id, AccountStatus.Closed, user, store, clock, ct)).WithName("CloseAccount");

        accounts.MapPost("/{id:guid}/reopen", (Guid id, ICurrentUser user, ILedgerStore store, TimeProvider clock, CancellationToken ct) =>
            SetStatus(id, AccountStatus.Open, user, store, clock, ct)).WithName("ReopenAccount");

        MapStatementRoutes(group, accounts);
        MapPeriodRoutes(accounts);
        MapTransactionRoutes(group);
        MapHomeRoutes(group);
        MapExportRoutes(group);
    }

    private static async Task<Results<Ok<AccountResponse>, NotFound>> SetStatus(
        Guid id, AccountStatus status, ICurrentUser user, ILedgerStore store, TimeProvider clock, CancellationToken ct)
    {
        await using var session = store.LightweightSession(user.TenantId.Value);
        var account = await session.LoadAsync<Account>(id, ct);
        if (account is null || !user.CanAccess(new EntityId(account.EntityId))) return TypedResults.NotFound();

        account.SetStatus(status, clock.GetUtcNow());
        session.Store(account);
        await session.SaveChangesAsync(ct);
        return TypedResults.Ok(AccountResponse.From(account));
    }

    /// <summary>The same kind of account ending in the same four digits, for the same entity.</summary>
    private static async Task<bool> IsDuplicate(IQuerySession session, Guid entityId, AccountDetails d, Guid? except, CancellationToken ct)
    {
        var last4 = d.Last4.Trim();
        var sameEntity = await session.Query<Account>().Where(a => a.EntityId == entityId && a.Last4 == last4).ToListAsync(ct);
        return sameEntity.Any(a => a.Kind == d.Kind && a.Id != except);
    }

    private static ProblemHttpResult NotYourPlayer() =>
        TypedResults.Problem(statusCode: StatusCodes.Status403Forbidden, title: "That player is not on this account.");

    private static ProblemHttpResult AlreadyThere() =>
        TypedResults.Problem(statusCode: StatusCodes.Status409Conflict, title: "That player already has this kind of account ending in those digits.");

    internal static Dictionary<string, string[]> Validate(AccountDetails d)
    {
        var errors = new Dictionary<string, string[]>();
        if (string.IsNullOrWhiteSpace(d.Name)) errors["name"] = ["Name is required."];
        else if (d.Name.Trim().Length > 60) errors["name"] = ["Name must be 60 characters or fewer."];
        if (d.Institution?.Trim().Length > 80) errors["institution"] = ["Bank or card issuer must be 80 characters or fewer."];
        if (!Enum.IsDefined(d.Kind)) errors["kind"] = ["Pick checking, savings or credit card."];
        // Only the last four digits are ever kept. Anything else is refused, and never echoed back.
        if (!Last4Pattern().IsMatch(d.Last4 ?? "")) errors["last4"] = ["Enter only the last four digits of the account number."];
        return errors;
    }

    [GeneratedRegex(@"^\s*\d{4}\s*$")]
    private static partial Regex Last4Pattern();
}

[JsonConverter(typeof(JsonStringEnumConverter<AccountKind>))]
public enum AccountKind
{
    Checking,
    Savings,
    CreditCard,
}

[JsonConverter(typeof(JsonStringEnumConverter<AccountStatus>))]
public enum AccountStatus
{
    Open,
    Closed,
}

/// <summary>What you can set on an account. The entity is fixed when it is created.</summary>
public sealed record AccountDetails(string Name, AccountKind Kind, string? Institution, string Last4);

public sealed record CreateAccountRequest(Guid EntityId, AccountDetails Details);

public sealed record AccountResponse(
    Guid Id,
    Guid EntityId,
    string Name,
    AccountKind Kind,
    string? Institution,
    string Last4,
    string Currency,
    AccountStatus Status,
    DateTimeOffset? ClosedAt)
{
    public static AccountResponse From(Account a) =>
        new(a.Id, a.EntityId, a.Name, a.Kind, a.Institution, a.Last4, a.Currency, a.Status, a.ClosedAt);
}

/// <summary>A bank or card account. Holds the last four digits of its number and nothing more of it.</summary>
public sealed class Account : ITenanted
{
    public Guid Id { get; set; }
    public string? TenantId { get; set; }
    public Guid EntityId { get; set; }
    /// <summary>Your own name for it, such as "Operating" or "Everyday card".</summary>
    public string Name { get; set; } = "";
    public AccountKind Kind { get; set; }
    public string? Institution { get; set; }
    public string Last4 { get; set; } = "";
    public string Currency { get; set; } = "USD";
    public AccountStatus Status { get; set; } = AccountStatus.Open;
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public DateTimeOffset? ClosedAt { get; set; }

    public void Apply(AccountDetails d, DateTimeOffset now)
    {
        Name = d.Name.Trim();
        Kind = d.Kind;
        Institution = string.IsNullOrWhiteSpace(d.Institution) ? null : d.Institution.Trim();
        Last4 = d.Last4.Trim();
        UpdatedAt = now;
    }

    public void SetStatus(AccountStatus status, DateTimeOffset now)
    {
        if (Status == status) return;
        Status = status;
        ClosedAt = status == AccountStatus.Closed ? now : null;
        UpdatedAt = now;
    }
}
