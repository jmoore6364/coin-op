using System.Security.Cryptography;
using CoinOp.Contracts.Documents;
using CoinOp.Contracts.Intake;
using CoinOp.Documents.Vault;
using CoinOp.SharedKernel.Tenancy;
using Marten;
using Marten.Metadata;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Wolverine;
using Wolverine.Attributes;
using Wolverine.Marten;

namespace CoinOp.Documents;

// The review queue (#50). What the intake worker read comes back as DocumentClassified (the kind and the fields) and one
// DeadlineSuggested per suggested deadline. Both are kept as they are, masked, and the document waits in the queue: nothing
// becomes a record until the owner confirms it. Confirming (with any edits) files the Inventory document (type, title, date,
// expiry) and publishes DocumentDeadlineConfirmed for each suggestion picked, which Levels turns into a deadline, and for a
// contract ContractDocumentConfirmed, which Worlds turns into a draft contract. Rejecting files nothing. Documents only
// publishes these events: it never reads or references Levels or Worlds.
public sealed partial class DocumentsModule
{
    private static void ConfigureReview(StoreOptions opts)
    {
        opts.Schema.For<VaultDeadlineSuggestion>().Identity(x => x.Id).Index(x => x.DocumentId).Index(x => x.EntityId);
    }

    private static void MapReviewRoutes(RouteGroupBuilder group)
    {
        var review = group.MapGroup("/review");

        // The player's documents waiting for review, the newest read first.
        review.MapGet("/", async Task<Results<Ok<List<ReviewItemResponse>>, ProblemHttpResult>> (
            Guid entityId, ICurrentUser user, IVaultStore store, CancellationToken ct) =>
        {
            if (!user.CanAccess(new EntityId(entityId))) return NotYourPlayer();

            await using var session = store.QuerySession(user.TenantId.Value);
            var documents = await session.Query<VaultDocument>().Where(d => d.EntityId == entityId && d.DeletedAt == null).ToListAsync(ct);
            var suggestions = await SuggestionsOf(session, entityId, ct);
            // The status is filtered here, not in SQL: enums are stored as strings.
            return TypedResults.Ok(documents
                .Where(VaultReview.IsWaiting)
                .OrderByDescending(d => d.IntakeUpdatedAt)
                .ThenBy(d => d.Title, StringComparer.OrdinalIgnoreCase)
                .Select(d => ReviewItemResponse.From(d, suggestions))
                .ToList());
        }).WithName("ListReviewItems");

        // Confirm what was read, with the owner's edits: the document is filed and the events go out in the same transaction.
        review.MapPost("/{id:guid}/confirm", async Task<Results<Ok<ReviewConfirmedResponse>, ValidationProblem, NotFound, ProblemHttpResult>> (
            Guid id, Guid entityId, ConfirmReviewRequest request, ICurrentUser user, IVaultStore store, IMessageBus bus, CancellationToken ct) =>
        {
            if (!user.CanAccess(new EntityId(entityId))) return NotYourPlayer();

            var tenant = user.TenantId.Value;
            VaultDocument? document;
            List<VaultDeadlineSuggestion> suggestions;
            await using (var session = store.QuerySession(tenant))
            {
                document = await LoadLive(session, id, entityId, ct);
                if (document is null) return TypedResults.NotFound();
                suggestions = await SuggestionsOf(session, document, ct);
            }
            if (!VaultReview.IsWaiting(document)) return NotWaiting();

            var errors = VaultReview.Validate(request, VaultReview.PendingOf(document, suggestions));
            if (errors.Count > 0) return TypedResults.ValidationProblem(errors);

            ReviewConfirmedResponse confirmed;
            try
            {
                confirmed = await bus.InvokeForTenantAsync<ReviewConfirmedResponse>(tenant,
                    new ConfirmVaultReview(id, entityId, document.IntakeRequestId!.Value, request, user.UserId), ct);
            }
            catch (JasperFx.ConcurrencyException)
            {
                return TypedResults.Problem(statusCode: StatusCodes.Status409Conflict,
                    title: "The document changed at the same time. Reload it and try again.");
            }
            return confirmed.Document is null ? NotWaiting() : TypedResults.Ok(confirmed);
        }).WithName("ConfirmReviewItem");

        // Turn what was read down: nothing is filed, and the suggestions go.
        review.MapPost("/{id:guid}/reject", async Task<Results<Ok<VaultDocumentResponse>, NotFound, ProblemHttpResult>> (
            Guid id, Guid entityId, ICurrentUser user, IVaultStore store, TimeProvider clock, CancellationToken ct) =>
        {
            if (!user.CanAccess(new EntityId(entityId))) return NotYourPlayer();

            await using var session = store.LightweightSession(user.TenantId.Value);
            if (await LoadLive(session, id, entityId, ct) is not { } document) return TypedResults.NotFound();
            if (!VaultReview.IsWaiting(document)) return NotWaiting();

            var now = clock.GetUtcNow();
            VaultReview.Reject(document, now);
            session.Store(document);
            session.DeleteWhere<VaultDeadlineSuggestion>(x => x.DocumentId == document.Id);
            session.Insert(AuditEntry(document, VaultAuditAction.ReadingRejected, user.UserId, now));
            try
            {
                await session.SaveChangesAsync(ct);
            }
            catch (JasperFx.ConcurrencyException)
            {
                return TypedResults.Problem(statusCode: StatusCodes.Status409Conflict,
                    title: "The document changed at the same time. Reload it and try again.");
            }
            return TypedResults.Ok(VaultDocumentResponse.From(document, Today(clock)));
        }).WithName("RejectReviewItem");
    }

