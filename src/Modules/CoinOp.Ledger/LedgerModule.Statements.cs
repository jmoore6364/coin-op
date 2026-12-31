using System.Security.Cryptography;
using System.Text;
using CoinOp.Contracts.Ledger;
using CoinOp.Ledger.Statements;
using CoinOp.Ledger.Transactions;
using CoinOp.SharedKernel.Tenancy;
using JasperFx.Events.Projections;
using Marten;
using JasperFx;
using JasperFx.Events;
using Marten.Metadata;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Wolverine;
using Wolverine.Attributes;
using Wolverine.Marten;

namespace CoinOp.Ledger;

// Coins (#11): bank and card statement import. Rows go onto an account-period stream, one per account
// per month with a deterministic id, as StatementImported events. The AccountPeriod snapshot (inline)
// holds the rows and their hashes, so re-importing a file or an overlapping one skips what is already there.
// The uploaded file itself is never stored: it may carry the full account number.
public sealed partial class LedgerModule
{
    /// <summary>Statements are small; anything bigger is not a statement export.</summary>
    internal const int MaxStatementChars = 2_000_000;

    private static void ConfigureStatements(StoreOptions opts)
    {
        opts.Events.AddEventType<StatementImported>();
        opts.Projections.Snapshot<AccountPeriod>(SnapshotLifecycle.Inline);
        opts.Schema.For<AccountPeriod>().Index(x => x.AccountId);
        opts.Schema.For<ImportSettings>().Identity(x => x.Id);
        ConfigurePdfStatements(opts);
    }

