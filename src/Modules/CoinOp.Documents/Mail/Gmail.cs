using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Options;

namespace CoinOp.Documents.Mail;

/// <summary>
/// Gmail over its REST API with OAuth 2.0 (authorization code + PKCE). The only scope asked for is
/// gmail.readonly: the app can never send, delete or change mail. The client id and secret are the owner's own
/// (docs/gmail-setup.md). Never called by tests.
/// </summary>
public sealed class GmailProvider(HttpClient http, IOptions<MailOptions> options) : IMailProvider
{
    public const string Scope = "https://www.googleapis.com/auth/gmail.readonly";
    private const string AuthEndpoint = "https://accounts.google.com/o/oauth2/v2/auth";
    private const string TokenEndpoint = "https://oauth2.googleapis.com/token";
    internal const string ApiBase = "https://gmail.googleapis.com/gmail/v1/users/me/";

    private MailOptions Options => options.Value;

    public string Name => "Gmail";

    public bool IsConfigured => !string.IsNullOrWhiteSpace(Options.ClientId) && !string.IsNullOrWhiteSpace(Options.ClientSecret);

    public Uri AuthorizationUrl(string state, string redirectUri, string codeChallenge) => new(AuthEndpoint + "?" + Query(
        ("client_id", Options.ClientId!),
        ("redirect_uri", redirectUri),
        ("response_type", "code"),
        ("scope", Scope),
        // A refresh token, so the pickup keeps working; prompt=consent makes Google send one every time.
        ("access_type", "offline"),
        ("prompt", "consent"),
        ("include_granted_scopes", "false"),
        ("code_challenge", codeChallenge),
        ("code_challenge_method", "S256"),
        ("state", state)));

    public async Task<MailAuthorization> ExchangeCodeAsync(string code, string redirectUri, string codeVerifier, CancellationToken ct)
    {
        var token = await Token(ct,
            ("code", code),
            ("client_id", Options.ClientId!),
            ("client_secret", Options.ClientSecret!),
            ("redirect_uri", redirectUri),
            ("code_verifier", codeVerifier),
            ("grant_type", "authorization_code"));
        if (string.IsNullOrEmpty(token.RefreshToken)) throw new MailboxException("Google sent no refresh token. Connect again.");
        if (token.Scope is { } scope && scope.Split(' ').Any(s => s != Scope))
            throw new MailboxException("Google granted more than read-only access. Connect again with read-only access only.");

        var profile = await Get<GmailProfile>(token.AccessToken, "profile", ct);
        return new MailAuthorization(token.RefreshToken, profile.EmailAddress ?? "");
    }

    public IMailbox Open(string refreshToken) => new GmailMailbox(this, refreshToken);

    internal async Task<string> AccessToken(string refreshToken, CancellationToken ct) => (await Token(ct,
        ("refresh_token", refreshToken),
        ("client_id", Options.ClientId!),
        ("client_secret", Options.ClientSecret!),
        ("grant_type", "refresh_token"))).AccessToken;

    private async Task<TokenResponse> Token(CancellationToken ct, params (string, string)[] form)
    {
        using var response = await http.PostAsync(TokenEndpoint, new FormUrlEncodedContent(form.Select(f => KeyValuePair.Create(f.Item1, f.Item2))), ct);
        if (!response.IsSuccessStatusCode)
        {
            // invalid_grant: the owner took the access back in their Google account, or the token expired.
            throw new MailboxException(response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized
                ? "Gmail access was refused. Connect again."
                : $"Google sign-in did not answer ({(int)response.StatusCode}).");
        }
        return await response.Content.ReadFromJsonAsync<TokenResponse>(ct) ?? throw new MailboxException("Google sent an empty answer.");
    }

    internal async Task<T> Get<T>(string accessToken, string path, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, ApiBase + path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        using var response = await http.SendAsync(request, ct);
        if (!response.IsSuccessStatusCode) throw new MailboxException($"Gmail did not answer ({(int)response.StatusCode}).");
        return await response.Content.ReadFromJsonAsync<T>(ct) ?? throw new MailboxException("Gmail sent an empty answer.");
    }

    private static string Query(params (string Key, string Value)[] pairs) =>
        string.Join('&', pairs.Select(p => $"{Uri.EscapeDataString(p.Key)}={Uri.EscapeDataString(p.Value)}"));

    private sealed record TokenResponse(
        [property: JsonPropertyName("access_token")] string AccessToken,
        [property: JsonPropertyName("refresh_token")] string? RefreshToken,
        [property: JsonPropertyName("scope")] string? Scope);

    private sealed record GmailProfile(string? EmailAddress);
}

internal sealed class GmailMailbox(GmailProvider gmail, string refreshToken) : IMailbox
{
    private string? _accessToken;

    private async Task<string> Token(CancellationToken ct) => _accessToken ??= await gmail.AccessToken(refreshToken, ct);

