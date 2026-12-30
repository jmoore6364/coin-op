using System.Text.Json.Serialization;
using CoinOp.Contracts.Documents;

namespace CoinOp.Documents.Vault;

/// <summary>Where a document stands against its expiry date (#29).</summary>
[JsonConverter(typeof(JsonStringEnumConverter<VaultExpiryState>))]
public enum VaultExpiryState
{
    /// <summary>It has no expiry date.</summary>
    None,
    /// <summary>More than <see cref="DocumentExpiryRules.NoticeDays"/> days to go.</summary>
    Current,
    /// <summary>It runs out within <see cref="DocumentExpiryRules.NoticeDays"/> days (the expiry date itself included).</summary>
    Expiring,
    /// <summary>The expiry date has passed.</summary>
    Expired,
}

/// <summary>
/// Expiring items (#29): a document is expiring from <see cref="DocumentExpiryRules.NoticeDays"/> days before its expiry date,
/// through the date itself, and expired after it. It stays that way until it is refreshed: a new version with a later expiry
/// date, or the date edited. <see cref="DocumentExpiring"/> goes out once per expiry date.
/// </summary>
public static class VaultExpiry
{
    public static VaultExpiryState StateOf(DateOnly? expiresOn, DateOnly today)
    {
        if (expiresOn is not { } date) return VaultExpiryState.None;
        if (date < today) return VaultExpiryState.Expired;
        return date.DayNumber - today.DayNumber <= DocumentExpiryRules.NoticeDays ? VaultExpiryState.Expiring : VaultExpiryState.Current;
    }

    /// <summary>Days from <paramref name="today"/> to the expiry date: 0 on the day, negative once it has passed.</summary>
    public static int? DaysLeft(DateOnly? expiresOn, DateOnly today) => expiresOn is { } date ? date.DayNumber - today.DayNumber : null;

    /// <summary>The first day <see cref="DocumentExpiring"/> may go out for <paramref name="expiresOn"/>.</summary>
    public static DateOnly NoticeFrom(DateOnly expiresOn) => expiresOn.AddDays(-DocumentExpiryRules.NoticeDays);

    /// <summary>
    /// Whether <see cref="DocumentExpiring"/> is due today: the document is expiring (not yet expired) and no notice went out
    /// for this expiry date. A document uploaded already expired gets none.
    /// </summary>
    public static bool NoticeDue(DateOnly? expiresOn, DateOnly? noticeSentFor, DateOnly today) =>
        StateOf(expiresOn, today) == VaultExpiryState.Expiring && noticeSentFor != expiresOn;
}
