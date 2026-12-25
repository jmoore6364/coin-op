namespace CoinOp.Documents.Mail;

/// <summary>
/// Settings under "CoinOp:Gmail". The client id and secret come from user secrets or environment variables,
/// never from a committed file (see docs/gmail-setup.md). Without them the pickup is off.
/// </summary>
public sealed class MailOptions
{
    public const string Section = "CoinOp:Gmail";

    /// <summary>"Gmail" (the default), or "Sample": made-up messages with no sign-in, for previews and e2e tests.</summary>
    public string Provider { get; set; } = "Gmail";

    /// <summary>OAuth client id of the owner's own Google Cloud project.</summary>
    public string? ClientId { get; set; }

    public string? ClientSecret { get; set; }

    /// <summary>The Gmail label to pick receipts up from. Other mailboxes forward into it.</summary>
    public string Label { get; set; } = "Receipts";

    /// <summary>
    /// Where Google sends the browser back. Leave empty to use the address the app is opened at
    /// (…/api/documents/mailbox/callback), which suits a "Desktop app" client on localhost.
    /// </summary>
    public string? RedirectUri { get; set; }

    /// <summary>How often the pickup runs on its own, in minutes. 0 turns the timer off ("Pick up now" still works).</summary>
    public int PickupMinutes { get; set; } = 15;

    /// <summary>At most this many of the newest messages are looked at per run.</summary>
    public int MaxMessages { get; set; } = 50;
}
