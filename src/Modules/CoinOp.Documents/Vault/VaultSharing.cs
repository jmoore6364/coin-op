using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;

namespace CoinOp.Documents.Vault;

/// <summary>
/// Expiring share links (#26). A link's token is 32 random bytes (base64url): it is shown to the owner once, when the link is
/// made, and only its SHA-256 is kept. The token is the permission to download, so it never goes in the database or a log.
/// </summary>
public static class VaultShareTokens
{
    public const int TokenBytes = 32;

    /// <summary>Longer than any token this makes; anything longer is not looked up at all.</summary>
    public const int MaxTokenLength = 64;

    /// <summary>A new unguessable token, safe in a URL path.</summary>
    public static string NewToken() => Base64Url(RandomNumberGenerator.GetBytes(TokenBytes));

    /// <summary>What is stored and looked up: the token's SHA-256, lower-case hex.</summary>
    public static string Hash(string token) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    /// <summary>Whether the text could be a token at all (length and URL-safe base64 characters).</summary>
    public static bool LooksLikeToken(string? token) =>
        !string.IsNullOrEmpty(token) && token.Length <= MaxTokenLength && token.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}

/// <summary>How long a link lasts, and whether it still works.</summary>
public static class VaultShareRules
{
    public const int DefaultDays = 7;
    public const int MaxDays = 30;

    /// <summary>The link's lifetime in days, or an error when it is out of range. Null means the default.</summary>
    public static (int Days, string? Error) Lifetime(int? days) => days switch
    {
        null => (DefaultDays, null),
        < 1 or > MaxDays => (0, $"A link can last 1 to {MaxDays} days."),
        { } n => (n, null),
    };

    /// <summary>
    /// An ID document's link lifetime (#30): <see cref="VaultIdDocuments.MaxLinkHours"/> hours, which is 1 day. Null means that
    /// day; anything longer is an error.
    /// </summary>
    public static (int Days, string? Error) IdLifetime(int? days) => days switch
    {
        null or 1 => (1, null),
        _ => (0, $"A link to an ID document lasts {VaultIdDocuments.MaxLinkHours} hours (1 day) at most."),
    };

    /// <summary>Revoked wins over expired; a link stops working at the moment it expires.</summary>
    public static VaultShareLinkState StateOf(DateTimeOffset expiresAt, DateTimeOffset? revokedAt, DateTimeOffset now) =>
        revokedAt is not null ? VaultShareLinkState.Revoked
        : now >= expiresAt ? VaultShareLinkState.Expired
        : VaultShareLinkState.Active;
}

[JsonConverter(typeof(JsonStringEnumConverter<VaultShareLinkState>))]
public enum VaultShareLinkState
{
    Active,
    Expired,
    Revoked,
}

/// <summary>What happened to a document, in its audit log (#26).</summary>
[JsonConverter(typeof(JsonStringEnumConverter<VaultAuditAction>))]
public enum VaultAuditAction
{
    Uploaded,
    NewVersion,
    /// <summary>The owner downloaded it.</summary>
    Viewed,
    LinkCreated,
    /// <summary>Someone downloaded it through a share link.</summary>
    LinkOpened,
    LinkRevoked,
    /// <summary>Sent as part of a vendor packet (#28): downloaded in its ZIP, or handed out in a packet's share link.</summary>
    Sent,
    /// <summary>The owner changed (or cleared) the expiry date without a new file (#29).</summary>
    ExpiryChanged,
    Deleted,
    /// <summary>The owner confirmed what was read in the review queue (#50) and the document was filed.</summary>
    Filed,
    /// <summary>The owner turned down what was read in the review queue (#50).</summary>
    ReadingRejected,
}