    private static ProblemHttpResult NotWaiting() =>
        TypedResults.Problem(statusCode: StatusCodes.Status409Conflict,
            title: "That document is not waiting for review any more. Reload the list.");

    /// <summary>The suggested deadlines kept for the player's documents (#50); <see cref="VaultReview.PendingOf"/> picks each one's.</summary>
    internal static async Task<IReadOnlyList<VaultDeadlineSuggestion>> SuggestionsOf(IQuerySession session, Guid entityId, CancellationToken ct) =>
        await session.Query<VaultDeadlineSuggestion>().Where(s => s.EntityId == entityId).ToListAsync(ct);

    internal static async Task<List<VaultDeadlineSuggestion>> SuggestionsOf(IQuerySession session, VaultDocument document, CancellationToken ct) =>
        [.. await session.Query<VaultDeadlineSuggestion>().Where(s => s.DocumentId == document.Id).ToListAsync(ct)];
}

/// <summary>
/// A deadline a read document suggests (#50), kept from its <see cref="DeadlineSuggested"/> message until the owner reviews the
/// document. Its id comes from the request and the suggestion's place in it (<see cref="VaultReview.SuggestionId"/>), so a
/// redelivered message stores the same one again.
/// </summary>
public sealed class VaultDeadlineSuggestion : ITenanted
{
    public Guid Id { get; set; }
    public string? TenantId { get; set; }
    public Guid EntityId { get; set; }
    public Guid DocumentId { get; set; }
    /// <summary>The intake request it answers: only those of the document's current request are shown.</summary>
    public Guid RequestId { get; set; }
    public int Index { get; set; }
    public string Title { get; set; } = "";
    public DateOnly DueOn { get; set; }
    public string Reason { get; set; } = "";
    /// <summary>The Levels kind it would be: Renewal or Task.</summary>
    public string Kind { get; set; } = IntakeDeadlineKinds.Task;
    public DateTimeOffset SuggestedAt { get; set; }
    /// <summary>Picked when the document was confirmed: Levels was sent a deadline for it.</summary>
    public bool Chosen { get; set; }
}

/// <summary>One document waiting for review (#50): what was read, how sure the reader was, and the deadlines it suggests.</summary>
/// <param name="DeadlinesExpected">How many deadlines the worker said it suggests; fewer in <paramref name="Deadlines"/> means some are still on the way.</param>
public sealed record ReviewItemResponse(
    Guid DocumentId,
    Guid EntityId,
    string Title,
    VaultDocumentType Type,
    string FileName,
    string ContentType,
    string FileUrl,
    DateOnly? ExpiresOn,
    DateTimeOffset? ReadAt,
    string Kind,
    double KindConfidence,
    List<VaultIntakeField> Fields,
    List<VaultSuggestedDeadline> Deadlines,
    int DeadlinesExpected,
    string? Note)
{
    public static ReviewItemResponse From(VaultDocument d, IEnumerable<VaultDeadlineSuggestion> suggestions) => new(
        d.Id, d.EntityId, d.Title, d.Type, d.Current.FileName, d.Current.ContentType,
        $"/api/documents/vault/{d.Id}/file?entityId={d.EntityId}", d.ExpiresOn, d.IntakeUpdatedAt,
        d.IntakeKind ?? IntakeDocumentKinds.Other, d.IntakeKindConfidence ?? 0, d.IntakeFields, VaultReview.Pending(d, suggestions),
        d.IntakeDeadlinesExpected, d.IntakeNote);
}

