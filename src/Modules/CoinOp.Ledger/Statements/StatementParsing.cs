using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using CoinOp.Contracts.Documents;

namespace CoinOp.Ledger.Statements;

// Statement import (#11): pure parsing, masking and row hashing. No I/O here, so all of it is unit tested.
// Sign convention everywhere after parsing: negative cents = money out (a purchase, a charge, a fee),
// positive cents = money in (a deposit, a refund, a payment to a card).

[JsonConverter(typeof(JsonStringEnumConverter<StatementFormat>))]
public enum StatementFormat
{
    Csv,
    /// <summary>OFX or QFX (QFX is OFX with an extra header), SGML or XML.</summary>
    Ofx,
    /// <summary>A PDF statement read by the intake worker, rows approved by the owner (#21).</summary>
    Pdf,
}

[JsonConverter(typeof(JsonStringEnumConverter<CsvAmountStyle>))]
public enum CsvAmountStyle
{
    /// <summary>One amount column with a sign.</summary>
    SignedAmount,
    /// <summary>Separate debit (money out) and credit (money in) columns.</summary>
    DebitAndCredit,
}

/// <summary>
/// How to read one bank's or card's CSV export. Columns are header names (any case), or 1-based
/// column numbers for files without a header row.
/// </summary>
public sealed record CsvMapping(
    string DateColumn,
    string DateFormat,
    string DescriptionColumn,
    CsvAmountStyle AmountStyle,
    string? AmountColumn,
    string? DebitColumn,
    string? CreditColumn,
    // Card exports often show charges as positive amounts; this flips them to money out.
    bool ChargesArePositive,
    // Lines to skip before the header (or before the first row when there is no header).
    int SkipRows,
    bool HasHeader,
    // "," (default), ";", "|" or "tab".
    string? Delimiter);

/// <summary>A built-in column layout, named by its shape only.</summary>
public sealed record CsvPreset(string Id, string Name, CsvMapping Mapping);

public static class CsvPresets
{
    public static readonly IReadOnlyList<CsvPreset> All =
    [
        new("signed-amount", "Signed amount",
            new CsvMapping("Date", "M/d/yyyy", "Description", CsvAmountStyle.SignedAmount, "Amount", null, null, false, 0, true, ",")),
        new("signed-amount-charges-positive", "Signed amount, charges positive",
            new CsvMapping("Date", "M/d/yyyy", "Description", CsvAmountStyle.SignedAmount, "Amount", null, null, true, 0, true, ",")),
        new("debit-credit", "Debit and credit columns",
            new CsvMapping("Date", "M/d/yyyy", "Description", CsvAmountStyle.DebitAndCredit, null, "Debit", "Credit", false, 0, true, ",")),
    ];
}

/// <summary>One transaction as read from the file, before masking and hashing.</summary>
public sealed record ParsedRow(int Line, DateOnly PostedOn, string Description, long AmountCents, string? ExternalId);

/// <summary>A row that could not be read. Never carries the row's own text, which may hold a full number.</summary>
public sealed record RowProblem(int Line, string Message);

public sealed record StatementParse(StatementFormat Format, List<ParsedRow> Rows, List<RowProblem> Problems);

/// <summary>
/// A row ready to store: description masked, amount in cents, and a hash for skipping it next time (the same whatever
/// the file's format). <paramref name="IdHash"/> is a second key from the bank's own transaction id, when the file has one.
/// </summary>
public sealed record PreparedRow(DateOnly PostedOn, string Description, long AmountCents, string Hash, string? IdHash = null)
{
    public string Period => StatementRows.PeriodOf(PostedOn);
}

/// <summary>One importer per file format.</summary>
public interface IStatementImporter
{
    StatementFormat Format { get; }
    bool Recognizes(string? fileName, string content);
    StatementParse Parse(string content, CsvMapping? mapping);
}

public static class StatementImporters
{
    public static readonly IReadOnlyList<IStatementImporter> All = [new OfxStatementImporter(), new CsvStatementImporter()];

    public static IStatementImporter For(StatementFormat format) => All.Single(i => i.Format == format);

    /// <summary>OFX/QFX by extension or content; anything else is read as CSV.</summary>
    public static IStatementImporter Detect(string? fileName, string content) =>
        All.FirstOrDefault(i => i.Format != StatementFormat.Csv && i.Recognizes(fileName, content)) ?? For(StatementFormat.Csv);
}

public static partial class StatementRows
{
    public const int MaxDescription = 200;

    public static string PeriodOf(DateOnly day) => day.ToString("yyyy-MM", CultureInfo.InvariantCulture);

