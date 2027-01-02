namespace CoinOp.Intake.Worker.Documents;

/// <summary>
/// Settings under CoinOp:DocumentIntake (#48). The API key is never here: it is the same one receipts use, from user secrets
/// (Anthropic:ApiKey) or the ANTHROPIC_API_KEY environment variable. See docs/document-intake.md.
/// </summary>
public sealed class DocumentReadingOptions
{
    public const string Section = "CoinOp:DocumentIntake";

    /// <summary>"Claude" (the default: Claude API when a key is set, else nothing is read) or "Sample" (made-up fields).</summary>
    public string Reader { get; set; } = "Claude";

    /// <summary>The model for classifying and reading documents. Empty: the receipt model (CoinOp:Receipts:Model).</summary>
    public string Model { get; set; } = "";
}