/// <summary>
/// What the owner confirms (#50), after any edits. <paramref name="Kind"/> may differ from what was read (change the kind).
/// Only the suggestions listed in <paramref name="Deadlines"/> go to Levels, with the title and date given. For a Contract,
/// <paramref name="Contract"/> says what Worlds drafts.
/// </summary>
/// <param name="Kind">One of the kinds the worker names, not GovernmentId.</param>
/// <param name="DocumentDate">The date on the document (signed, issued, started), if any.</param>
public sealed record ConfirmReviewRequest(
    string Kind,
    string Title,
    DateOnly? ExpiresOn,
    DateOnly? DocumentDate,
    List<ConfirmReviewDeadline>? Deadlines,
    ConfirmReviewContract? Contract);

/// <summary>A suggested deadline the owner keeps, as the owner left it.</summary>
public sealed record ConfirmReviewDeadline(Guid SuggestionId, string Title, DateOnly DueOn);

/// <summary>
/// The draft contract Worlds starts (#50). <paramref name="ClientId"/> when the owner picked one of the player's clients;
/// otherwise the client named <paramref name="ClientName"/>, made if there is none by that name. Never signed here.
/// </summary>
public sealed record ConfirmReviewContract(
    Guid? ClientId,
    string ClientName,
    string Title,
    DateOnly StartDate,
    DateOnly? EndDate,
    ContractDocumentBilling Billing);

/// <param name="Document">The filed document; null when it was no longer waiting for review (409).</param>
/// <param name="DeadlinesSent">How many deadlines were sent to Levels.</param>
/// <param name="ContractDrafted">Whether a draft contract was sent to Worlds.</param>
public sealed record ReviewConfirmedResponse(VaultDocumentResponse? Document, int DeadlinesSent, bool ContractDrafted);

/// <summary>File a reviewed document and publish its events, in one transaction. Run for its tenant.</summary>
public sealed record ConfirmVaultReview(Guid DocumentId, Guid EntityId, Guid RequestId, ConfirmReviewRequest Request, string UserId);

/// <summary>The pure rules of the review queue (#50).</summary>
public static class VaultReview
{
    public const int MaxTitleLength = 120;
    public const int MaxClientNameLength = 120;
    private static readonly DateOnly Earliest = new(1900, 1, 1);
    private static readonly DateOnly Latest = new(2199, 12, 31);

    /// <summary>The kinds a document can be filed as: every kind the worker names but a government ID, which is never read.</summary>
    public static readonly IReadOnlyList<string> FileableKinds =
        [.. IntakeDocumentKinds.Classified.Where(k => k != IntakeDocumentKinds.GovernmentId)];

    /// <summary>Whether the document waits in the review queue: read, not reviewed yet, and never a personal ID.</summary>
    public static bool IsWaiting(VaultDocument d) =>
        d.DeletedAt is null && d.Versions.Count > 0 && d.IntakeStatus == VaultIntakeStatus.NeedsReview && d.IntakeRequestId is not null
        && !VaultIdDocuments.IsIdDocument(d.Type);

    /// <summary>
    /// The id of a suggested deadline: the same for the same request and place, so a redelivered <see cref="DeadlineSuggested"/>
    /// stores the same suggestion again.
    /// </summary>
    public static Guid SuggestionId(Guid requestId, int index)
    {
        Span<byte> bytes = stackalloc byte[20];
        requestId.TryWriteBytes(bytes);
        BitConverter.TryWriteBytes(bytes[16..], index);
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(bytes, hash);
        return new Guid(hash[..16]);
    }

