using System.Collections.Concurrent;
using CoinOp.Documents.Mail;

namespace CoinOp.Api.IntegrationTests;

/// <summary>Stands in for Gmail: no sign-in, no network. Tests put made-up messages in it.</summary>
public sealed class FakeMailProvider : IMailProvider
{
    public const string GoodCode = "fake-code";
    public const string RefreshToken = "fake-refresh-token";
    public const string Account = "owner@example.com";

    public bool Configured { get; set; } = true;
    /// <summary>When set, reading the mailbox fails with this message, as when access was taken back.</summary>
    public string? Failure { get; set; }
    public ConcurrentDictionary<string, MailMessage> Messages { get; } = new();
    /// <summary>What the pickup asked for: label, and the refresh token it opened the mailbox with.</summary>
    public ConcurrentQueue<string> Labels { get; } = new();
    public ConcurrentQueue<string> OpenedWith { get; } = new();
    public ConcurrentQueue<(string Code, string RedirectUri, string Verifier)> Exchanges { get; } = new();

    public string Name => "Gmail";
    public bool IsConfigured => Configured;

    public Uri AuthorizationUrl(string state, string redirectUri, string codeChallenge) =>
        new($"https://accounts.example.com/auth?redirect_uri={Uri.EscapeDataString(redirectUri)}&code_challenge={codeChallenge}&state={Uri.EscapeDataString(state)}");

    public Task<MailAuthorization> ExchangeCodeAsync(string code, string redirectUri, string codeVerifier, CancellationToken ct)
    {
        Exchanges.Enqueue((code, redirectUri, codeVerifier));
        return code == GoodCode
            ? Task.FromResult(new MailAuthorization(RefreshToken, Account))
            : throw new MailboxException("That code is not valid.");
    }

    public IMailbox Open(string refreshToken)
    {
        OpenedWith.Enqueue(refreshToken);
        return new Mailbox(this);
    }

    public void Reset()
    {
        Configured = true;
        Failure = null;
        Messages.Clear();
        Labels.Clear();
        OpenedWith.Clear();
        Exchanges.Clear();
    }

    private sealed class Mailbox(FakeMailProvider owner) : IMailbox
    {
        public Task<IReadOnlyList<string>> ListMessageIdsAsync(string label, int max, CancellationToken ct)
        {
            owner.Labels.Enqueue(label);
            if (owner.Failure is { } failure) throw new MailboxException(failure);
            // Newest first, like Gmail.
            return Task.FromResult<IReadOnlyList<string>>(owner.Messages.Values
                .OrderByDescending(m => m.ReceivedAt).Take(max).Select(m => m.Id).ToList());
        }

        public Task<MailMessage> GetMessageAsync(string id, CancellationToken ct) => Task.FromResult(owner.Messages[id]);
    }
}
