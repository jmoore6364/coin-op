using CoinOp.Contracts.Documents;
using CoinOp.Contracts.Ledger;

namespace CoinOp.Ledger.Statements;

// PDF-only statements (#21): the pure rules. A PDF upload is checked by its first bytes, the rows the intake worker
// sends back are checked and masked again, and the rows the owner approves are checked before they become
// statement rows (and are deduped like any other import). No I/O here, so all of it is unit tested.

/// <summary>A row read from a PDF statement, as kept for review. Negative cents = money out. Masked.</summary>
public sealed record PdfStatementRow(DateOnly PostedOn, string Description, long AmountCents);

/// <summary>A row as the owner approved it, perhaps corrected. Negative cents = money out.</summary>
public sealed record ReviewedRow(DateOnly? PostedOn, string? Description, long? AmountCents);

public sealed record ApprovePdfStatementRequest(List<ReviewedRow> Rows);

public static class PdfStatements
{
    /// <summary>Statements are a few pages; this leaves room for scanned ones.</summary>
    public const long MaxBytes = 10 * 1024 * 1024;

    /// <summary>More rows than this is not one account's statement.</summary>
    public const int MaxRows = 2000;

    /// <summary>The largest amount one row may move: a hundred million dollars, in cents.</summary>
    public const long MaxAmountCents = 100_000_000_00;

    public const int MaxNoteLength = 300;

    /// <summary>True when the bytes start like a PDF. The browser's content type and the file name are never trusted.</summary>
    public static bool IsPdf(ReadOnlySpan<byte> header) => header.StartsWith("%PDF-"u8);

    /// <summary>
    /// The name to keep: no folders, no control characters, masked (a statement's file name often carries the
    /// account number), at most 120 characters, never empty.
    /// </summary>
    public static string CleanName(string? fileName)
    {
        var name = Path.GetFileName((fileName ?? "").Replace('\\', '/'));
        name = new string(name.Where(c => !char.IsControl(c)).ToArray()).Trim();
        name = StatementRows.Mask(name);
        if (name.Length > 120) name = name[..120].TrimEnd();
        return name.Length == 0 ? "statement.pdf" : name;
    }

    /// <summary>A date a statement row can have: not before 2000, not more than a day ahead.</summary>
    public static bool PlausibleDate(DateOnly date, DateOnly today) => date.Year >= 2000 && date <= today.AddDays(1);

    /// <summary>
    /// The worker's rows, checked again and masked again before they are kept: nothing longer than four digits is
    /// ever stored. Returns the rows kept and how many were left out.
    /// </summary>
    public static (List<PdfStatementRow> Rows, int Dropped) FromRead(IEnumerable<StatementPdfRow> read, DateOnly today)
    {
        var rows = new List<PdfStatementRow>();
        var dropped = 0;
        foreach (var r in read)
        {
            var description = StatementRows.Mask(r.Description ?? "");
            if (rows.Count >= MaxRows || !PlausibleDate(r.PostedOn, today) || Math.Abs(r.AmountCents) > MaxAmountCents)
            {
                dropped++;
                continue;
            }
            rows.Add(new PdfStatementRow(r.PostedOn, description.Length == 0 ? "(no description)" : description, r.AmountCents));
        }
        return (rows, dropped);
    }

    /// <summary>The worker's note, masked and cut short.</summary>
    public static string? CleanNote(string? note)
    {
        if (string.IsNullOrWhiteSpace(note)) return null;
        var masked = AccountNumbers.MaskFolded(string.Join(' ', note.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)))!;
        return masked.Length <= MaxNoteLength ? masked : masked[..MaxNoteLength].TrimEnd();
    }

    /// <summary>The problems with the approved rows, keyed rows[i] (or rows); none when they can be imported.</summary>
    public static Dictionary<string, string[]> Check(ApprovePdfStatementRequest request, DateOnly today)
    {
        var errors = new Dictionary<string, string[]>();
        var rows = request.Rows ?? [];
        if (rows.Count == 0)
        {
            errors["rows"] = ["Pick at least one row to import."];
            return errors;
        }
        if (rows.Count > MaxRows)
        {
            errors["rows"] = [$"A statement has at most {MaxRows} rows."];
            return errors;
        }

        for (var i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            var problems = new List<string>();
            if (row.PostedOn is not { } date) problems.Add("Enter the date.");
            else if (!PlausibleDate(date, today)) problems.Add(date.Year < 2000 ? "The date is too far back." : "The date is in the future.");
            if (string.IsNullOrWhiteSpace(row.Description)) problems.Add("Enter the description.");
            else if (row.Description.Trim().Length > StatementRows.MaxDescription) problems.Add($"Keep the description to {StatementRows.MaxDescription} characters.");
            if (row.AmountCents is not { } cents) problems.Add("Enter the amount.");
            else if (cents == 0) problems.Add("The amount cannot be zero.");
            else if (Math.Abs(cents) > MaxAmountCents) problems.Add("The amount is too large.");
            if (problems.Count > 0) errors[$"rows[{i}]"] = [$"Row {i + 1}: {string.Join(" ", problems)}"];
        }
        return errors;
    }

    /// <summary>Approved rows as statement rows, in order: masked and hashed by <see cref="StatementRows.Prepare"/>, so they dedupe like any import.</summary>
    public static List<PreparedRow> Prepare(Guid accountId, IEnumerable<ReviewedRow> rows) =>
        StatementRows.Prepare(accountId, rows.Select((r, i) => new ParsedRow(i + 1, r.PostedOn!.Value, r.Description!.Trim(), r.AmountCents!.Value, null)));

    /// <summary>The kept rows, hashed the same way, to tell which are already in the ledger.</summary>
    public static List<PreparedRow> Prepare(Guid accountId, IEnumerable<PdfStatementRow> rows) =>
        Prepare(accountId, rows.Select(r => new ReviewedRow(r.PostedOn, r.Description, r.AmountCents)));
}