    /// <summary>
    /// Whether a suggestion belongs with the document as it stands: the answer to its current request, while that is still
    /// being read or waits for review. Anything else (an older request, a deleted or reviewed document) is not kept.
    /// </summary>
    public static bool Accepts(VaultDocument d, DeadlineSuggested m) =>
        d.DeletedAt is null && d.EntityId == m.EntityId && d.IntakeRequestId == m.RequestId
        && d.IntakeStatus is VaultIntakeStatus.Waiting or VaultIntakeStatus.NeedsReview
        && !VaultIdDocuments.IsIdDocument(d.Type)
        && !string.Equals(m.DocumentKind, IntakeDocumentKinds.GovernmentId, StringComparison.OrdinalIgnoreCase)
        && m.Index is >= 0 and < VaultIntake.MaxDeadlines
        && !string.IsNullOrWhiteSpace(m.Title) && m.DueOn >= Earliest && m.DueOn <= Latest;

    /// <summary>The suggestion to keep, masked again here whatever the worker sent.</summary>
    public static VaultDeadlineSuggestion Suggestion(DeadlineSuggested m) => new()
    {
        Id = SuggestionId(m.RequestId, m.Index),
        EntityId = m.EntityId,
        DocumentId = m.DocumentId,
        RequestId = m.RequestId,
        Index = m.Index,
        Title = Cut(AccountNumbers.Mask(OneLine(m.Title))!, MaxTitleLength),
        DueOn = m.DueOn,
        Reason = Cut(AccountNumbers.Mask(OneLine(m.Reason ?? "")) ?? "", 300),
        Kind = DeadlineKind(m.Kind),
        SuggestedAt = m.SuggestedAt,
    };

    /// <summary>The Levels kind: Renewal or Task, anything else a Task.</summary>
    public static string DeadlineKind(string? kind) =>
        string.Equals(kind, IntakeDeadlineKinds.Renewal, StringComparison.OrdinalIgnoreCase) ? IntakeDeadlineKinds.Renewal : IntakeDeadlineKinds.Task;

    /// <summary>The document's suggestions still waiting for review, soonest first; none once it is reviewed.</summary>
    public static List<VaultDeadlineSuggestion> PendingOf(VaultDocument d, IEnumerable<VaultDeadlineSuggestion> suggestions) =>
        d.IntakeStatus != VaultIntakeStatus.NeedsReview || d.IntakeRequestId is not { } request
            ? []
            : [.. suggestions.Where(s => s.DocumentId == d.Id && s.RequestId == request).OrderBy(s => s.DueOn).ThenBy(s => s.Index)];

    public static List<VaultSuggestedDeadline> Pending(VaultDocument d, IEnumerable<VaultDeadlineSuggestion> suggestions) =>
        [.. PendingOf(d, suggestions).Select(s => new VaultSuggestedDeadline(s.Id, s.Title, s.DueOn, s.Reason, s.Kind))];

    /// <summary>
    /// The Inventory type a document filed as <paramref name="kind"/> gets: the kind's own type where there is one (a contract
    /// already filed as an agreement stays one), else the type it was uploaded as.
    /// </summary>
    public static VaultDocumentType TypeFor(string kind, VaultDocumentType current) => kind switch
    {
        IntakeDocumentKinds.Contract => current is VaultDocumentType.Agreement or VaultDocumentType.Contract ? current : VaultDocumentType.Contract,
        IntakeDocumentKinds.W9 => VaultDocumentType.W9,
        IntakeDocumentKinds.CertificateOfInsurance => VaultDocumentType.CertificateOfInsurance,
        _ => current,
    };

