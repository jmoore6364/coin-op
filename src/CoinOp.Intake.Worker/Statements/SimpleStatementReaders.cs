using CoinOp.Contracts.Ledger;

namespace CoinOp.Intake.Worker.Statements;

/// <summary>When no Claude API key is set up: PDF reading is not set up, and the statement says so. Nothing fails.</summary>
public sealed class NoKeyStatementReader : IStatementReader
{
    public const string Note = "PDF reading is not set up (no Claude API key). Import a CSV or OFX file instead, or set up the key and read it again.";

    public Task<StatementReading> ReadAsync(StatementFile file, CancellationToken ct) =>
        Task.FromResult(new StatementReading(StatementPdfRead.NotSetUp, [], Note));
}

/// <summary>
/// For previews and the Playwright tests (CoinOp:Statements:Reader = Sample): made-up rows, never a call to any
/// outside service. A file whose name contains "unreadable" reads as nothing, and one with "not-set-up" as if there
/// were no API key, to show those paths too.
/// </summary>
public sealed class SampleStatementReader(TimeProvider clock) : IStatementReader
{
    public Task<StatementReading> ReadAsync(StatementFile file, CancellationToken ct)
    {
        if (file.FileName.Contains("unreadable", StringComparison.OrdinalIgnoreCase))
            return Task.FromResult(StatementReading.Unreadable("The sample reader could not read this one."));
        if (file.FileName.Contains("not-set-up", StringComparison.OrdinalIgnoreCase))
            return new NoKeyStatementReader().ReadAsync(file, ct);

        // Last month, so the rows land in a month that is usually still open.
        var today = DateOnly.FromDateTime(clock.GetLocalNow().DateTime);
        var month = new DateOnly(today.Year, today.Month, 1).AddMonths(-1);
        string Day(int d) => month.AddDays(d - 1).ToString("yyyy-MM-dd");
        return Task.FromResult(new StatementReading(StatementPdfRead.Read,
        [
            new(Day(3), "Sample Grocery", -4215),
            new(Day(9), "Transfer to 99990000123456", -25000),
            new(Day(15), "Sample Payroll Deposit", 180000),
        ], "Sample rows: made up for previews."));
    }
}
