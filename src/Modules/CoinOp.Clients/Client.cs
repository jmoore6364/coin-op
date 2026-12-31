using Marten.Metadata;

namespace CoinOp.Clients;

// Worlds (#38): a client of one entity (normally the business). Its contracts are event-sourced streams (Contract.cs).

/// <summary>What you can set on a client. The entity is fixed when it is created.</summary>
/// <param name="PayerNames">
/// The names the bank shows on this client's deposits (aliases), used to match payments (#40). Each one belongs to one
/// client of the entity.
/// </param>
public sealed record ClientDetails(string Name, List<string>? PayerNames, string? ContactNotes);

/// <param name="ActiveContracts">How many of its contracts are signed and not ended.</param>
/// <param name="DraftContracts">How many are drafts, not signed yet.</param>
public sealed record ClientResponse(
    Guid Id,
    Guid EntityId,
    string Name,
    List<string> PayerNames,
    string? ContactNotes,
    int ActiveContracts,
    int DraftContracts)
{
    public static ClientResponse From(Client c, IEnumerable<Contract> contracts)
    {
        var own = contracts.Where(x => x.ClientId == c.Id).ToList();
        return new(c.Id, c.EntityId, c.Name, c.PayerNames, c.ContactNotes,
            own.Count(x => x.Status == ContractStatus.Active), own.Count(x => x.Status == ContractStatus.Draft));
    }
}

public sealed class Client : ITenanted
{
    public Guid Id { get; set; }
    /// <summary>Filled in by Marten (conjoined tenancy).</summary>
    public string? TenantId { get; set; }
    public Guid EntityId { get; set; }
    public string Name { get; set; } = "";
    public List<string> PayerNames { get; set; } = [];
    public string? ContactNotes { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }

    public void Apply(ClientDetails d, DateTimeOffset now)
    {
        Name = d.Name.Trim();
        PayerNames = ClientRules.CleanPayerNames(d.PayerNames);
        ContactNotes = string.IsNullOrWhiteSpace(d.ContactNotes) ? null : d.ContactNotes.Trim();
        UpdatedAt = now;
    }
}

public static class ClientRules
{
    public const int MaxNameLength = 120;
    public const int MaxPayerNames = 20;
    public const int MaxNotesLength = 2000;

    /// <summary>Trimmed, blanks dropped, one of each (ignoring case), in the order given.</summary>
    public static List<string> CleanPayerNames(IEnumerable<string?>? names) =>
        (names ?? []).Where(n => !string.IsNullOrWhiteSpace(n)).Select(n => n!.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    /// <param name="others">The entity's other clients: a payer name can belong to only one, or a deposit could match two.</param>
    public static Dictionary<string, string[]> Validate(ClientDetails d, IEnumerable<Client> others)
    {
        var errors = new Dictionary<string, string[]>();
        if (string.IsNullOrWhiteSpace(d.Name)) errors["name"] = ["Name is required."];
        else if (d.Name.Trim().Length > MaxNameLength) errors["name"] = [$"Name must be {MaxNameLength} characters or fewer."];

        var payers = CleanPayerNames(d.PayerNames);
        if (payers.Count > MaxPayerNames) errors["payerNames"] = [$"Keep {MaxPayerNames} payer names or fewer."];
        else if (payers.Any(p => p.Length > MaxNameLength)) errors["payerNames"] = [$"A payer name must be {MaxNameLength} characters or fewer."];
        else
        {
            foreach (var other in others)
            {
                var taken = payers.FirstOrDefault(p => other.PayerNames.Contains(p, StringComparer.OrdinalIgnoreCase));
                if (taken is null) continue;
                errors["payerNames"] = [$"\"{taken}\" is already a payer name of {other.Name}."];
                break;
            }
        }

        if (d.ContactNotes?.Trim().Length > MaxNotesLength) errors["contactNotes"] = [$"Notes must be {MaxNotesLength} characters or fewer."];
        return errors;
    }
}
