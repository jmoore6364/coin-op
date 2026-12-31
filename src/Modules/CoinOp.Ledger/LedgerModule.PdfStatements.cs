using System.Text.Json.Serialization;
using CoinOp.Contracts.Ledger;
using CoinOp.Ledger.Statements;
using CoinOp.SharedKernel.Tenancy;
using JasperFx;
using Marten;
using Marten.Metadata;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Wolverine;
using Wolverine.Attributes;
using Wolverine.Marten;

namespace CoinOp.Ledger;

// Coins: PDF-only statements (#21). When an account exports no CSV or OFX, its PDF statement is uploaded here. The
// Documents module keeps the file (it owns every file) and the intake worker reads the rows from it with the Claude
// API (StatementPdfReceived over RabbitMQ, StatementPdfRead back). The rows then wait for the owner's review: nothing
// enters the ledger until the owner approves them, perhaps corrected, and approved rows go through the same
// StatementImported path and dedupe as a CSV import (#11). Once approved or discarded, the PDF is deleted.
public sealed partial class LedgerModule
{
    /// <summary>How many of an account's PDF statements are listed, newest first.</summary>
    internal const int PdfStatementsListed = 20;

    private static void ConfigurePdfStatements(StoreOptions opts)
    {
        opts.Schema.For<PdfStatement>().Identity(x => x.Id).Index(x => x.AccountId).UseOptimisticConcurrency(true);
    }

