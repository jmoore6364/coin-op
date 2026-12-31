namespace CoinOp.Contracts.Clients;

/// <summary>
/// Published by the Clients module (Worlds, #42) once per end date, when an active contract ends within
/// <see cref="ClientDeadlineRules.NoticeDays"/> days. A renewal gives it a new end date, which gets its own notice when that
/// one comes near. Levels turns each into a Renewal deadline due on the end date.
/// </summary>
/// <param name="EndsOn">The contract's last day, as it stands.</param>
public sealed record ContractRenewalDue(
    string TenantId,
    Guid EntityId,
    Guid ClientId,
    Guid ContractId,
    string ClientName,
    string ContractTitle,
    DateOnly EndsOn,
    DateTimeOffset NoticedAt);

/// <summary>
/// Published by the Clients module (Worlds, #42) once per due date, when a client requirement (a document the client asks
/// for, such as a certificate of insurance) is due within <see cref="ClientDeadlineRules.NoticeDays"/> days. When it is
/// renewed or its date is edited, the new date gets its own notice. Levels turns each into a ClientRequirement deadline.
/// </summary>
/// <param name="Type">The requirement type's name: CertificateOfInsurance, BankProof, WorkersCompForm, W9 or Other.</param>
/// <param name="Name">What the client asks for, as the owner named it (or the type's name).</param>
/// <param name="DocumentId">The Inventory document it is linked to, if any. Only the id: Clients never reads documents.</param>
public sealed record ClientRequirementDue(
    string TenantId,
    Guid EntityId,
    Guid ClientId,
    Guid RequirementId,
    string ClientName,
    string Type,
    string Name,
    DateOnly DueOn,
    Guid? DocumentId,
    DateTimeOffset NoticedAt);

/// <summary>The numbers behind the Clients deadline events, so consumers and the UI agree on them.</summary>
public static class ClientDeadlineRules
{
    /// <summary>A contract end or a requirement is noticed from this many days before its date.</summary>
    public const int NoticeDays = 30;
}

/// <summary>
/// Asks the Clients module (request/reply over Wolverine, run for the account's tenant) to run its renewal and requirement
/// check now, as the sweep does on its timer. Levels sends it for "check now". The answer lists the notices it sent: each is
/// also published as usual, once per date, so a check finds only what the sweep did not.
/// </summary>
public sealed record CheckClientDeadlines(string TenantId);

/// <summary>The answer to <see cref="CheckClientDeadlines"/>.</summary>
public sealed record ClientDeadlinesChecked(IReadOnlyList<ContractRenewalDue> Renewals, IReadOnlyList<ClientRequirementDue> Requirements);