    private static void MapStatementRoutes(RouteGroupBuilder group, RouteGroupBuilder accounts)
    {
        group.MapGet("/statement-presets", () => TypedResults.Ok(CsvPresets.All.ToList()))
            .WithName("ListCsvPresets");

        accounts.MapGet("/{id:guid}/import-settings", async Task<Results<Ok<ImportSettingsResponse>, NotFound>> (
            Guid id, ICurrentUser user, ILedgerStore store, CancellationToken ct) =>
        {
            await using var session = store.QuerySession(user.TenantId.Value);
            var account = await session.LoadAsync<Account>(id, ct);
            if (account is null || !user.CanAccess(new EntityId(account.EntityId))) return TypedResults.NotFound();
            var settings = await session.LoadAsync<ImportSettings>(id, ct);
            return TypedResults.Ok(new ImportSettingsResponse(settings?.Csv));
        }).WithName("GetImportSettings");

        accounts.MapPost("/{id:guid}/statements/preview", async Task<Results<Ok<StatementPreview>, NotFound, ValidationProblem>> (
            Guid id, StatementFileRequest request, ICurrentUser user, ILedgerStore store, CancellationToken ct) =>
        {
            await using var session = store.QuerySession(user.TenantId.Value);
            var account = await session.LoadAsync<Account>(id, ct);
            if (account is null || !user.CanAccess(new EntityId(account.EntityId))) return TypedResults.NotFound();
            if (Read(request, account.Id) is not { } read) return TypedResults.ValidationProblem(ValidateStatement(request));

            var existing = await ExistingHashes(session, account.Id, read.Rows, ct);
            var rows = read.Rows
                .Select(r => new PreviewRow(r.PostedOn, r.Description, r.AmountCents, r.IsKnown(existing)))
                .ToList();
            var already = rows.Count(r => r.AlreadyImported);
            return TypedResults.Ok(new StatementPreview(read.Format, rows, rows.Count - already, already, read.Problems));
        }).WithName("PreviewStatement");

        accounts.MapPost("/{id:guid}/statements", async Task<Results<Ok<StatementImportResult>, NotFound, ValidationProblem, ProblemHttpResult>> (
            Guid id, StatementFileRequest request, ICurrentUser user, ILedgerStore store, IMessageBus bus, CancellationToken ct) =>
        {
            var tenant = user.TenantId.Value;
            await using (var session = store.QuerySession(tenant))
            {
                var account = await session.LoadAsync<Account>(id, ct);
                if (account is null || !user.CanAccess(new EntityId(account.EntityId))) return TypedResults.NotFound();
                if (account.Status == AccountStatus.Closed) return AccountClosed();
            }
            if (Read(request, id) is not { } read) return TypedResults.ValidationProblem(ValidateStatement(request));
            if (read.Rows.Count == 0)
                return TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["content"] = ["No rows could be read from the file. Check the column mapping."] });

            // The rows are appended by a handler, so each new transaction's TransactionRecorded goes out through the outbox
            // in the same transaction (#40).
            ImportStatementRowsResult result;
            try
            {
                result = await bus.InvokeForTenantAsync<ImportStatementRowsResult>(tenant,
                    new ImportStatementRows(id, read.Rows, read.Format, read.Format == StatementFormat.Csv ? request.Csv : null), ct);
            }
            catch (Exception e) when (IsImportCollision(e) || IsImportCollision(e.InnerException))
            {
                return TypedResults.Problem(statusCode: StatusCodes.Status409Conflict, title: "Another import into this account finished first. Try again.");
            }

            return result.Outcome switch
            {
                ImportStatementRowsOutcome.NotFound => TypedResults.NotFound(),
                ImportStatementRowsOutcome.AccountClosed => AccountClosed(),
                // Nothing is saved: the whole file is refused, so it can be imported again once the month is reopened.
                ImportStatementRowsOutcome.MonthClosed => MonthClosed(result.ClosedMonth!),
                _ => TypedResults.Ok(new StatementImportResult(result.Imported, read.Rows.Count - result.Imported, read.Problems.Count, result.Periods ?? [])),
            };
        }).WithName("ImportStatement");

        MapPdfStatementRoutes(group, accounts);
    }

    /// <summary>What <see cref="AppendStatementRows"/> did. <see cref="ClosedMonth"/> is set when nothing was appended because of it.</summary>
    /// <see cref="Recorded"/> holds one <see cref="TransactionRecorded"/> for each new transaction, for the caller to publish.
    internal sealed record StatementAppend(int Imported, List<string> Periods, string? ClosedMonth, List<TransactionRecorded> Recorded);

    private static ProblemHttpResult AccountClosed() =>
        TypedResults.Problem(statusCode: StatusCodes.Status409Conflict, title: "Reopen the account before importing into it.");

    private static bool IsImportCollision(Exception? e) => e is ConcurrencyException or ExistingStreamIdCollisionException;

    /// <summary>
    /// The one way statement rows enter the ledger (#11; PDF statements too, #21): rows not already in their
    /// account-month are appended as StatementImported, one event per month. When any month that would change is
    /// closed, nothing at all is appended. The caller saves the session.
    /// </summary>
    internal static async Task<StatementAppend> AppendStatementRows(
        IDocumentSession session, Account account, List<PreparedRow> rows, StatementFormat format, DateTimeOffset now, CancellationToken ct)
    {
        var plan = new List<(IEventStream<AccountPeriod> Stream, string Period, List<StatementRow> Fresh)>();
        foreach (var group in rows.GroupBy(r => r.Period).OrderBy(g => g.Key))
        {
            var stream = await session.Events.FetchForWriting<AccountPeriod>(AccountPeriod.StreamId(account.Id, group.Key), ct);
            var known = stream.Aggregate?.Hashes() ?? [];
            var fresh = group.Where(r => !r.IsKnown(known))
                .Select(r => new StatementRow(r.PostedOn, r.Description, r.AmountCents, r.Hash, r.IdHash))
                .ToList();
            if (fresh.Count == 0) continue;
            if (stream.Aggregate?.Closed == true) return new StatementAppend(0, [], group.Key, []);
            plan.Add((stream, group.Key, fresh));
        }

        foreach (var (stream, period, fresh) in plan)
            stream.AppendOne(new StatementImported(account.Id, account.EntityId, period, format, now, fresh));
        var recorded = plan.SelectMany(p => p.Fresh).Select(r => new TransactionRecorded(session.TenantId, account.EntityId, account.Id,
            TransactionIds.For(account.Id, r.Hash), r.PostedOn, r.AmountCents, r.Description, now)).ToList();
        return new StatementAppend(plan.Sum(p => p.Fresh.Count), plan.Select(p => p.Period).ToList(), null, recorded);
    }

    private sealed record ReadStatement(StatementFormat Format, List<PreparedRow> Rows, List<RowProblem> Problems);

    /// <summary>Parses, masks and hashes the file. Null when the request itself is invalid.</summary>
    private static ReadStatement? Read(StatementFileRequest request, Guid accountId)
    {
        if (ValidateStatement(request).Count > 0) return null;
        var importer = request.Format is { } f ? StatementImporters.For(f) : StatementImporters.Detect(request.FileName, request.Content);
        var parsed = importer.Parse(request.Content, request.Csv);
        return new ReadStatement(parsed.Format, StatementRows.Prepare(accountId, parsed.Rows), parsed.Problems);
    }

    internal static Dictionary<string, string[]> ValidateStatement(StatementFileRequest request)
    {
        var errors = new Dictionary<string, string[]>();
        if (string.IsNullOrWhiteSpace(request.Content)) errors["content"] = ["Choose a statement file."];
        else if (request.Content.Length > MaxStatementChars) errors["content"] = ["The file is too big for a statement (2 MB at most)."];
        // PDF statements are uploaded as files and read by the intake worker (#21), not sent as text.
        if (request.Format is { } f && f is not (StatementFormat.Csv or StatementFormat.Ofx)) errors["format"] = ["Pick CSV or OFX/QFX."];
        if (errors.Count > 0) return errors;

        var format = request.Format ?? StatementImporters.Detect(request.FileName, request.Content).Format;
        if (format == StatementFormat.Csv)
            foreach (var (key, value) in CsvStatementImporter.Validate(request.Csv)) errors[key] = value;
        return errors;
    }

    private static async Task<HashSet<string>> ExistingHashes(IQuerySession session, Guid accountId, List<PreparedRow> rows, CancellationToken ct)
    {
        var ids = rows.Select(r => r.Period).Distinct().Select(p => AccountPeriod.StreamId(accountId, p)).ToArray();
        if (ids.Length == 0) return [];
        var periods = await session.LoadManyAsync<AccountPeriod>(ct, ids);
        return [.. periods.SelectMany(p => p.Hashes())];
    }
}

