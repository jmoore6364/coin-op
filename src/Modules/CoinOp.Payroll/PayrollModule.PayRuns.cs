using System.Text.Json.Serialization;
using CoinOp.SharedKernel.Tenancy;
using JasperFx;
using Marten;
using Marten.Metadata;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;

namespace CoinOp.Payroll;

// Payroll (#43): pay runs per entity, entered by hand or imported from the payroll provider's CSV export. Every route names the
// entity: one not on the account is 403, a pay run that is not that entity's (or does not exist) is 404. One pay run per pay
// date, employee label and gross pay (PayRunRules.Key): a second one is 409, and a re-import skips it. The uploaded file is never
// stored; only the columns the mapping names are read, and the mapping (column names only) is kept for next time.
public sealed partial class PayrollModule
{
    /// <summary>Payroll exports are small; anything bigger is not one.</summary>
    internal const int MaxImportChars = 2_000_000;

    static partial void ConfigureStore(StoreOptions opts)
    {
        opts.Schema.For<PayRun>()
            .Identity(x => x.Id)
            .Index(x => x.EntityId)
            .UseOptimisticConcurrency(true);
        opts.Schema.For<PayrollImportSettings>().Identity(x => x.Id);
        ConfigureIncomeStore(opts);
    }

    static partial void MapRoutes(RouteGroupBuilder group)
    {
        MapPayRunRoutes(group);
        MapImportRoutes(group);
        MapIncomeRoutes(group);
    }