    /// <summary>What is wrong with the confirmation, by field; empty when it can be filed.</summary>
    public static Dictionary<string, string[]> Validate(ConfirmReviewRequest r, IReadOnlyList<VaultDeadlineSuggestion> pending)
    {
        var errors = new Dictionary<string, string[]>();
        if (r.Kind is null || !FileableKinds.Contains(r.Kind)) errors["kind"] = ["Pick what kind of document it is."];
        TitleProblem(r.Title, "title", errors);
        DayProblem(r.ExpiresOn, "expiresOn", "That expiry date does not look right.", errors);
        DayProblem(r.DocumentDate, "documentDate", "That date does not look right.", errors);

        var deadlines = r.Deadlines ?? [];
        if (deadlines.Select(d => d.SuggestionId).Distinct().Count() != deadlines.Count)
            errors["deadlines"] = ["Each suggested deadline can be picked once."];
        else if (deadlines.Any(d => pending.All(p => p.Id != d.SuggestionId)))
            errors["deadlines"] = ["A suggested deadline is no longer there. Reload the list."];
        else if (deadlines.Any(d => string.IsNullOrWhiteSpace(d.Title) || d.Title.Trim().Length > MaxTitleLength))
            errors["deadlines"] = [$"Give every deadline you keep a title of {MaxTitleLength} characters or fewer."];
        else if (deadlines.Any(d => d.DueOn < Earliest || d.DueOn > Latest))
            errors["deadlines"] = ["A deadline's date does not look right."];

        if (r.Kind == IntakeDocumentKinds.Contract)
        {
            if (r.Contract is not { } c)
            {
                errors["contract"] = ["Fill in the contract to draft."];
            }
            else
            {
                if (string.IsNullOrWhiteSpace(c.ClientName)) errors["contract.clientName"] = ["Pick the client or name a new one."];
                else if (c.ClientName.Trim().Length > MaxClientNameLength)
                    errors["contract.clientName"] = [$"Keep the client's name to {MaxClientNameLength} characters."];
                TitleProblem(c.Title, "contract.title", errors);
                if (c.StartDate < Earliest || c.StartDate > Latest) errors["contract.startDate"] = ["Pick the day the contract starts."];
                if (c.EndDate is { } end && (end < c.StartDate || end > Latest)) errors["contract.endDate"] = ["The end date is on or after the start date."];
                foreach (var (key, problem) in ContractDocumentBillingRules.Problems(c.Billing, "contract.billing")) errors[key] = problem;
            }
        }
        return errors;
    }

    /// <summary>
    /// Files the document as confirmed: its type, title, date and expiry, status Filed, and the picked suggestions marked. Returns
    /// the events to publish: a <see cref="DocumentDeadlineConfirmed"/> per picked suggestion and, for a contract, one
    /// <see cref="ContractDocumentConfirmed"/>. Every text is masked. Check <see cref="Validate"/> first.
    /// </summary>
    public static List<object> Confirm(VaultDocument document, ConfirmReviewRequest r, IReadOnlyList<VaultDeadlineSuggestion> pending,
        string tenant, DateTimeOffset now)
    {
        document.Type = TypeFor(r.Kind, document.Type);
        document.Title = Cut(AccountNumbers.Mask(OneLine(r.Title))!, MaxTitleLength);
        document.ExpiresOn = r.ExpiresOn;
        document.DocumentDate = r.DocumentDate;
        document.IntakeStatus = VaultIntakeStatus.Filed;
        document.IntakeKind = r.Kind;
        document.IntakeNote = null;
        document.IntakeUpdatedAt = now;
        document.FiledAt = now;

        var events = new List<object>();
        foreach (var picked in r.Deadlines ?? [])
        {
            var suggestion = pending.Single(p => p.Id == picked.SuggestionId);
            suggestion.Chosen = true;
            events.Add(new DocumentDeadlineConfirmed(tenant, document.EntityId, document.Id, suggestion.Id,
                Cut(AccountNumbers.Mask(OneLine(picked.Title))!, MaxTitleLength), picked.DueOn, suggestion.Kind,
                string.IsNullOrWhiteSpace(suggestion.Reason) ? null : suggestion.Reason, now));
        }

        if (r.Kind == IntakeDocumentKinds.Contract && r.Contract is { } c)
        {
            var billing = c.Billing with
            {
                Milestones = c.Billing.Milestones?.Select(m => m with { Name = Cut(AccountNumbers.Mask(OneLine(m.Name))!, ContractDocumentBillingRules.MaxMilestoneNameLength) }).ToList(),
            };
            events.Add(new ContractDocumentConfirmed(tenant, document.EntityId, document.Id, Guid.CreateVersion7(), c.ClientId,
                Cut(AccountNumbers.Mask(OneLine(c.ClientName))!, MaxClientNameLength), Cut(AccountNumbers.Mask(OneLine(c.Title))!, MaxTitleLength),
                c.StartDate, c.EndDate, billing, now));
        }
        return events;
    }

    /// <summary>Turns what was read down: nothing is filed, and nothing read is kept.</summary>
    public static void Reject(VaultDocument document, DateTimeOffset now)
    {
        document.IntakeStatus = VaultIntakeStatus.Rejected;
        document.IntakeKind = null;
        document.IntakeKindConfidence = null;
        document.IntakeFields = [];
        document.IntakeDeadlinesExpected = 0;
        document.IntakeNote = null;
        document.IntakeUpdatedAt = now;
    }

