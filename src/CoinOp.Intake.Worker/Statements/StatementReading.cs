using System.Net;
using CoinOp.Contracts.Ledger;
using CoinOp.Intake.Worker.Receipts;

namespace CoinOp.Intake.Worker.Statements;

/// <summary>A PDF statement the worker fetched through its read link.</summary>
public sealed record StatementFile(string FileName, string AccountKind, byte[] Content);

/// <summary>One row as the reader gave it, before it is checked: the date is text (YYYY-MM-DD), nothing is masked yet.</summary>
public sealed record StatementReadingRow(string? Date, string? Description, long? AmountCents);

/// <summary>What a reader made of one PDF statement, before it is checked. <see cref="StatementReadings.ToMessage"/> checks and masks it.</summary>
public sealed record StatementReading(string Outcome, List<StatementReadingRow> Rows, string? Note)
{
    public static StatementReading Unreadable(string note) => new(StatementPdfRead.Unreadable, [], note);
}

/// <summary>Reads the rows of a PDF statement. The real one uses the Claude API; tests use a fake.</summary>
public interface IStatementReader
{
    Task<StatementReading> ReadAsync(StatementFile file, CancellationToken ct);
}

/// <summary>Fetches a statement PDF through the short-lived read link in <see cref="StatementPdfReceived"/>.</summary>
public interface IStatementFileSource
{
    /// <summary>The file, or null when the link no longer works (it ran out, or the statement is gone).</summary>
    Task<StatementFile?> FetchAsync(StatementPdfReceived statement, CancellationToken ct);
}

/// <summary>Over HTTP from the API, found through service discovery (the same client as receipts).</summary>
public sealed class HttpStatementFileSource(IHttpClientFactory clients) : IStatementFileSource
{
    public async Task<StatementFile?> FetchAsync(StatementPdfReceived statement, CancellationToken ct)
    {
        var http = clients.CreateClient(HttpReceiptFileSource.ClientName);
        using var response = await http.GetAsync(statement.ReadLink, ct);
        if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.NotFound or HttpStatusCode.Gone) return null;
        response.EnsureSuccessStatusCode();
        return new StatementFile(statement.FileName, statement.AccountKind, await response.Content.ReadAsByteArrayAsync(ct));
    }
}

/// <summary>The pure rules between a reader and the message sent back: check every row, mask every text.</summary>
public static class StatementReadings
{
    public const int MaxDescriptionLength = 200;
    public const int MaxNoteLength = 300;
    public const int MaxRows = 2000;
    public const long MaxAmountCents = 100_000_000_00;

    public static StatementPdfRead ToMessage(StatementPdfReceived statement, StatementReading reading, DateTimeOffset readAt)
    {
        var note = ReceiptReadings.Clean(reading.Note, MaxNoteLength);
        if (reading.Outcome == StatementPdfRead.NotSetUp)
            return Message(statement, StatementPdfRead.NotSetUp, [], note, 0, readAt);

        var rows = new List<StatementPdfRow>();
        var dropped = 0;
        foreach (var r in reading.Rows ?? [])
        {
            var date = ReceiptReadings.ParseDate(r.Date, readAt);
            if (rows.Count >= MaxRows || date is null || r.AmountCents is not { } cents || cents == 0 || Math.Abs(cents) > MaxAmountCents)
            {
                dropped++;
                continue;
            }
            rows.Add(new StatementPdfRow(date.Value, ReceiptReadings.Clean(r.Description, MaxDescriptionLength) ?? "(no description)", cents));
        }

        var outcome = rows.Count > 0 ? StatementPdfRead.Read : StatementPdfRead.Unreadable;
        return Message(statement, outcome, rows, note ?? (rows.Count > 0 ? null : "No rows could be read from this PDF."), dropped, readAt);
    }

    private static StatementPdfRead Message(StatementPdfReceived s, string outcome, List<StatementPdfRow> rows, string? note, int dropped, DateTimeOffset readAt) =>
        new(s.StatementId, s.TenantId, s.EntityId, s.AccountId, outcome, rows, note, dropped, readAt);
}
