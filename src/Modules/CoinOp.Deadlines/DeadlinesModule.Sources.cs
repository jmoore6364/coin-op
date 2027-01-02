using CoinOp.Contracts.Clients;
using CoinOp.Contracts.Documents;
using CoinOp.Contracts.Subscriptions;
using CoinOp.SharedKernel.Tenancy;
using Marten;
using Marten.Metadata;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Wolverine;

namespace CoinOp.Deadlines;

// Levels (#33): deadlines made from other modules' events. Inventory's DocumentExpiring becomes "Renew <title>" due on the
// expiry date; Lives' RenewalDue becomes "<vendor> renews" due on the bill date. Both are Renewal deadlines of the entity the
// event names, with the source module and record set. Worlds (#42) adds two: ContractRenewalDue becomes a Renewal
// "Renew <client>: <contract>" due on the end date, and ClientRequirementDue a ClientRequirement "<document> for <client>"
// due on its renew-by date. Deadlines only reads the events (CoinOp.Contracts), never the other modules' data or schemas.
//
// The review queue (#50) adds one more: DocumentDeadlineConfirmed, a suggested deadline the owner kept when confirming a read
// document, becomes a deadline of its kind (Renewal or Task) with the title the owner left, the reason as its notes, and the
// document as its source ("from Inventory"). It shares the document's key, so an expiry notice for the same day adds nothing.
//
// Once per source and date: a DeadlineSourceNotice, keyed by module, record and date, is saved with the deadline. A
// redelivered event finds it and adds nothing, even after the deadline was done, skipped or deleted. A new date (a renewed
// certificate, the next bill) is a new notice and a new deadline.
public sealed partial class DeadlinesModule
{
    private static void ConfigureSources(StoreOptions opts)
    {
        opts.Schema.For<DeadlineSourceNotice>().Identity(x => x.Id);
    }

    private static void MapSourceRoutes(RouteGroupBuilder group)
    {
        // "Check now": runs Inventory's expiry check, Lives' renewal check and Worlds' contract and requirement check for the
        // account at once (they also run on their own timers) and adds the deadlines they call for. Answers with the ones added for this player, and how many for others.
        group.MapPost("/sources/check", async Task<Results<Ok<DeadlineSourcesCheckedResponse>, ProblemHttpResult>> (
            Guid entityId, ICurrentUser user, IDeadlinesStore store, IMessageBus bus, TimeProvider clock, CancellationToken ct) =>
        {
            if (!user.CanAccess(new EntityId(entityId))) return NotYourPlayer();

            var tenant = user.TenantId.Value;
            var expiries = await bus.InvokeForTenantAsync<DocumentExpiriesChecked>(tenant, new CheckDocumentExpiries(tenant), ct);
            var renewals = await bus.InvokeForTenantAsync<RenewalsChecked>(tenant, new CheckRenewals(tenant), ct);
            var clients = await bus.InvokeForTenantAsync<ClientDeadlinesChecked>(tenant, new CheckClientDeadlines(tenant), ct);

            // The same notices are published as events too: whichever gets here first adds the deadline, and both find it.
            // The checks only answer with notices they had not sent before, so every one of these is new.
            var added = new List<Deadline>();
            var sources = expiries.Notices.Select(DeadlineSources.From)
                .Concat(renewals.Notices.Select(DeadlineSources.From))
                .Concat(clients.Renewals.Select(DeadlineSources.From))
                .Concat(clients.Requirements.Select(DeadlineSources.From));
            foreach (var source in sources)
            {
                if (await DeadlineSources.Add(store, source, clock, ct) is { } deadline && added.All(d => d.Id != deadline.Id)) added.Add(deadline);
            }

            var today = Today(clock);
            return TypedResults.Ok(new DeadlineSourcesCheckedResponse(
                added.Where(d => d.EntityId == entityId)
                    .OrderBy(d => d.DueDate).ThenBy(d => d.Title, StringComparer.OrdinalIgnoreCase)
                    .Select(d => DeadlineResponse.From(d, today)).ToList(),
                added.Count(d => d.EntityId != entityId)));
        }).WithName("CheckDeadlineSources");
    }
}

