namespace CoinOp.Intake.Worker.Receipts;

/// <summary>When no Claude API key is set up: every receipt is left for the owner to type in. Nothing fails.</summary>
public sealed class NoKeyReceiptReader : IReceiptReader
{
    public const string Note = "Automatic reading is not set up (no Claude API key). Enter the figures by hand.";

    public Task<ReceiptReading> ReadAsync(ReceiptFile file, CancellationToken ct) => Task.FromResult(ReceiptReading.Manual(Note));
}

/// <summary>
/// For previews and the Playwright tests (CoinOp:Receipts:Reader = Sample): made-up figures, never a call to any
/// outside service. A file whose name contains "unreadable" is left for manual entry, to show that path too.
/// </summary>
public sealed class SampleReceiptReader(TimeProvider clock) : IReceiptReader
{
    public Task<ReceiptReading> ReadAsync(ReceiptFile file, CancellationToken ct)
    {
        if (file.FileName.Contains("unreadable", StringComparison.OrdinalIgnoreCase))
            return Task.FromResult(ReceiptReading.Manual("The sample reader could not read this one."));

        var today = DateOnly.FromDateTime(clock.GetLocalNow().DateTime);
        return Task.FromResult(new ReceiptReading(
            "Sample Coffee Co", today.ToString("yyyy-MM-dd"), 1250, "USD", 0.9, "Card ending 4242 4242 4242 4242"));
    }
}