    /// <summary>
    /// The ledger's one masking rule (<see cref="AccountNumbers.MaskFolded"/>): digit runs longer than four, joined by
    /// spaces, dashes, dots or slashes, keep only their last four digits; dates stay as written.
    /// "CARD 4111 1111 1111 1234" -> "CARD ••••1234". Whitespace is collapsed and the text cut to <see cref="MaxDescription"/>.
    /// </summary>
    public static string Mask(string text)
    {
        var masked = Whitespace().Replace(AccountNumbers.MaskFolded(text) ?? "", " ").Trim();
        return masked.Length > MaxDescription ? masked[..MaxDescription] : masked;
    }

    /// <summary>
    /// Masks descriptions and hashes every row. The hash does not depend on the file's format: date + amount in cents +
    /// the masked description (any case, spacing folded), plus how many identical rows came before it in the same
    /// file. So two real identical charges on one day both import, yet re-importing the file, an overlapping one, or
    /// the same rows exported as CSV after OFX (or the other way round) skips them. When the file has the bank's own
    /// transaction id (OFX FITID), that id gives the row a second key, <see cref="PreparedRow.IdHash"/>, so a row the
    /// bank reworded on a later download is still known.
    /// </summary>
    public static List<PreparedRow> Prepare(Guid accountId, IEnumerable<ParsedRow> rows)
    {
        var seenRows = new Dictionary<string, int>(StringComparer.Ordinal);
        var seenIds = new Dictionary<string, int>(StringComparer.Ordinal);
        var prepared = new List<PreparedRow>();
        foreach (var row in rows)
        {
            var description = Mask(row.Description);
            if (description.Length == 0) description = "(no description)";

            // Unchanged from the first imports, so rows already stored keep matching.
            var key = $"row|{row.PostedOn:yyyy-MM-dd}|{row.AmountCents}|{description.ToUpperInvariant()}";
            var hash = Hash($"{accountId:N}|{key}|{Occurrence(seenRows, key)}");

            string? idHash = null;
            if (!string.IsNullOrWhiteSpace(row.ExternalId))
            {
                // The same key the first OFX imports used as their only hash.
                var idKey = $"id|{row.ExternalId.Trim()}";
                idHash = Hash($"{accountId:N}|{idKey}|{Occurrence(seenIds, idKey)}");
            }

            prepared.Add(new PreparedRow(row.PostedOn, description, row.AmountCents, hash, idHash));
        }
        return prepared;
    }

    /// <summary>True when the row is already among the stored rows' keys (<see cref="AccountPeriod.Hashes"/>).</summary>
    public static bool IsKnown(this PreparedRow row, IReadOnlySet<string> known) =>
        known.Contains(row.Hash) || (row.IdHash is { } id && known.Contains(id));

    private static int Occurrence(Dictionary<string, int> seen, string key)
    {
        var occurrence = seen.TryGetValue(key, out var n) ? n + 1 : 0;
        seen[key] = occurrence;
        return occurrence;
    }

    private static string Hash(string value) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..32];

    /// <summary>
    /// Parses an amount into cents without floating point: "1,234.56", "$12.00", "-4.10", "(4.10)", "4.10-".
    /// Null if it is not an amount or has fractions of a cent.
    /// </summary>
    public static long? ParseCents(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var t = text.Trim().Replace("$", "").Replace(",", "").Replace(" ", "");
        var negative = false;
        if (t.StartsWith('(') && t.EndsWith(')')) { negative = true; t = t[1..^1]; }
        if (t.EndsWith('-')) { negative = !negative; t = t[..^1]; }
        if (!decimal.TryParse(t, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var value))
            return null;
        var cents = value * 100m;
        if (cents != decimal.Truncate(cents) || Math.Abs(cents) > long.MaxValue / 2) return null;
        return negative ? -(long)cents : (long)cents;
    }

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();
}

/// <summary>CSV export of any bank or card, read through a <see cref="CsvMapping"/>.</summary>
public sealed class CsvStatementImporter : IStatementImporter
{
    public StatementFormat Format => StatementFormat.Csv;

    public bool Recognizes(string? fileName, string content) =>
        fileName?.EndsWith(".csv", StringComparison.OrdinalIgnoreCase) == true;