    private static void MapPdfStatementRoutes(RouteGroupBuilder group, RouteGroupBuilder accounts)
    {
        accounts.MapPost("/{id:guid}/pdf-statements", async Task<Results<Accepted<PdfStatementResponse>, NotFound, ValidationProblem, ProblemHttpResult>> (
            Guid id, IFormFile? file, ICurrentUser user, ILedgerStore store, IMessageBus bus, CancellationToken ct) =>
        {
            var tenant = user.TenantId.Value;
            Account? account;
            await using (var session = store.QuerySession(tenant))
            {
                account = await session.LoadAsync<Account>(id, ct);
            }
            if (account is null || !user.CanAccess(new EntityId(account.EntityId))) return TypedResults.NotFound();
            if (account.Status == AccountStatus.Closed) return Conflict("Reopen the account before importing into it.");
            if (await ReadPdf(file, ct) is not { } content)
                return TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["file"] = [PdfProblem(file)] });

            var statementId = Guid.CreateVersion7();
            var name = PdfStatements.CleanName(file!.FileName);
            var stored = await bus.InvokeAsync<StatementPdfStored>(new StoreStatementPdf(tenant, account.EntityId, statementId, name, content), ct);
            try
            {
                var recorded = await bus.InvokeForTenantAsync<PdfStatementResponse>(tenant,
                    new RecordPdfStatement(statementId, account.Id, account.EntityId, account.Kind, name, stored.Length, stored.ReadLink), ct);
                return TypedResults.Accepted($"/api/ledger/pdf-statements/{statementId}", recorded);
            }
            catch
            {
                // Nothing points at the file, so it is not kept.
                await bus.InvokeAsync(new StatementPdfFinished(tenant, statementId), CancellationToken.None);
                throw;
            }
        })
        .DisableAntiforgery()
        // A little over the file limit, for the form around it.
        .WithMetadata(new RequestSizeLimitAttribute(PdfStatements.MaxBytes + 1024 * 1024))
        .WithName("UploadStatementPdf");

        accounts.MapGet("/{id:guid}/pdf-statements", async Task<Results<Ok<List<PdfStatementResponse>>, NotFound>> (
            Guid id, ICurrentUser user, ILedgerStore store, CancellationToken ct) =>
        {
            await using var session = store.QuerySession(user.TenantId.Value);
            var account = await session.LoadAsync<Account>(id, ct);
            if (account is null || !user.CanAccess(new EntityId(account.EntityId))) return TypedResults.NotFound();

            // Status is filtered here: enums are stored as strings. One account has few PDF statements.
            var list = (await session.Query<PdfStatement>().Where(p => p.AccountId == id).ToListAsync(ct))
                .Where(p => p.Status != PdfStatementStatus.Discarded)
                .OrderByDescending(p => p.UploadedAt)
                .Take(PdfStatementsListed)
                .ToList();
            var responses = new List<PdfStatementResponse>();
            foreach (var pdf in list) responses.Add(await Response(session, pdf, ct));
            return TypedResults.Ok(responses);
        }).WithName("ListPdfStatements");

        var pdfs = group.MapGroup("/pdf-statements");

        pdfs.MapPost("/{id:guid}/approve", async Task<Results<Ok<StatementImportResult>, NotFound, ValidationProblem, ProblemHttpResult>> (
            Guid id, ApprovePdfStatementRequest request, ICurrentUser user, ILedgerStore store, IMessageBus bus, TimeProvider clock, CancellationToken ct) =>
        {
            var tenant = user.TenantId.Value;
            if (await ReadablePdf(store, tenant, id, user, ct) is not { } pdf) return TypedResults.NotFound();
            var today = DateOnly.FromDateTime(clock.GetLocalNow().DateTime);
            if (PdfStatements.Check(request, today) is { Count: > 0 } errors) return TypedResults.ValidationProblem(errors);

            ApprovePdfStatementResult result;
            try
            {
                result = await bus.InvokeForTenantAsync<ApprovePdfStatementResult>(tenant,
                    new ApprovePdfStatement(id, PdfStatements.Prepare(pdf.AccountId, request.Rows)), ct);
            }
            catch (Exception e) when (IsConflict(e))
            {
                return Conflict("Another import into this account finished first. Try again.");
            }

            return result.Outcome switch
            {
                PdfStatementOutcome.NotFound => TypedResults.NotFound(),
                PdfStatementOutcome.NotWaiting => Conflict("This statement is not waiting for review."),
                PdfStatementOutcome.AccountClosed => Conflict("Reopen the account before importing into it."),
                PdfStatementOutcome.MonthClosed => MonthClosed(result.ClosedMonth!),
                _ => TypedResults.Ok(result.Import!),
            };
        }).WithName("ApprovePdfStatement");

        pdfs.MapPost("/{id:guid}/discard", async Task<Results<Ok<PdfStatementResponse>, NotFound, ProblemHttpResult>> (
            Guid id, ICurrentUser user, ILedgerStore store, IMessageBus bus, CancellationToken ct) =>
        {
            var tenant = user.TenantId.Value;
            if (await ReadablePdf(store, tenant, id, user, ct) is null) return TypedResults.NotFound();
            try
            {
                var result = await bus.InvokeForTenantAsync<PdfStatementCommandResult>(tenant, new DiscardPdfStatement(id), ct);
                return result.Outcome == PdfStatementOutcome.Done
                    ? TypedResults.Ok(result.Statement!)
                    : Conflict("Rows from this statement are already imported.");
            }
            catch (Exception e) when (IsConflict(e))
            {
                return PdfJustChanged();
            }
        }).WithName("DiscardPdfStatement");

        pdfs.MapPost("/{id:guid}/read-again", async Task<Results<Accepted<PdfStatementResponse>, NotFound, ProblemHttpResult>> (
            Guid id, ICurrentUser user, ILedgerStore store, IMessageBus bus, CancellationToken ct) =>
        {
            var tenant = user.TenantId.Value;
            if (await ReadablePdf(store, tenant, id, user, ct) is not { } pdf) return TypedResults.NotFound();
            if (pdf.Status is PdfStatementStatus.Imported or PdfStatementStatus.Discarded)
                return Conflict("This statement is not waiting for review.");

            var link = await bus.InvokeAsync<StatementPdfReadLink>(new CreateStatementPdfReadLink(tenant, id), ct);
            if (link.ReadLink is null) return Conflict("The PDF is no longer kept. Upload it again.");
            try
            {
                var result = await bus.InvokeForTenantAsync<PdfStatementCommandResult>(tenant, new ReadPdfStatementAgain(id, link.ReadLink), ct);
                return result.Outcome == PdfStatementOutcome.Done
                    ? TypedResults.Accepted($"/api/ledger/pdf-statements/{id}", result.Statement!)
                    : Conflict("This statement is not waiting for review.");
            }
            catch (Exception e) when (IsConflict(e))
            {
                return PdfJustChanged();
            }
        }).WithName("ReadPdfStatementAgain");
    }

    /// <summary>The statement, when it exists and its entity is on the account.</summary>
    private static async Task<PdfStatement?> ReadablePdf(ILedgerStore store, string tenant, Guid id, ICurrentUser user, CancellationToken ct)
    {
        await using var session = store.QuerySession(tenant);
        var pdf = await session.LoadAsync<PdfStatement>(id, ct);
        return pdf is null || !user.CanAccess(new EntityId(pdf.EntityId)) ? null : pdf;
    }

    /// <summary>The statement with each row marked new or already in the ledger.</summary>
    internal static async Task<PdfStatementResponse> Response(IQuerySession session, PdfStatement pdf, CancellationToken ct)
    {
        var rows = new List<PdfStatementRowResponse>();
        if (pdf.Status == PdfStatementStatus.NeedsReview && pdf.Rows.Count > 0)
        {
            var prepared = PdfStatements.Prepare(pdf.AccountId, pdf.Rows);
            var existing = await ExistingHashes(session, pdf.AccountId, prepared, ct);
            rows = pdf.Rows.Zip(prepared, (r, p) => new PdfStatementRowResponse(r.PostedOn, r.Description, r.AmountCents, p.IsKnown(existing))).ToList();
        }
        else
        {
            rows = pdf.Rows.Select(r => new PdfStatementRowResponse(r.PostedOn, r.Description, r.AmountCents, false)).ToList();
        }
        return PdfStatementResponse.From(pdf, rows);
    }

    /// <summary>The file's bytes, or null when it is missing, empty, too big or not a PDF.</summary>
    private static async Task<byte[]?> ReadPdf(IFormFile? file, CancellationToken ct)
    {
        if (file is null || file.Length == 0 || file.Length > PdfStatements.MaxBytes) return null;
        using var buffer = new MemoryStream((int)file.Length);
        await using (var stream = file.OpenReadStream())
        {
            await stream.CopyToAsync(buffer, ct);
        }
        var bytes = buffer.ToArray();
        return PdfStatements.IsPdf(bytes) ? bytes : null;
    }

    private static string PdfProblem(IFormFile? file) => file switch
    {
        null or { Length: 0 } => "Choose a PDF statement.",
        { Length: > PdfStatements.MaxBytes } => "The file is too big (10 MB at most).",
        _ => "That file is not a PDF.",
    };

    private static bool IsConflict(Exception e) =>
        e is ConcurrencyException or JasperFx.Events.ExistingStreamIdCollisionException
        || e.InnerException is ConcurrencyException or JasperFx.Events.ExistingStreamIdCollisionException;

    private static ProblemHttpResult PdfJustChanged() => Conflict("That statement just changed. Reload and try again.");
}

