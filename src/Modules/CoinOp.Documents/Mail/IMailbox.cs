namespace CoinOp.Documents.Mail;

/// <summary>
/// A mail provider the owner signs in to (Gmail for now). It builds the sign-in link, turns the answer into a
/// refresh token, and opens the mailbox with it. Only the owner starts the sign-in, from the settings screen;
/// nothing here signs in by itself. Tests use a fake.
/// </summary>
public interface IMailProvider
{
    /// <summary>"Gmail", or "Sample" for previews and end-to-end tests.</summary>
    string Name { get; }

    /// <summary>True when the app has what it needs to start a sign-in (for Gmail: a client id and secret).</summary>
    bool IsConfigured { get; }

    /// <summary>Where to send the owner's browser to grant read-only access.</summary>
    Uri AuthorizationUrl(string state, string redirectUri, string codeChallenge);

    /// <summary>Exchanges the code the provider sent back for a refresh token and the mailbox's address.</summary>
    Task<MailAuthorization> ExchangeCodeAsync(string code, string redirectUri, string codeVerifier, CancellationToken ct);

    /// <summary>The mailbox the refresh token gives access to.</summary>
    IMailbox Open(string refreshToken);
}

public sealed record MailAuthorization(string RefreshToken, string Account);

/// <summary>Read-only access to one mailbox.</summary>
public interface IMailbox
{
    /// <summary>The ids of the newest messages under <paramref name="label"/>, newest first, at most <paramref name="max"/>.</summary>
    Task<IReadOnlyList<string>> ListMessageIdsAsync(string label, int max, CancellationToken ct);

    /// <summary>One message with its bodies and attachments.</summary>
    Task<MailMessage> GetMessageAsync(string id, CancellationToken ct);
}

/// <summary>A message as the pickup needs it. Bodies are null when the message has none of that kind.</summary>
public sealed record MailMessage(
    string Id,
    string Subject,
    DateTimeOffset? ReceivedAt,
    string? HtmlBody,
    string? TextBody,
    IReadOnlyList<MailAttachment> Attachments);

/// <param name="Inline">Shown inside the message (a logo, a signature image) rather than attached to it.</param>
public sealed record MailAttachment(string FileName, string ContentType, byte[] Content, bool Inline);

/// <summary>The mailbox could not be read: the access was taken back, the label is missing, the provider is down.</summary>
public sealed class MailboxException(string message, Exception? inner = null) : Exception(message, inner);