    public static Dictionary<string, string[]> Validate(CsvMapping? m)
    {
        var errors = new Dictionary<string, string[]>();
        if (m is null)
        {
            errors["csv"] = ["Choose how to read the CSV columns."];
            return errors;
        }
        if (string.IsNullOrWhiteSpace(m.DateColumn)) errors["csv.dateColumn"] = ["Name the date column."];
        if (string.IsNullOrWhiteSpace(m.DescriptionColumn)) errors["csv.descriptionColumn"] = ["Name the description column."];
        if (string.IsNullOrWhiteSpace(m.DateFormat) || !IsDateFormat(m.DateFormat)) errors["csv.dateFormat"] = ["Enter a date format such as M/d/yyyy or yyyy-MM-dd."];
        if (!Enum.IsDefined(m.AmountStyle)) errors["csv.amountStyle"] = ["Pick a signed amount or debit and credit columns."];
        else if (m.AmountStyle == CsvAmountStyle.SignedAmount && string.IsNullOrWhiteSpace(m.AmountColumn))
            errors["csv.amountColumn"] = ["Name the amount column."];
        else if (m.AmountStyle == CsvAmountStyle.DebitAndCredit && (string.IsNullOrWhiteSpace(m.DebitColumn) || string.IsNullOrWhiteSpace(m.CreditColumn)))
            errors["csv.debitColumn"] = ["Name both the debit and the credit column."];
        if (m.SkipRows is < 0 or > 50) errors["csv.skipRows"] = ["Skip between 0 and 50 lines."];
        if (DelimiterOf(m.Delimiter) is null) errors["csv.delimiter"] = ["Use a comma, semicolon, pipe or tab."];
        return errors;
    }