    private static void MapPayRunRoutes(RouteGroupBuilder group)
    {
        var runs = group.MapGroup("/pay-runs");

        // Newest pay date first. With a year, only the pay runs paid in it.
        runs.MapGet("/", async Task<Results<Ok<List<PayRunResponse>>, ProblemHttpResult>> (
            Guid entityId, int? year, ICurrentUser user, IPayrollStore store, CancellationToken ct) =>
        {
            if (!user.CanAccess(new EntityId(entityId))) return NotYourEntity();
            await using var session = store.QuerySession(user.TenantId.Value);
            var query = session.Query<PayRun>().Where(r => r.EntityId == entityId);
            if (year is { } y)
            {
                var from = new DateOnly(Math.Clamp(y, 1, 9999), 1, 1);
                var to = new DateOnly(Math.Clamp(y, 1, 9999), 12, 31);
                query = query.Where(r => r.PayDate >= from && r.PayDate <= to);
            }
            var list = await query.ToListAsync(ct);
            return TypedResults.Ok(list.OrderByDescending(r => r.PayDate).ThenBy(r => r.EmployeeLabel, StringComparer.OrdinalIgnoreCase)
                .ThenByDescending(r => r.GrossCents).Select(PayRunResponse.From).ToList());
        }).WithName("ListPayRuns");

        runs.MapGet("/{id:guid}", async Task<Results<Ok<PayRunResponse>, NotFound, ProblemHttpResult>> (
            Guid id, Guid entityId, ICurrentUser user, IPayrollStore store, CancellationToken ct) =>
        {
            if (!user.CanAccess(new EntityId(entityId))) return NotYourEntity();
            await using var session = store.QuerySession(user.TenantId.Value);
            return await LoadPayRun(session, id, entityId, ct) is { } run ? TypedResults.Ok(PayRunResponse.From(run)) : TypedResults.NotFound();
        }).WithName("GetPayRun");

        runs.MapPost("/", async Task<Results<Created<PayRunResponse>, ValidationProblem, ProblemHttpResult>> (
            Guid entityId, PayRunDetails details, ICurrentUser user, IPayrollStore store, TimeProvider clock, CancellationToken ct) =>
        {
            if (!user.CanAccess(new EntityId(entityId))) return NotYourEntity();
            var errors = PayRunRules.Validate(details);
            if (errors.Count > 0) return TypedResults.ValidationProblem(errors);

            await using var session = store.LightweightSession(user.TenantId.Value);
            await LockPayRunsOf(session, entityId, ct);
            if (await HasKey(session, entityId, PayRunRules.Key(details), null, ct)) return AlreadyRecorded();

            var now = clock.GetUtcNow();
            var run = new PayRun { Id = Guid.CreateVersion7(), EntityId = entityId, Source = PayRunSource.Manual, CreatedAt = now };
            run.Apply(details, now);
            session.Insert(run);
            await session.SaveChangesAsync(ct);
            return TypedResults.Created($"/api/payroll/pay-runs/{run.Id}?entityId={entityId}", PayRunResponse.From(run));
        }).WithName("CreatePayRun");

        runs.MapPut("/{id:guid}", async Task<Results<Ok<PayRunResponse>, ValidationProblem, NotFound, ProblemHttpResult>> (
            Guid id, Guid entityId, PayRunDetails details, ICurrentUser user, IPayrollStore store, TimeProvider clock, CancellationToken ct) =>
        {
            if (!user.CanAccess(new EntityId(entityId))) return NotYourEntity();
            await using var session = store.LightweightSession(user.TenantId.Value);
            await LockPayRunsOf(session, entityId, ct);
            if (await LoadPayRun(session, id, entityId, ct) is not { } run) return TypedResults.NotFound();
            var errors = PayRunRules.Validate(details);
            if (errors.Count > 0) return TypedResults.ValidationProblem(errors);
            if (await HasKey(session, entityId, PayRunRules.Key(details), id, ct)) return AlreadyRecorded();

            run.Apply(details, clock.GetUtcNow());
            session.Store(run);
            if (await Save(session, ct) is { } conflict) return conflict;
            return TypedResults.Ok(PayRunResponse.From(run));
        }).WithName("UpdatePayRun");

        runs.MapDelete("/{id:guid}", async Task<Results<NoContent, NotFound, ProblemHttpResult>> (
            Guid id, Guid entityId, ICurrentUser user, IPayrollStore store, CancellationToken ct) =>
        {
            if (!user.CanAccess(new EntityId(entityId))) return NotYourEntity();
            await using var session = store.LightweightSession(user.TenantId.Value);
            if (await LoadPayRun(session, id, entityId, ct) is not { } run) return TypedResults.NotFound();
            session.Delete(run);
            if (await Save(session, ct) is { } conflict) return conflict;
            return TypedResults.NoContent();
        }).WithName("DeletePayRun");

        // One entity's totals by month of pay date, and for the year (this year when none is given). Never across entities.
        group.MapGet("/totals", async Task<Results<Ok<PayrollTotals>, ProblemHttpResult>> (
            Guid entityId, int? year, ICurrentUser user, IPayrollStore store, TimeProvider clock, CancellationToken ct) =>
        {
            if (!user.CanAccess(new EntityId(entityId))) return NotYourEntity();
            await using var session = store.QuerySession(user.TenantId.Value);
            var runs = await session.Query<PayRun>().Where(r => r.EntityId == entityId).ToListAsync(ct);
            var y = year ?? DateOnly.FromDateTime(clock.GetLocalNow().DateTime).Year;
            return TypedResults.Ok(PayrollTotalsCalc.For(runs, Math.Clamp(y, 1, 9999)));
        }).WithName("GetPayrollTotals");
    }