[JsonConverter(typeof(JsonStringEnumConverter<PdfStatementStatus>))]
public enum PdfStatementStatus
{
    /// <summary>Sent to the intake worker; the rows are not back yet.</summary>
    Reading,
    /// <summary>Rows read: waiting for the owner to approve them.</summary>
    NeedsReview,
    /// <summary>No rows could be read (see the note). It can be read again or discarded.</summary>
    Unreadable,
    /// <summary>PDF reading is not set up: the intake worker has no Claude API key.</summary>
    NotSetUp,
    /// <summary>The owner approved rows, and they were imported.</summary>
    Imported,
    /// <summary>The owner discarded it: nothing was imported.</summary>
    Discarded,
}

/// <summary>A PDF statement of one account, and the rows read from it for review. The file itself is in the Documents module until the review is finished.</summary>
public sealed class PdfStatement : ITenanted
{
    public Guid Id { get; set; }
    public string? TenantId { get; set; }
    public Guid AccountId { get; set; }
    public Guid EntityId { get; set; }
    /// <summary>Masked: a statement's file name can carry the account number.</summary>
    public string FileName { get; set; } = "";
    public long Length { get; set; }
    public PdfStatementStatus Status { get; set; } = PdfStatementStatus.Reading;
    public DateTimeOffset UploadedAt { get; set; }
    public DateTimeOffset? ReadAt { get; set; }
    /// <summary>What the reader was unsure of, or why nothing was read. Masked.</summary>
    public string? Note { get; set; }
    /// <summary>Rows the reader gave that could not be right, left out.</summary>
    public int Dropped { get; set; }
    public List<PdfStatementRow> Rows { get; set; } = [];
    public DateTimeOffset? FinishedAt { get; set; }
    public int? ImportedCount { get; set; }
    public int? SkippedCount { get; set; }
}

public sealed record PdfStatementRowResponse(DateOnly PostedOn, string Description, long AmountCents, bool AlreadyImported);