    public async Task<IReadOnlyList<string>> ListMessageIdsAsync(string label, int max, CancellationToken ct)
    {
        var token = await Token(ct);
        var labels = await gmail.Get<GmailLabels>(token, "labels", ct);
        var match = labels.Labels?.FirstOrDefault(l => string.Equals(l.Name, label, StringComparison.OrdinalIgnoreCase))
            ?? throw new MailboxException($"There is no label named \"{label}\" in this Gmail.");

        var list = await gmail.Get<GmailMessageList>(token, $"messages?labelIds={Uri.EscapeDataString(match.Id)}&maxResults={Math.Clamp(max, 1, 500)}", ct);
        return list.Messages?.Select(m => m.Id).ToList() ?? [];
    }

    public async Task<MailMessage> GetMessageAsync(string id, CancellationToken ct)
    {
        var token = await Token(ct);
        var message = await gmail.Get<GmailMessage>(token, $"messages/{Uri.EscapeDataString(id)}?format=full", ct);
        var read = GmailParts.Read(message);

        var attachments = new List<MailAttachment>();
        foreach (var part in read.Attachments)
        {
            var data = part.Data;
            if (data is null && part.AttachmentId is { } attachmentId)
            {
                var body = await gmail.Get<GmailBody>(token, $"messages/{Uri.EscapeDataString(id)}/attachments/{Uri.EscapeDataString(attachmentId)}", ct);
                data = body.Data;
            }
            if (data is null) continue;
            attachments.Add(new MailAttachment(part.FileName, part.MimeType, GmailParts.Decode(data), part.Inline));
        }
        return new MailMessage(message.Id, read.Subject, read.ReceivedAt, read.Html, read.Text, attachments);
    }
}

// Gmail's JSON, only the fields used.
public sealed record GmailLabels(List<GmailLabel>? Labels);
public sealed record GmailLabel(string Id, string Name);
public sealed record GmailMessageList(List<GmailMessageRef>? Messages);
public sealed record GmailMessageRef(string Id);
public sealed record GmailMessage(string Id, string? InternalDate, GmailPart? Payload);
public sealed record GmailPart(string? MimeType, string? Filename, List<GmailHeader>? Headers, GmailBody? Body, List<GmailPart>? Parts);
public sealed record GmailHeader(string Name, string Value);
public sealed record GmailBody(string? AttachmentId, long? Size, string? Data);

/// <summary>An attachment found in a message; its data is inline or must be fetched by id.</summary>
public sealed record GmailAttachmentPart(string FileName, string MimeType, string? AttachmentId, string? Data, bool Inline);

public sealed record GmailRead(string Subject, DateTimeOffset? ReceivedAt, string? Html, string? Text, IReadOnlyList<GmailAttachmentPart> Attachments);

/// <summary>Walks a Gmail message's MIME tree: the first HTML and text bodies, and every part with a file name.</summary>
public static class GmailParts
{
    public static GmailRead Read(GmailMessage message)
    {
        string? html = null, text = null;
        var attachments = new List<GmailAttachmentPart>();
        if (message.Payload is { } root) Walk(root);

        var subject = Header(message.Payload, "Subject") ?? "";
        DateTimeOffset? at = long.TryParse(message.InternalDate, out var ms) ? DateTimeOffset.FromUnixTimeMilliseconds(ms) : null;
        return new GmailRead(subject.Trim(), at, html, text, attachments);

        void Walk(GmailPart part)
        {
            var type = (part.MimeType ?? "").ToLowerInvariant();
            if (!string.IsNullOrEmpty(part.Filename))
            {
                var disposition = Header(part, "Content-Disposition") ?? "";
                var inline = disposition.TrimStart().StartsWith("inline", StringComparison.OrdinalIgnoreCase);
                attachments.Add(new GmailAttachmentPart(part.Filename, type, part.Body?.AttachmentId, part.Body?.Data, inline));
            }
            else if (type == "text/html" && html is null && part.Body?.Data is { } h) html = EncodingOf(part).GetString(Decode(h));
            else if (type == "text/plain" && text is null && part.Body?.Data is { } t) text = EncodingOf(part).GetString(Decode(t));

            foreach (var child in part.Parts ?? []) Walk(child);
        }
    }

    /// <summary>
    /// The charset the part says it is written in (its Content-Type header), such as ISO-8859-1 or windows-1252.
    /// UTF-8 when it names none, or one this machine does not know.
    /// </summary>
    public static Encoding EncodingOf(GmailPart part)
    {
        if (!MediaTypeHeaderValue.TryParse(Header(part, "Content-Type"), out var contentType)) return Encoding.UTF8;
        var charset = contentType.CharSet?.Trim().Trim('"');
        if (string.IsNullOrEmpty(charset)) return Encoding.UTF8;
        try
        {
            // The code pages (windows-1252 and the like) without registering them for the whole process.
            return CodePagesEncodingProvider.Instance.GetEncoding(charset) ?? Encoding.GetEncoding(charset);
        }
        catch (ArgumentException)
        {
            return Encoding.UTF8;
        }
    }

    /// <summary>Gmail's base64url, with or without padding.</summary>
    public static byte[] Decode(string data)
    {
        var s = data.Replace('-', '+').Replace('_', '/');
        return Convert.FromBase64String(s.PadRight(s.Length + (4 - s.Length % 4) % 4, '='));
    }

    private static string? Header(GmailPart? part, string name) =>
        part?.Headers?.FirstOrDefault(h => string.Equals(h.Name, name, StringComparison.OrdinalIgnoreCase))?.Value;
}