    private static void TitleProblem(string? title, string key, Dictionary<string, string[]> errors)
    {
        if (string.IsNullOrWhiteSpace(title)) errors[key] = ["A title is required."];
        else if (title.Trim().Length > MaxTitleLength) errors[key] = [$"Keep the title to {MaxTitleLength} characters."];
    }

    private static void DayProblem(DateOnly? day, string key, string problem, Dictionary<string, string[]> errors)
    {
        if (day is { } d && (d < Earliest || d > Latest)) errors[key] = [problem];
    }

    private static string OneLine(string text) => string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private static string Cut(string text, int max) => text.Length <= max ? text : text[..max].TrimEnd();
}

/// <summary>
/// What was read (#50): the kind and fields, kept with the document if it is the answer it waits for. A repeated or older one
/// changes nothing. Returns nothing: the owner reviews it before anything is filed.
/// </summary>
public static class DocumentClassifiedHandler
{
    public static async Task Handle(DocumentClassified message, IVaultStore store, CancellationToken ct)
    {
        await using var session = store.LightweightSession(message.TenantId);
        if (await session.LoadAsync<VaultDocument>(message.DocumentId, ct) is not { } document
            || VaultIdDocuments.IsIdDocument(document.Type)
            || !VaultIntake.IsAwaited(document, message.RequestId, message.EntityId))
            return;

        VaultIntake.RecordClassified(document, message);
        session.Store(document);
        // A document that turned out to look like a personal ID keeps no suggestion either.
        if (document.IntakeStatus != VaultIntakeStatus.NeedsReview)
            session.DeleteWhere<VaultDeadlineSuggestion>(x => x.DocumentId == document.Id);
        await session.SaveChangesAsync(ct);
    }
}

/// <summary>
/// One suggested deadline (#50), kept for the review of its document. It may come before or after the document's
/// classification; a redelivery stores the same suggestion again, and one for an older request or a reviewed document is
/// dropped.
/// </summary>
public static class DeadlineSuggestedHandler
{
    public static async Task Handle(DeadlineSuggested message, IVaultStore store, CancellationToken ct)
    {
        await using var session = store.LightweightSession(message.TenantId);
        if (await session.LoadAsync<VaultDocument>(message.DocumentId, ct) is not { } document || !VaultReview.Accepts(document, message))
            return;

        session.Store(VaultReview.Suggestion(message));
        await session.SaveChangesAsync(ct);
    }
}

[MartenStore(typeof(IVaultStore))]
public static class ConfirmVaultReviewHandler
{
    [Transactional]
    public static async Task<(ReviewConfirmedResponse, OutgoingMessages)> Handle(
        ConfirmVaultReview command, IDocumentSession session, TimeProvider clock, CancellationToken ct)
    {
        var messages = new OutgoingMessages();
        var document = await session.LoadAsync<VaultDocument>(command.DocumentId, ct);
        // Reviewed, read again or deleted since the endpoint looked: nothing is filed twice.
        if (document is null || document.EntityId != command.EntityId || !VaultReview.IsWaiting(document) || document.IntakeRequestId != command.RequestId)
            return (new ReviewConfirmedResponse(null, 0, false), messages);

        var pending = VaultReview.PendingOf(document, await DocumentsModule.SuggestionsOf(session, document, ct));
        if (VaultReview.Validate(command.Request, pending).Count > 0) return (new ReviewConfirmedResponse(null, 0, false), messages);

        var now = clock.GetUtcNow();
        var expiresBefore = document.ExpiresOn;
        var events = VaultReview.Confirm(document, command.Request, pending, session.TenantId, now);
        session.Store(document);
        foreach (var chosen in pending.Where(p => p.Chosen)) session.Store(chosen);
        session.Insert(DocumentsModule.AuditEntry(document, VaultAuditAction.Filed, command.UserId, now));
        if (expiresBefore != document.ExpiresOn)
            session.Insert(DocumentsModule.AuditEntry(document, VaultAuditAction.ExpiryChanged, command.UserId, now));
        messages.AddRange(events);

        return (new ReviewConfirmedResponse(VaultDocumentResponse.From(document, DocumentsModule.Today(clock)),
            events.OfType<DocumentDeadlineConfirmed>().Count(), events.OfType<ContractDocumentConfirmed>().Any()), messages);
    }
}
