using CoinOp.Contracts.Ledger;
using CoinOp.Intake.Worker.Statements;

namespace CoinOp.Intake.Worker;

/// <summary>
/// Reads a PDF statement that arrived in the API (#21): fetch the file through its short-lived link, read the rows,
/// mask every text, and send <see cref="StatementPdfRead"/> back for the owner to review. Logs ids and counts only,
/// never what a statement says.
/// </summary>
public sealed class StatementPdfReceivedHandler(
    IStatementFileSource files, IStatementReader reader, TimeProvider clock, ILogger<StatementPdfReceivedHandler> logger)
{
    public async Task<StatementPdfRead> Handle(StatementPdfReceived statement, CancellationToken ct)
    {
        logger.LogInformation("Reading PDF statement {StatementId}", statement.StatementId);

        StatementReading reading;
        try
        {
            var file = await files.FetchAsync(statement, ct);
            reading = file is null
                ? StatementReading.Unreadable("The file link ran out before the statement was read. Use Read again.")
                : await reader.ReadAsync(file, ct);
        }
        catch (HttpRequestException e)
        {
            logger.LogWarning("Could not fetch PDF statement {StatementId}: {Status}", statement.StatementId, e.StatusCode);
            // The API busy or not reached: Wolverine tries again with a cooldown, then gives up (#52).
            if (IntakeFailures.FetchFailure(e) is { } retry) throw retry;
            reading = StatementReading.Unreadable("The statement file could not be fetched. Use Read again.");
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            // A timeout (fetching the file or reading it), not the worker shutting down: that cancellation still goes up.
            logger.LogWarning("Reading PDF statement {StatementId} timed out", statement.StatementId);
            throw IntakeFailures.Timeout();
        }

        var read = StatementReadings.ToMessage(statement, reading, clock.GetUtcNow());
        logger.LogInformation("PDF statement {StatementId} read: {Outcome}, {Rows} rows, {Dropped} left out",
            statement.StatementId, read.Outcome, read.Rows.Count, read.Dropped);
        return read;
    }
}