public sealed record StatementFileRequest(
    // Only used to tell CSV from OFX/QFX. Never stored.
    string? FileName,
    string Content,
    // Leave out to detect it from the file.
    StatementFormat? Format,
    CsvMapping? Csv);

public sealed record PreviewRow(DateOnly PostedOn, string Description, long AmountCents, bool AlreadyImported);

public sealed record StatementPreview(StatementFormat Format, List<PreviewRow> Rows, int NewCount, int AlreadyImportedCount, List<RowProblem> Problems);

public sealed record StatementImportResult(int Imported, int Skipped, int Unreadable, List<string> Periods);

public sealed record ImportSettingsResponse(CsvMapping? Csv);

/// <summary>
/// A row on an account statement. Negative cents = money out. <paramref name="Hash"/> is the same whatever the file's
/// format; <paramref name="IdHash"/> is a second key from the bank's own transaction id, when the file had one.
/// </summary>
public sealed record StatementRow(DateOnly PostedOn, string Description, long AmountCents, string Hash, string? IdHash = null);

/// <summary>Rows from one statement file landing in one account-month.</summary>
public sealed record StatementImported(
    Guid AccountId,
    Guid EntityId,
    string Period,
    StatementFormat Source,
    DateTimeOffset ImportedAt,
    List<StatementRow> Rows);

/// <summary>An account's month: the stream every statement row for that month is appended to.</summary>
public sealed class AccountPeriod : ITenanted
{
    public Guid Id { get; set; }
    public string? TenantId { get; set; }
    public Guid AccountId { get; set; }
    public Guid EntityId { get; set; }
    /// <summary>yyyy-MM.</summary>
    public string Period { get; set; } = "";
    public List<StatementRow> Rows { get; set; } = [];

    // Reconciliation (#14).
    /// <summary>The opening balance entered for this month. Null = carried from the month before.</summary>
    public long? OpeningCents { get; set; }
    public long? StatementEndingCents { get; set; }
    /// <summary>Marked reconciled; cleared again by new rows or a new statement balance.</summary>
    public bool Reconciled { get; set; }
    public DateTimeOffset? ReconciledAt { get; set; }
    public bool Closed { get; set; }
    public DateTimeOffset? ClosedAt { get; set; }
    /// <summary>Why it was last reopened.</summary>
    public string? ReopenReason { get; set; }

    public void Apply(StatementImported e)
    {
        Locate(e.AccountId, e.EntityId, e.Period);
        Rows.AddRange(e.Rows);
        Unreconcile();
    }