    private static void MapImportRoutes(RouteGroupBuilder group)
    {
        var imports = group.MapGroup("/imports");

        // The entity's saved column mapping, or the default one when it has none yet.
        imports.MapGet("/settings", async Task<Results<Ok<PayrollImportSettingsResponse>, ProblemHttpResult>> (
            Guid entityId, ICurrentUser user, IPayrollStore store, CancellationToken ct) =>
        {
            if (!user.CanAccess(new EntityId(entityId))) return NotYourEntity();
            await using var session = store.QuerySession(user.TenantId.Value);
            var saved = await session.LoadAsync<PayrollImportSettings>(entityId, ct);
            return TypedResults.Ok(saved is null
                ? new PayrollImportSettingsResponse(PayrollCsvMapping.Default, false)
                : new PayrollImportSettingsResponse(saved.Mapping, true));
        }).WithName("GetPayrollImportSettings");

        // Reads the file and says what an import would do. Saves nothing.
        imports.MapPost("/preview", async Task<Results<Ok<PayrollImportPreview>, ValidationProblem, ProblemHttpResult>> (
            Guid entityId, PayrollImportRequest request, ICurrentUser user, IPayrollStore store, CancellationToken ct) =>
        {
            if (!user.CanAccess(new EntityId(entityId))) return NotYourEntity();
            var errors = ValidateImport(request);
            if (errors.Count > 0) return TypedResults.ValidationProblem(errors);

            var parsed = PayrollCsv.Parse(request.Content, request.Mapping);
            await using var session = store.QuerySession(user.TenantId.Value);
            var rows = Classify(parsed.Rows, await KeysOf(session, entityId, ct));
            return TypedResults.Ok(new PayrollImportPreview(rows,
                rows.Count(r => r.Status == PayrollPreviewStatus.New),
                rows.Count(r => r.Status == PayrollPreviewStatus.AlreadyRecorded),
                rows.Count(r => r.Status == PayrollPreviewStatus.DuplicateInFile),
                parsed.Problems, parsed.Columns));
        }).WithName("PreviewPayrollImport");

        // Records the rows not recorded yet, as pay runs from an import, and keeps the mapping for next time.
        imports.MapPost("/", async Task<Results<Ok<PayrollImportResult>, ValidationProblem, ProblemHttpResult>> (
            Guid entityId, PayrollImportRequest request, ICurrentUser user, IPayrollStore store, TimeProvider clock, CancellationToken ct) =>
        {
            if (!user.CanAccess(new EntityId(entityId))) return NotYourEntity();
            var errors = ValidateImport(request);
            if (errors.Count > 0) return TypedResults.ValidationProblem(errors);
            var parsed = PayrollCsv.Parse(request.Content, request.Mapping);
            if (parsed.Rows.Count == 0)
                return TypedResults.ValidationProblem(new Dictionary<string, string[]>
                {
                    ["content"] = [parsed.Problems.FirstOrDefault(p => p.Line == 0)?.Message ?? "No pay runs could be read from the file. Check the column mapping."],
                });

            await using var session = store.LightweightSession(user.TenantId.Value);
            await LockPayRunsOf(session, entityId, ct);
            var rows = Classify(parsed.Rows, await KeysOf(session, entityId, ct));
            var now = clock.GetUtcNow();
            foreach (var row in rows.Where(r => r.Status == PayrollPreviewStatus.New))
            {
                var run = new PayRun { Id = Guid.CreateVersion7(), EntityId = entityId, Source = PayRunSource.Import, CreatedAt = now };
                run.Apply(row.Run, now);
                session.Insert(run);
            }
            session.Store(new PayrollImportSettings { Id = entityId, Mapping = PayrollCsv.Clean(request.Mapping!), UpdatedAt = now });
            await session.SaveChangesAsync(ct);
            return TypedResults.Ok(new PayrollImportResult(
                rows.Count(r => r.Status == PayrollPreviewStatus.New),
                rows.Count(r => r.Status == PayrollPreviewStatus.AlreadyRecorded),
                rows.Count(r => r.Status == PayrollPreviewStatus.DuplicateInFile),
                parsed.Problems.Count(p => p.Line > 0)));
        }).WithName("ImportPayRuns");
    }

    internal static Dictionary<string, string[]> ValidateImport(PayrollImportRequest request)
    {
        var errors = new Dictionary<string, string[]>();
        if (string.IsNullOrWhiteSpace(request.Content)) errors["content"] = ["Choose the payroll export (a CSV file)."];
        else if (request.Content.Length > MaxImportChars) errors["content"] = ["The file is too big for a payroll export (2 MB at most)."];
        foreach (var (key, value) in PayrollCsv.Validate(request.Mapping)) errors[key] = value;
        return errors;
    }

