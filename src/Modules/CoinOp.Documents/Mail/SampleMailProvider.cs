using System.Text;

namespace CoinOp.Documents.Mail;

/// <summary>
/// Made-up mail for previews and the end-to-end tests ("CoinOp:Gmail:Provider" = "Sample"): connecting goes
/// straight back to the app with no sign-in anywhere, and the mailbox holds two made-up receipts. Never real mail.
/// </summary>
public sealed class SampleMailProvider : IMailProvider
{
    public const string Code = "sample-code";
    public const string Account = "receipts@example.com";

    public string Name => "Sample";
    public bool IsConfigured => true;

    public Uri AuthorizationUrl(string state, string redirectUri, string codeChallenge) =>
        new($"{redirectUri}?code={Code}&state={Uri.EscapeDataString(state)}");

    public Task<MailAuthorization> ExchangeCodeAsync(string code, string redirectUri, string codeVerifier, CancellationToken ct) =>
        code == Code
            ? Task.FromResult(new MailAuthorization("sample-refresh-token", Account))
            : throw new MailboxException("That sign-in code is not valid.");

    public IMailbox Open(string refreshToken) => new SampleMailbox();

    private sealed class SampleMailbox : IMailbox
    {
        private static readonly byte[] Pdf = Encoding.ASCII.GetBytes(
            "%PDF-1.4\n1 0 obj<</Type/Catalog/Pages 2 0 R>>endobj\n2 0 obj<</Type/Pages/Kids[]/Count 0>>endobj\ntrailer<</Root 1 0 R>>\n%%EOF\n");

        private static readonly MailMessage[] Messages =
        [
            new("sample-1", "Your Sample Store order", new DateTimeOffset(2026, 12, 1, 15, 0, 0, TimeSpan.Zero),
                "<p>Thanks for your order.</p>", "Thanks for your order.",
                [new MailAttachment("Sample Store invoice.pdf", "application/pdf", Pdf, Inline: false)]),
            new("sample-2", "Sample Cafe receipt", new DateTimeOffset(2026, 12, 2, 9, 30, 0, TimeSpan.Zero),
                "<h1>Sample Cafe</h1><p>Coffee $4.50</p><p>Card ending 1234</p>", "Sample Cafe\nCoffee $4.50", []),
        ];

        public Task<IReadOnlyList<string>> ListMessageIdsAsync(string label, int max, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<string>>(Messages.Reverse().Take(max).Select(m => m.Id).ToList());

        public Task<MailMessage> GetMessageAsync(string id, CancellationToken ct) =>
            Task.FromResult(Messages.Single(m => m.Id == id));
    }
}
