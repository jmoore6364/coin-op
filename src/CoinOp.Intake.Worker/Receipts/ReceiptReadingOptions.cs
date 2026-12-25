namespace CoinOp.Intake.Worker.Receipts;

/// <summary>
/// Settings under CoinOp:Receipts. The API key is never here: it comes from user secrets (Anthropic:ApiKey) or the
/// ANTHROPIC_API_KEY environment variable. See docs/receipt-reading.md.
/// </summary>
public sealed class ReceiptReadingOptions
{
    public const string Section = "CoinOp:Receipts";

    /// <summary>"Claude" (the default: Claude API when a key is set, else manual entry) or "Sample" (made-up figures).</summary>
    public string Reader { get; set; } = "Claude";

    public string Model { get; set; } = "claude-opus-5-5";

    /// <summary>Where the API is, for the read links. Resolved through service discovery.</summary>
    public string ApiBaseUrl { get; set; } = "https+http://api";

    /// <summary>The key, if any, from Anthropic:ApiKey (user secrets) or ANTHROPIC_API_KEY.</summary>
    public static string? ApiKey(IConfiguration configuration) =>
        configuration["Anthropic:ApiKey"] is { Length: > 0 } key ? key
        : configuration["ANTHROPIC_API_KEY"] is { Length: > 0 } env ? env
        : null;
}