    /// <summary>
    /// Marks each row new, already recorded for the entity (its pay date, employee and gross pay are), or a repeat of an earlier
    /// row of the same file.
    /// </summary>
    internal static List<PayrollPreviewRow> Classify(IEnumerable<PayrollCsvRow> rows, IReadOnlySet<string> recorded)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        return rows.Select(r =>
        {
            var key = PayRunRules.Key(r.Run);
            var status = recorded.Contains(key) ? PayrollPreviewStatus.AlreadyRecorded
                : !seen.Add(key) ? PayrollPreviewStatus.DuplicateInFile
                : PayrollPreviewStatus.New;
            return new PayrollPreviewRow(r.Line, r.Run, status, PayRunRules.ExpectedNet(r.Run), PayRunRules.NetMismatch(r.Run));
        }).ToList();
    }

    private static async Task<HashSet<string>> KeysOf(IQuerySession session, Guid entityId, CancellationToken ct) =>
        [.. await session.Query<PayRun>().Where(r => r.EntityId == entityId).Select(r => r.Key).ToListAsync(ct)];

    private static async Task<bool> HasKey(IQuerySession session, Guid entityId, string key, Guid? except, CancellationToken ct) =>
        (await session.Query<PayRun>().Where(r => r.EntityId == entityId && r.Key == key).Select(r => r.Id).ToListAsync(ct))
        .Any(id => id != except);

    /// <summary>
    /// One pay run per key and entity, and the check reads the entity's other pay runs. So a save or import first takes a
    /// transaction-scoped Postgres advisory lock for the entity: two at the same moment run one after the other and the second
    /// sees the first's pay runs. SaveChanges commits the transaction, which releases the lock.
    /// </summary>
    private static async Task LockPayRunsOf(IDocumentSession session, Guid entityId, CancellationToken ct)
    {
        await session.BeginTransactionAsync(ct);
        await session.QueryAsync<int>("select 1 from (select pg_advisory_xact_lock(?)) as l", ct, LockKey(entityId));
    }

    /// <summary>A lock key per entity: the entity id's first 8 bytes, mixed with a Payroll-only constant.</summary>
    internal static long LockKey(Guid entityId) => BitConverter.ToInt64(entityId.ToByteArray(), 0) ^ 0x506179726F6C6CL;

    private static async Task<PayRun?> LoadPayRun(IQuerySession session, Guid id, Guid entityId, CancellationToken ct) =>
        await session.LoadAsync<PayRun>(id, ct) is { } r && r.EntityId == entityId ? r : null;

    private static async Task<ProblemHttpResult?> Save(IDocumentSession session, CancellationToken ct)
    {
        try
        {
            await session.SaveChangesAsync(ct);
            return null;
        }
        catch (ConcurrencyException)
        {
            return TypedResults.Problem(statusCode: StatusCodes.Status409Conflict, title: "It changed at the same time. Reload it and try again.");
        }
    }

    private static ProblemHttpResult AlreadyRecorded() => TypedResults.Problem(statusCode: StatusCodes.Status409Conflict,
        title: "A pay run with that pay date, employee and gross pay is already recorded.");

    private static ProblemHttpResult NotYourEntity() =>
        TypedResults.Problem(statusCode: StatusCodes.Status403Forbidden, title: "That entity is not on this account.");
}

/// <summary>A payroll export to read. The file's text only: it is never stored.</summary>
public sealed record PayrollImportRequest(string Content, PayrollCsvMapping? Mapping);

[JsonConverter(typeof(JsonStringEnumConverter<PayrollPreviewStatus>))]
public enum PayrollPreviewStatus
{
    New,
    /// <summary>A pay run with the same pay date, employee and gross pay is recorded already.</summary>
    AlreadyRecorded,
    /// <summary>An earlier row of the same file has the same pay date, employee and gross pay.</summary>
    DuplicateInFile,
}

public sealed record PayrollPreviewRow(int Line, PayRunDetails Run, PayrollPreviewStatus Status, long ExpectedNetCents, bool NetMismatch);

/// <param name="Columns">The file's header columns and what each is read as; an ignored one is never read or kept.</param>
public sealed record PayrollImportPreview(
    List<PayrollPreviewRow> Rows,
    int NewCount,
    int AlreadyRecordedCount,
    int DuplicateInFileCount,
    List<PayrollRowProblem> Problems,
    List<PayrollCsvColumn> Columns);

public sealed record PayrollImportResult(int Imported, int AlreadyRecorded, int DuplicatesInFile, int Unreadable);

/// <param name="Saved">False when the entity has not imported yet and this is the default mapping.</param>
public sealed record PayrollImportSettingsResponse(PayrollCsvMapping Mapping, bool Saved);

/// <summary>The column mapping an entity last imported with (column names only), by entity id.</summary>
public sealed class PayrollImportSettings : ITenanted
{
    /// <summary>The entity's id.</summary>
    public Guid Id { get; set; }
    public string? TenantId { get; set; }
    public PayrollCsvMapping Mapping { get; set; } = PayrollCsvMapping.Default;
    public DateTimeOffset UpdatedAt { get; set; }
}