    public void Apply(StatementBalanceEntered e)
    {
        Locate(e.AccountId, e.EntityId, e.Period);
        if (e.OpeningCents is { } opening) OpeningCents = opening;
        StatementEndingCents = e.EndingCents;
        Unreconcile();
    }

    public void Apply(PeriodReconciled e)
    {
        Reconciled = true;
        ReconciledAt = e.At;
    }

    public void Apply(PeriodClosed e)
    {
        Closed = true;
        ClosedAt = e.At;
    }

    // Still reconciled: reopening alone changes no balance.
    public void Apply(PeriodReopened e)
    {
        Closed = false;
        ClosedAt = null;
        ReopenReason = e.Reason;
    }

    private void Locate(Guid accountId, Guid entityId, string period)
    {
        AccountId = accountId;
        EntityId = entityId;
        Period = period;
    }

    private void Unreconcile()
    {
        Reconciled = false;
        ReconciledAt = null;
    }

    /// <summary>The month's rows added up: what it moved the account's cash balance by.</summary>
    public long ActivityCents() => Rows.Sum(r => r.AmountCents);

    /// <summary>Every key the month's rows are known by: their hashes, and the bank's ids where there were any.</summary>
    public HashSet<string> Hashes() => [.. Rows.Select(r => r.Hash), .. Rows.Where(r => r.IdHash is not null).Select(r => r.IdHash!)];

    /// <summary>The same account and month always give the same stream id.</summary>
    public static Guid StreamId(Guid accountId, string period)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"coinop:ledger:account-period:{accountId:N}:{period}"));
        var bytes = hash[..16];
        bytes[6] = (byte)((bytes[6] & 0x0F) | 0x80); // version 8: name-based, custom hash
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80); // RFC 4122 variant
        return new Guid(bytes, bigEndian: true);
    }
}

/// <summary>How to read an account's statement CSV, remembered from its last import.</summary>
public sealed class ImportSettings : ITenanted
{
    /// <summary>The account id.</summary>
    public Guid Id { get; set; }
    public string? TenantId { get; set; }
    public Guid EntityId { get; set; }
    public CsvMapping? Csv { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>Append statement rows to an account (a CSV or OFX import). Run for the account's tenant.</summary>
/// <param name="Csv">The CSV mapping that read the file, remembered for the account's next CSV.</param>
public sealed record ImportStatementRows(Guid AccountId, List<PreparedRow> Rows, StatementFormat Format, CsvMapping? Csv);

public enum ImportStatementRowsOutcome
{
    Done,
    NotFound,
    AccountClosed,
    MonthClosed,
}

public sealed record ImportStatementRowsResult(ImportStatementRowsOutcome Outcome, int Imported = 0, List<string>? Periods = null, string? ClosedMonth = null);

[MartenStore(typeof(ILedgerStore))]
public static class ImportStatementRowsHandler
{
    /// <summary>
    /// Appends the rows not already there (see <see cref="LedgerModule.AppendStatementRows"/>) and returns a
    /// <see cref="TransactionRecorded"/> for each new transaction, sent through the outbox when the rows are saved.
    /// </summary>
    [Transactional]
    public static async Task<(ImportStatementRowsResult, OutgoingMessages)> Handle(
        ImportStatementRows command, IDocumentSession session, TimeProvider clock, CancellationToken ct)
    {
        var messages = new OutgoingMessages();
        var account = await session.LoadAsync<Account>(command.AccountId, ct);
        if (account is null) return (new(ImportStatementRowsOutcome.NotFound), messages);
        if (account.Status == AccountStatus.Closed) return (new(ImportStatementRowsOutcome.AccountClosed), messages);

        var now = clock.GetUtcNow();
        var appended = await LedgerModule.AppendStatementRows(session, account, command.Rows, command.Format, now, ct);
        if (appended.ClosedMonth is { } month) return (new(ImportStatementRowsOutcome.MonthClosed, ClosedMonth: month), messages);

        // The mapping that worked is remembered for this account's next CSV.
        if (command.Csv is not null)
            session.Store(new ImportSettings { Id = account.Id, EntityId = account.EntityId, Csv = command.Csv, UpdatedAt = now });
        messages.AddRange(appended.Recorded);
        return (new(ImportStatementRowsOutcome.Done, appended.Imported, appended.Periods), messages);
    }
}
