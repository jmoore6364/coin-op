using CoinOp.Contracts.Documents;
using JasperFx.Events;
using Marten;
using Microsoft.Extensions.Logging;

namespace CoinOp.Clients;

// Worlds (#50): a contract confirmed in Inventory's review queue starts a DRAFT contract here, through Inventory's
// ContractDocumentConfirmed event (CoinOp.Contracts.Documents). Nothing is ever signed from it. The client is the one the
// owner picked, else the player's client of that name (ignoring case), else a new client of that name. The event names the
// new contract's stream id, so a redelivery drafts nothing more. Clients never reads Inventory's data.
public sealed partial class ClientsModule
{
    /// <summary>Drafts the contract the event asks for, once. Returns the contract id, or null when nothing was drafted.</summary>
    internal static async Task<Guid?> DraftFromDocument(ContractDocumentConfirmed e, IClientsStore store, TimeProvider clock, ILogger log, CancellationToken ct)
    {
        var terms = ContractFromDocument.Terms(e.Billing);
        var errors = new Dictionary<string, string[]>();
        ContractRules.ValidateTerms(terms, errors);
        if (terms is null || errors.Count > 0)
        {
            // Inventory checks the same rules before it publishes, so this is a bug: say so without any of the document's words.
            log.LogWarning("Contract from document {DocumentId} not drafted: its billing terms are not valid", e.DocumentId);
            return null;
        }

        await using var session = store.LightweightSession(e.TenantId);
        // One at a time per entity, like a client saved by hand: two deliveries at once cannot both make the client.
        await LockClientsOf(session, e.EntityId, ct);
        if (await session.Events.FetchStreamStateAsync(e.ContractId, ct) is not null) return null;

        var clients = await session.Query<Client>().Where(c => c.EntityId == e.EntityId).ToListAsync(ct);
        var now = clock.GetUtcNow();
        var client = ContractFromDocument.ClientFor(e, clients);
        if (client is null)
        {
            client = new Client { Id = Guid.CreateVersion7(), EntityId = e.EntityId, CreatedAt = now };
            client.Apply(new ClientDetails(ContractFromDocument.ClientName(e.ClientName), [], null), now);
            session.Insert(client);
        }

        var drafted = new ContractDrafted(e.ContractId, client.Id, e.EntityId, ContractFromDocument.Title(e.Title), e.StartDate,
            e.EndDate is { } end && end >= e.StartDate ? end : null, ContractRules.Clean(terms), now);
        session.Events.StartStream<Contract>(drafted.ContractId, drafted);
        try
        {
            await session.SaveChangesAsync(ct);
        }
        catch (ExistingStreamIdCollisionException)
        {
            return null;
        }
        return drafted.ContractId;
    }
}

/// <summary>The pure rules for a draft contract made from a confirmed document (#50).</summary>
public static class ContractFromDocument
{
    public const string UnnamedClient = "Unnamed client";

    /// <summary>The client it goes under: the one picked, if it is the entity's; else the entity's client of that name; else none.</summary>
    public static Client? ClientFor(ContractDocumentConfirmed e, IReadOnlyList<Client> clients) =>
        (e.ClientId is { } id ? clients.FirstOrDefault(c => c.Id == id && c.EntityId == e.EntityId) : null)
        ?? clients.FirstOrDefault(c => c.EntityId == e.EntityId && string.Equals(c.Name.Trim(), e.ClientName?.Trim(), StringComparison.OrdinalIgnoreCase));

    public static string ClientName(string? name) =>
        string.IsNullOrWhiteSpace(name) ? UnnamedClient : Cut(name.Trim(), ClientRules.MaxNameLength);

    public static string Title(string? title) =>
        string.IsNullOrWhiteSpace(title) ? "Contract" : Cut(title.Trim(), ContractRules.MaxTitleLength);

    /// <summary>The billing terms in Worlds' shape, or null when the kind or a choice is not one Worlds knows.</summary>
    public static BillingTerms? Terms(ContractDocumentBilling? b) => b?.Kind switch
    {
        ContractDocumentBillingRules.Retainer when Enum.TryParse<RetainerPeriod>(b.Every, out var every) && Enum.IsDefined(every) =>
            new BillingTerms(BillingKind.Retainer, AmountCents: b.AmountCents, Every: every, DueDay: b.DueDay),
        ContractDocumentBillingRules.Hourly when Enum.TryParse<InvoiceCadence>(b.Cadence, out var cadence) && Enum.IsDefined(cadence) =>
            new BillingTerms(BillingKind.Hourly, HourlyRateCents: b.HourlyRateCents, Cadence: cadence, ExpectedHours: b.ExpectedHours),
        ContractDocumentBillingRules.Milestone =>
            new BillingTerms(BillingKind.Milestone, Milestones: [.. (b.Milestones ?? []).Select(m => new Milestone(m.Name, m.AmountCents, m.DueDate))]),
        _ => null,
    };

    private static string Cut(string text, int max) => text.Length <= max ? text : text[..max].TrimEnd();
}

/// <summary>Starts a draft contract for a contract confirmed in Inventory's review queue (#50). Returns nothing.</summary>
public static class ContractDocumentConfirmedHandler
{
    public static async Task Handle(ContractDocumentConfirmed message, IClientsStore store, TimeProvider clock, ILogger<ClientsModule> log, CancellationToken ct) =>
        await ClientsModule.DraftFromDocument(message, store, clock, log, ct);
}
