namespace CoinOp.Contracts.Documents;

/// <summary>
/// Published by the Documents module (#29) once per expiry date, when an Inventory document runs out within
/// <see cref="DocumentExpiryRules.NoticeDays"/> days. A new expiry date (a renewed certificate, or the date edited) is a new
/// date, so it gets its own notice when that one comes near. Nothing consumes it yet (Levels, #33, will).
/// </summary>
/// <param name="Type">The document type's name, such as CertificateOfInsurance or License.</param>
/// <param name="ExpiresOn">The last day the document is good for.</param>
public sealed record DocumentExpiring(
    Guid DocumentId,
    string TenantId,
    Guid EntityId,
    string Title,
    string Type,
    DateOnly ExpiresOn,
    DateTimeOffset NoticedAt);

/// <summary>The numbers behind <see cref="DocumentExpiring"/>, so consumers and the UI agree on them.</summary>
public static class DocumentExpiryRules
{
    /// <summary>A document is expiring from this many days before its expiry date, and expired the day after it.</summary>
    public const int NoticeDays = 30;
}