/// <summary>What a check found: the deadlines added for this player, and how many were added for the account's other players.</summary>
public sealed record DeadlineSourcesCheckedResponse(List<DeadlineResponse> Added, int AddedForOtherPlayers);

/// <summary>
/// Remembers that a source's notice for one date was turned into a deadline, so it never is again. Kept when the deadline is
/// deleted. The id is <see cref="DeadlineSources.Key"/>.
/// </summary>
public sealed class DeadlineSourceNotice : ITenanted
{
    public string Id { get; set; } = "";
    /// <summary>Filled in by Marten (conjoined tenancy).</summary>
    public string? TenantId { get; set; }
    public string SourceModule { get; set; } = "";
    public string SourceId { get; set; } = "";
    public DateOnly SourceDate { get; set; }
    public Guid DeadlineId { get; set; }
    public DateTimeOffset ReceivedAt { get; set; }
}

/// <summary>A deadline another module's event calls for, before it is saved.</summary>
public sealed record SourcedDeadline(
    string TenantId,
    Guid EntityId,
    string SourceModule,
    Guid SourceId,
    DateOnly DueDate,
    string Title,
    string? Notes,
    DeadlineKind Kind = DeadlineKind.Renewal)
{
    public string Key => DeadlineSources.Key(SourceModule, SourceId, DueDate);
}

/// <summary>Turns other modules' events into deadlines (Renewal, or ClientRequirement), once per source and date.</summary>
public static class DeadlineSources
{
    /// <summary>The source module names, as <see cref="Deadline.SourceModule"/> has them.</summary>
    public const string Documents = "Documents";
    public const string Subscriptions = "Subscriptions";
    public const string Clients = "Clients";

    public static string Key(string module, Guid sourceId, DateOnly date) => $"{module}:{sourceId:N}:{date:yyyy-MM-dd}";

    public static SourcedDeadline From(DocumentExpiring e) =>
        new(e.TenantId, e.EntityId, Documents, e.DocumentId, e.ExpiresOn, Title("Renew ", e.Title, ""), null);

    public static SourcedDeadline From(RenewalDue e) =>
        new(e.TenantId, e.EntityId, Subscriptions, e.SubscriptionId, e.BillsOn, Title("", e.Vendor, " renews"),
            e.Drained ? $"Unused for {SubscriptionRules.DrainedAfterDays} days or more: keep it or cancel it before it bills." : null);

    /// <summary>A suggested deadline the owner kept in the review queue (#50), as the owner left it. Its kind is Renewal or Task.</summary>
    public static SourcedDeadline From(DocumentDeadlineConfirmed e) =>
        new(e.TenantId, e.EntityId, Documents, e.DocumentId, e.DueOn, Title("", e.Title, ""), string.IsNullOrWhiteSpace(e.Reason) ? null : e.Reason.Trim(),
            KindOf(e.Kind));

    /// <summary>The kind a confirmed suggestion names: Renewal, Filing, ClientRequirement or Task; anything else a Task.</summary>
    public static DeadlineKind KindOf(string? kind) =>
        Enum.TryParse<DeadlineKind>(kind, ignoreCase: true, out var k) && Enum.IsDefined(k) && !int.TryParse(kind, out _) ? k : DeadlineKind.Task;

    /// <summary>A contract ending soon (#42): "Renew Sample Client: Retainer", due on the end date.</summary>
    public static SourcedDeadline From(ContractRenewalDue e) =>
        new(e.TenantId, e.EntityId, Clients, e.ContractId, e.EndsOn, Title("Renew ", Join(e.ClientName, e.ContractTitle), ""), null);

    /// <summary>A client requirement due (#42): "Certificate of insurance for Sample Client", due on its renew-by date.</summary>
    public static SourcedDeadline From(ClientRequirementDue e) =>
        new(e.TenantId, e.EntityId, Clients, e.RequirementId, e.DueOn,
            Title("", string.IsNullOrWhiteSpace(e.ClientName) ? e.Name : $"{e.Name} for {e.ClientName}", ""), null, DeadlineKind.ClientRequirement);