public sealed record PdfStatementResponse(
    Guid Id,
    Guid AccountId,
    Guid EntityId,
    string FileName,
    long Length,
    PdfStatementStatus Status,
    DateTimeOffset UploadedAt,
    DateTimeOffset? ReadAt,
    string? Note,
    int Dropped,
    List<PdfStatementRowResponse> Rows,
    int NewCount,
    int AlreadyImportedCount,
    DateTimeOffset? FinishedAt,
    int? ImportedCount,
    int? SkippedCount)
{
    public static PdfStatementResponse From(PdfStatement p, List<PdfStatementRowResponse> rows) =>
        new(p.Id, p.AccountId, p.EntityId, p.FileName, p.Length, p.Status, p.UploadedAt, p.ReadAt, p.Note, p.Dropped, rows,
            rows.Count(r => !r.AlreadyImported), rows.Count(r => r.AlreadyImported), p.FinishedAt, p.ImportedCount, p.SkippedCount);
}

public enum PdfStatementOutcome
{
    Done,
    NotFound,
    /// <summary>Already imported or discarded (or, to approve, not read yet).</summary>
    NotWaiting,
    AccountClosed,
    MonthClosed,
}

/// <summary>Record an uploaded PDF statement and send it to the intake worker. Run for the statement's tenant.</summary>
public sealed record RecordPdfStatement(Guid StatementId, Guid AccountId, Guid EntityId, AccountKind AccountKind, string FileName, long Length, string ReadLink);

/// <summary>Import the approved rows (prepared: masked and hashed). Run for the statement's tenant.</summary>
public sealed record ApprovePdfStatement(Guid StatementId, List<PreparedRow> Rows);

public sealed record ApprovePdfStatementResult(PdfStatementOutcome Outcome, StatementImportResult? Import = null, string? ClosedMonth = null);

public sealed record DiscardPdfStatement(Guid StatementId);

/// <summary>Send the statement to the intake worker again, with a fresh read link.</summary>
public sealed record ReadPdfStatementAgain(Guid StatementId, string ReadLink);

public sealed record PdfStatementCommandResult(PdfStatementOutcome Outcome, PdfStatementResponse? Statement = null);

[MartenStore(typeof(ILedgerStore))]
public static class RecordPdfStatementHandler
{
    [Transactional]
    public static (PdfStatementResponse, OutgoingMessages) Handle(RecordPdfStatement command, IDocumentSession session, TimeProvider clock)
    {
        var pdf = new PdfStatement
        {
            Id = command.StatementId,
            AccountId = command.AccountId,
            EntityId = command.EntityId,
            FileName = command.FileName,
            Length = command.Length,
            Status = PdfStatementStatus.Reading,
            UploadedAt = clock.GetUtcNow(),
        };
        session.Store(pdf);
        return (PdfStatementResponse.From(pdf, []), new OutgoingMessages { PdfStatementBook.Received(pdf, command.AccountKind, session.TenantId, command.ReadLink) });
    }
}

[MartenStore(typeof(ILedgerStore))]
public static class ApprovePdfStatementHandler
{
    [Transactional]
    public static async Task<(ApprovePdfStatementResult, OutgoingMessages)> Handle(
        ApprovePdfStatement command, IDocumentSession session, TimeProvider clock, CancellationToken ct)
    {
        var messages = new OutgoingMessages();
        var pdf = await session.LoadAsync<PdfStatement>(command.StatementId, ct);
        if (pdf is null) return (new(PdfStatementOutcome.NotFound), messages);
        if (pdf.Status != PdfStatementStatus.NeedsReview) return (new(PdfStatementOutcome.NotWaiting), messages);
        var account = await session.LoadAsync<Account>(pdf.AccountId, ct);
        if (account is null) return (new(PdfStatementOutcome.NotFound), messages);
        if (account.Status == AccountStatus.Closed) return (new(PdfStatementOutcome.AccountClosed), messages);

        var now = clock.GetUtcNow();
        var appended = await LedgerModule.AppendStatementRows(session, account, command.Rows, StatementFormat.Pdf, now, ct);
        if (appended.ClosedMonth is { } month) return (new(PdfStatementOutcome.MonthClosed, ClosedMonth: month), messages);

        var skipped = command.Rows.Count - appended.Imported;
        pdf.Status = PdfStatementStatus.Imported;
        pdf.FinishedAt = now;
        pdf.ImportedCount = appended.Imported;
        pdf.SkippedCount = skipped;
        session.Store(pdf);
        messages.Add(new StatementPdfFinished(session.TenantId, pdf.Id));
        messages.AddRange(appended.Recorded);
        return (new(PdfStatementOutcome.Done, new StatementImportResult(appended.Imported, skipped, 0, appended.Periods)), messages);
    }
}

