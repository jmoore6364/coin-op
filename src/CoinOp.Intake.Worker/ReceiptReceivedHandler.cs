using CoinOp.Contracts.Documents;
using CoinOp.Intake.Worker.Receipts;

namespace CoinOp.Intake.Worker;

/// <summary>
/// Reads a receipt that arrived in the API (#19): fetch the file through its short-lived link, read merchant, date
/// and total, mask every text, and send <see cref="ReceiptRead"/> back for the owner to review. Logs ids only,
/// never what a receipt says.
/// </summary>
public sealed class ReceiptReceivedHandler(
    IReceiptFileSource files, IReceiptReader reader, TimeProvider clock, ILogger<ReceiptReceivedHandler> logger)
{
    public async Task<ReceiptRead> Handle(ReceiptReceived receipt, CancellationToken ct)
    {
        logger.LogInformation("Reading receipt {ReceiptId}", receipt.ReceiptId);

        ReceiptReading reading;
        try
        {
            var file = await files.FetchAsync(receipt, ct);
            reading = file is null
                ? ReceiptReading.Manual("The file link ran out before the receipt was read. Use Read again.")
                : await reader.ReadAsync(file, ct);
        }
        catch (HttpRequestException e)
        {
            logger.LogWarning("Could not fetch receipt {ReceiptId}: {Status}", receipt.ReceiptId, e.StatusCode);
            // The API busy or not reached: Wolverine tries again with a cooldown, then gives up (#52).
            if (IntakeFailures.FetchFailure(e) is { } retry) throw retry;
            reading = ReceiptReading.Manual("The receipt file could not be fetched. Use Read again.");
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            // A timeout (fetching the file or reading it), not the worker shutting down: that cancellation still goes up.
            logger.LogWarning("Reading receipt {ReceiptId} timed out", receipt.ReceiptId);
            throw IntakeFailures.Timeout();
        }

        var read = ReceiptReadings.ToMessage(receipt, reading, clock.GetUtcNow());
        logger.LogInformation("Receipt {ReceiptId} read: {Outcome}", receipt.ReceiptId, read.Outcome);
        return read;
    }
}