    private static string Join(string? client, string? contract) =>
        string.IsNullOrWhiteSpace(client) ? contract ?? "" : string.IsNullOrWhiteSpace(contract) ? client : $"{client}: {contract}";

    /// <summary>
    /// <paramref name="prefix"/> + <paramref name="name"/> + <paramref name="suffix"/>, with the name shortened (ending in "…")
    /// so the whole fits <see cref="DeadlineRules.MaxTitleLength"/>. A blank name reads "Untitled".
    /// </summary>
    public static string Title(string prefix, string? name, string suffix)
    {
        var n = string.IsNullOrWhiteSpace(name) ? "Untitled" : string.Join(' ', name.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        var room = DeadlineRules.MaxTitleLength - prefix.Length - suffix.Length;
        if (n.Length > room) n = n[..(room - 1)].TrimEnd() + "…";
        return prefix + n + suffix;
    }

    /// <summary>
    /// Saves the deadline and its <see cref="DeadlineSourceNotice"/> together, unless that notice is already there. Returns the
    /// notice's deadline: the new one, or the one made before (a redelivery, or "check now" and the event at once). Null when
    /// that one was deleted since.
    /// </summary>
    public static async Task<Deadline?> Add(IDeadlinesStore store, SourcedDeadline source, TimeProvider clock, CancellationToken ct)
    {
        await using var session = store.LightweightSession(source.TenantId);
        if (await session.LoadAsync<DeadlineSourceNotice>(source.Key, ct) is { } seen) return await session.LoadAsync<Deadline>(seen.DeadlineId, ct);

        var now = clock.GetUtcNow();
        var deadline = new Deadline
        {
            Id = Guid.CreateVersion7(),
            EntityId = source.EntityId,
            SourceModule = source.SourceModule,
            SourceId = source.SourceId.ToString(),
            CreatedAt = now,
        };
        deadline.Apply(new DeadlineDetails(source.Title, source.Kind, source.DueDate, source.Notes, DeadlineRecurrence.None), now);

        // Insert, not store: two at once both find no notice, and the second insert fails instead of adding a second deadline.
        session.Insert(new DeadlineSourceNotice
        {
            Id = source.Key,
            SourceModule = source.SourceModule,
            SourceId = deadline.SourceId,
            SourceDate = source.DueDate,
            DeadlineId = deadline.Id,
            ReceivedAt = now,
        });
        session.Insert(deadline);
        try
        {
            await session.SaveChangesAsync(ct);
            return deadline;
        }
        catch (JasperFx.DocumentAlreadyExistsException)
        {
            await using var query = store.QuerySession(source.TenantId);
            return await query.LoadAsync<DeadlineSourceNotice>(source.Key, ct) is { } winner
                ? await query.LoadAsync<Deadline>(winner.DeadlineId, ct)
                : null;
        }
    }
}

/// <summary>Turns Inventory's, Lives' and Worlds' notices into deadlines. Returns nothing: a deadline is not a message.</summary>
public static class DeadlineSourceHandler
{
    public static async Task Handle(DocumentExpiring message, IDeadlinesStore store, TimeProvider clock, CancellationToken ct) =>
        await DeadlineSources.Add(store, DeadlineSources.From(message), clock, ct);

    public static async Task Handle(RenewalDue message, IDeadlinesStore store, TimeProvider clock, CancellationToken ct) =>
        await DeadlineSources.Add(store, DeadlineSources.From(message), clock, ct);

    public static async Task Handle(ContractRenewalDue message, IDeadlinesStore store, TimeProvider clock, CancellationToken ct) =>
        await DeadlineSources.Add(store, DeadlineSources.From(message), clock, ct);

    public static async Task Handle(ClientRequirementDue message, IDeadlinesStore store, TimeProvider clock, CancellationToken ct) =>
        await DeadlineSources.Add(store, DeadlineSources.From(message), clock, ct);

    public static async Task Handle(DocumentDeadlineConfirmed message, IDeadlinesStore store, TimeProvider clock, CancellationToken ct) =>
        await DeadlineSources.Add(store, DeadlineSources.From(message), clock, ct);
}