[MartenStore(typeof(ILedgerStore))]
public static class DiscardPdfStatementHandler
{
    [Transactional]
    public static async Task<(PdfStatementCommandResult, OutgoingMessages)> Handle(
        DiscardPdfStatement command, IDocumentSession session, TimeProvider clock, CancellationToken ct)
    {
        var messages = new OutgoingMessages();
        var pdf = await session.LoadAsync<PdfStatement>(command.StatementId, ct);
        if (pdf is null) return (new(PdfStatementOutcome.NotFound), messages);
        if (pdf.Status is PdfStatementStatus.Imported) return (new(PdfStatementOutcome.NotWaiting), messages);
        if (pdf.Status is PdfStatementStatus.Discarded) return (new(PdfStatementOutcome.Done, PdfStatementResponse.From(pdf, [])), messages);

        pdf.Status = PdfStatementStatus.Discarded;
        pdf.FinishedAt = clock.GetUtcNow();
        pdf.Rows = [];
        session.Store(pdf);
        messages.Add(new StatementPdfFinished(session.TenantId, pdf.Id));
        return (new(PdfStatementOutcome.Done, PdfStatementResponse.From(pdf, [])), messages);
    }
}

[MartenStore(typeof(ILedgerStore))]
public static class ReadPdfStatementAgainHandler
{
    [Transactional]
    public static async Task<(PdfStatementCommandResult, OutgoingMessages)> Handle(
        ReadPdfStatementAgain command, IDocumentSession session, TimeProvider clock, CancellationToken ct)
    {
        var messages = new OutgoingMessages();
        var pdf = await session.LoadAsync<PdfStatement>(command.StatementId, ct);
        if (pdf is null) return (new(PdfStatementOutcome.NotFound), messages);
        if (pdf.Status is PdfStatementStatus.Imported or PdfStatementStatus.Discarded) return (new(PdfStatementOutcome.NotWaiting), messages);
        var account = await session.LoadAsync<Account>(pdf.AccountId, ct);
        if (account is null) return (new(PdfStatementOutcome.NotFound), messages);

        pdf.Status = PdfStatementStatus.Reading;
        pdf.Rows = [];
        pdf.Note = null;
        pdf.Dropped = 0;
        pdf.ReadAt = null;
        session.Store(pdf);
        messages.Add(PdfStatementBook.Received(pdf, account.Kind, session.TenantId, command.ReadLink));
        return (new(PdfStatementOutcome.Done, PdfStatementResponse.From(pdf, [])), messages);
    }
}

/// <summary>What the intake worker read: the statement waits for review. Only a statement still being read is changed.</summary>
public static class StatementPdfReadHandler
{
    public static async Task Handle(StatementPdfRead message, ILedgerStore store, TimeProvider clock, CancellationToken ct)
    {
        await using var session = store.LightweightSession(message.TenantId);
        var pdf = await session.LoadAsync<PdfStatement>(message.StatementId, ct);
        if (pdf is null || pdf.EntityId != message.EntityId || pdf.AccountId != message.AccountId || pdf.Status != PdfStatementStatus.Reading) return;

        // Checked and masked by the worker already; again here, so nothing longer than four digits is ever stored.
        var today = DateOnly.FromDateTime(clock.GetLocalNow().DateTime);
        var (rows, dropped) = PdfStatements.FromRead(message.Rows ?? [], today);
        pdf.Rows = rows;
        pdf.Dropped = message.Dropped + dropped;
        pdf.Note = PdfStatements.CleanNote(message.Note);
        pdf.ReadAt = message.ReadAt;
        pdf.Status = message.Outcome switch
        {
            StatementPdfRead.NotSetUp => PdfStatementStatus.NotSetUp,
            StatementPdfRead.Read when rows.Count > 0 => PdfStatementStatus.NeedsReview,
            _ => PdfStatementStatus.Unreadable,
        };
        if (pdf.Status != PdfStatementStatus.NeedsReview) pdf.Rows = [];
        if (pdf.Status == PdfStatementStatus.Unreadable && pdf.Note is null) pdf.Note = "No rows could be read from this PDF.";
        session.Store(pdf);
        await session.SaveChangesAsync(ct);
    }
}

internal static class PdfStatementBook
{
    /// <summary>The message that sends <paramref name="pdf"/> to the intake worker.</summary>
    public static StatementPdfReceived Received(PdfStatement pdf, AccountKind kind, string tenant, string readLink) =>
        new(pdf.Id, tenant, pdf.EntityId, pdf.AccountId, kind.ToString(), pdf.FileName, pdf.Length, pdf.UploadedAt, readLink);
}
