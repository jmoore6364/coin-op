namespace CoinOp.Intake.Worker.Statements;

/// <summary>
/// Settings under CoinOp:Statements. The API key is never here: it is the same one receipts use, from user secrets
/// (Anthropic:ApiKey) or the ANTHROPIC_API_KEY environment variable. See docs/statement-pdf-reading.md.
/// </summary>
public sealed class StatementReadingOptions
{
    public const string Section = "CoinOp:Statements";

    /// <summary>"Claude" (the default: Claude API when a key is set, else "not set up") or "Sample" (made-up rows).</summary>
    public string Reader { get; set; } = "Claude";

    public string Model { get; set; } = "claude-opus-5-5";
}