    private static bool IsDateFormat(string format)
    {
        try
        {
            var sample = new DateOnly(2026, 12, 31);
            var text = sample.ToString(format.Trim(), CultureInfo.InvariantCulture);
            return DateOnly.TryParseExact(text, format.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.None, out var back) && back == sample;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    public static char? DelimiterOf(string? d) => d switch
    {
        null or "" or "," => ',',
        ";" => ';',
        "|" => '|',
        "\t" or "tab" or "TAB" or "Tab" => '\t',
        _ => null,
    };

    public StatementParse Parse(string content, CsvMapping? mapping)
    {
        var rows = new List<ParsedRow>();
        var problems = new List<RowProblem>();
        if (mapping is null || Validate(mapping).Count > 0)
        {
            problems.Add(new RowProblem(0, "The column mapping is incomplete."));
            return new StatementParse(Format, rows, problems);
        }

        var records = ReadRecords(content, DelimiterOf(mapping.Delimiter)!.Value).Skip(mapping.SkipRows).ToList();
        string[]? header = null;
        if (mapping.HasHeader)
        {
            var first = records.FindIndex(r => !IsBlank(r.Fields));
            if (first < 0)
            {
                problems.Add(new RowProblem(0, "The file has no header row."));
                return new StatementParse(Format, rows, problems);
            }
            header = [.. records[first].Fields.Select(f => f.Trim())];
            records = records[(first + 1)..];
        }

        int? Column(string? name, string label)
        {
            if (string.IsNullOrWhiteSpace(name)) return null;
            var n = name.Trim();
            if (header is not null)
            {
                var i = Array.FindIndex(header, h => string.Equals(h, n, StringComparison.OrdinalIgnoreCase));
                if (i >= 0) return i;
            }
            if (int.TryParse(n, NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number >= 1) return number - 1;
            problems.Add(new RowProblem(0, $"The {label} column \"{n}\" is not in the header row."));
            return null;
        }

        var date = Column(mapping.DateColumn, "date");
        var description = Column(mapping.DescriptionColumn, "description");
        int? amount = null, debit = null, credit = null;
        if (mapping.AmountStyle == CsvAmountStyle.SignedAmount) amount = Column(mapping.AmountColumn, "amount");
        else
        {
            debit = Column(mapping.DebitColumn, "debit");
            credit = Column(mapping.CreditColumn, "credit");
        }
        if (problems.Count > 0) return new StatementParse(Format, rows, problems);

        var format = mapping.DateFormat.Trim();
        foreach (var (line, fields) in records)
        {
            if (IsBlank(fields)) continue;
            string Cell(int? i) => i is { } x && x < fields.Length ? fields[x].Trim() : "";

            if (!DateOnly.TryParseExact(Cell(date), format, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out var postedOn))
            {
                problems.Add(new RowProblem(line, $"Line {line}: the date does not match {format}."));
                continue;
            }

            long cents;
            if (mapping.AmountStyle == CsvAmountStyle.SignedAmount)
            {
                if (StatementRows.ParseCents(Cell(amount)) is not { } signed)
                {
                    problems.Add(new RowProblem(line, $"Line {line}: the amount is not a number."));
                    continue;
                }
                cents = mapping.ChargesArePositive ? -signed : signed;
            }
            else
            {
                var d = StatementRows.ParseCents(Cell(debit));
                var c = StatementRows.ParseCents(Cell(credit));
                var debitBad = Cell(debit).Length > 0 && d is null;
                var creditBad = Cell(credit).Length > 0 && c is null;
                if (debitBad || creditBad || (d is null && c is null))
                {
                    problems.Add(new RowProblem(line, $"Line {line}: the debit or credit amount is missing or not a number."));
                    continue;
                }
                cents = Math.Abs(c ?? 0) - Math.Abs(d ?? 0);
            }

            rows.Add(new ParsedRow(line, postedOn, Cell(description), cents, null));
        }

        return new StatementParse(Format, rows, problems);
    }

    private static bool IsBlank(string[] fields) => fields.All(string.IsNullOrWhiteSpace);

    /// <summary>RFC 4180 records with the line each starts on: quoted fields, doubled quotes and line breaks inside quotes.</summary>
    internal static IEnumerable<(int Line, string[] Fields)> ReadRecords(string content, char delimiter)
    {
        var text = content.TrimStart('\uFEFF');
        var fields = new List<string>();
        var field = new StringBuilder();
        var inQuotes = false;
        var line = 1;
        var startLine = 1;

        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (inQuotes)
            {
                if (ch == '"')
                {
                    if (i + 1 < text.Length && text[i + 1] == '"') { field.Append('"'); i++; }
                    else inQuotes = false;
                }
                else
                {
                    if (ch == '\n') line++;
                    field.Append(ch);
                }
                continue;
            }

            if (ch == '"') inQuotes = true;
            else if (ch == delimiter) { fields.Add(field.ToString()); field.Clear(); }
            else if (ch is '\r' or '\n')
            {
                if (ch == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i++;
                fields.Add(field.ToString());
                field.Clear();
                yield return (startLine, fields.ToArray());
                fields.Clear();
                line++;
                startLine = line;
            }
            else field.Append(ch);
        }

        if (field.Length > 0 || fields.Count > 0)
        {
            fields.Add(field.ToString());
            yield return (startLine, fields.ToArray());
        }
    }
}

/// <summary>
/// OFX and QFX statements, SGML (1.x, leaf tags not closed) or XML (2.x). Reads only the transactions
/// (STMTTRN); the account number in the file (ACCTID) is never read.
/// </summary>
public sealed partial class OfxStatementImporter : IStatementImporter
{
    public StatementFormat Format => StatementFormat.Ofx;

    public bool Recognizes(string? fileName, string content) =>
        fileName?.EndsWith(".ofx", StringComparison.OrdinalIgnoreCase) == true
        || fileName?.EndsWith(".qfx", StringComparison.OrdinalIgnoreCase) == true
        || content.Contains("OFXHEADER", StringComparison.OrdinalIgnoreCase)
        || content.Contains("<OFX>", StringComparison.OrdinalIgnoreCase);

    public StatementParse Parse(string content, CsvMapping? mapping)
    {
        var rows = new List<ParsedRow>();
        var problems = new List<RowProblem>();
        var number = 0;

        foreach (Match block in Transaction().Matches(content))
        {
            number++;
            var tags = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (Match leaf in Leaf().Matches(block.Groups[1].Value))
                tags.TryAdd(leaf.Groups["tag"].Value, WebUtility.HtmlDecode(leaf.Groups["value"].Value.Trim()));

            var posted = tags.GetValueOrDefault("DTPOSTED") ?? "";
            if (posted.Length < 8 || !DateOnly.TryParseExact(posted[..8], "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var postedOn))
            {
                problems.Add(new RowProblem(number, $"Transaction {number}: the posted date is missing or unreadable."));
                continue;
            }
            // OFX amounts are already signed from the account holder's side: negative = money out.
            if (StatementRows.ParseCents(tags.GetValueOrDefault("TRNAMT")) is not { } cents)
            {
                problems.Add(new RowProblem(number, $"Transaction {number}: the amount is missing or not a number."));
                continue;
            }

            var name = tags.GetValueOrDefault("NAME") ?? "";
            var memo = tags.GetValueOrDefault("MEMO") ?? "";
            var description = name.Length == 0 ? memo
                : memo.Length == 0 || memo.Equals(name, StringComparison.OrdinalIgnoreCase) ? name
                : $"{name} - {memo}";

            rows.Add(new ParsedRow(number, postedOn, description, cents, tags.GetValueOrDefault("FITID")));
        }

        if (number == 0) problems.Add(new RowProblem(0, "No transactions (STMTTRN) were found in the file."));
        return new StatementParse(Format, rows, problems);
    }

    [GeneratedRegex(@"<STMTTRN>(.*?)</STMTTRN>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex Transaction();

    [GeneratedRegex(@"<(?<tag>[A-Za-z0-9.]+)>(?<value>[^<\r\n]*)")]
    private static partial Regex Leaf();
}
