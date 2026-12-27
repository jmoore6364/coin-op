using System.Globalization;
using System.Text;
using CoinOp.Contracts.Documents;
using CoinOp.Ledger.Transactions;
using CoinOp.Ledger.Transfers;

namespace CoinOp.Ledger.Export;

/// <summary>
/// One row of the export, before it is written out. A split transaction gives one row per split line.
/// Amounts are in cents: positive is money in for the entity being exported.
/// </summary>
/// <param name="ReceiptMatched">Null where a receipt does not apply (a transfer has no charge to match).</param>
/// <param name="TransferType">Empty unless the row is a transfer, or a charge a business owes back.</param>
public sealed record ExportRow(
    DateOnly Date,
    string Account,
    string Description,
    string Category,
    long AmountCents,
    bool? ReceiptMatched,
    string TransferType);

/// <summary>A column of the CSV: its header and how a row fills it.</summary>
public sealed record ExportColumn(string Header, Func<ExportRow, string> Value);

/// <summary>
/// The ledger export for an accountant: one entity, one period, plain CSV. It reads the ledger projections
/// (the transaction list and the transfers) and never mixes entities: only rows under the exported entity are
/// written, and a transfer contributes only that entity's side.
/// </summary>
public static class LedgerExport
{
    /// <summary>
    /// The columns, in order. The accountant's own format is not known yet: change the export here, in one place.
    /// </summary>
    public static readonly IReadOnlyList<ExportColumn> Columns =
    [
        new("Date", r => r.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)),
        new("Account", r => Text(r.Account)),
        new("Description", r => Text(r.Description)),
        new("Category", r => Text(r.Category)),
        new("Amount", r => Dollars(r.AmountCents)),
        new("Receipt matched", r => r.ReceiptMatched switch { true => "yes", false => "no", null => "" }),
        new("Transfer type", r => Text(r.TransferType)),
    ];

    /// <summary>The longest period one export covers.</summary>
    public const int MaxDays = 731;

    /// <summary>
    /// The rows for <paramref name="entityId"/> between <paramref name="from"/> and <paramref name="to"/> (both
    /// days included), sorted by date. Transactions and transfers under any other entity are left out, whatever
    /// is passed in.
    /// </summary>
    public static List<ExportRow> Rows(
        Guid entityId,
        DateOnly from,
        DateOnly to,
        IEnumerable<LedgerTransaction> transactions,
        IReadOnlyDictionary<Guid, Account> accounts,
        IEnumerable<Transfer> transfers)
    {
        var transferList = transfers.Where(t => t.BusinessEntityId == entityId || t.PersonalEntityId == entityId).ToList();
        // A business charge on a personal card: the charge stays on Personal and the business owes it back.
        var reimbursed = transferList.Where(t => t.SourceTransactionId is not null).Select(t => t.SourceTransactionId!.Value).ToHashSet();

        var rows = new List<ExportRow>();
        foreach (var t in transactions.Where(t => t.EntityId == entityId && t.PostedOn >= from && t.PostedOn <= to))
        {
            var account = AccountLabel(accounts.GetValueOrDefault(t.AccountId));
            var description = Masked(t.Description);
            var transferType = reimbursed.Contains(t.Id) ? TransferRules.Category(TransferKind.Reimbursement) : "";
            foreach (var line in CategoryTotals.Effective(t.AmountCents, t.Lines))
                rows.Add(new ExportRow(t.PostedOn, account, description, line.Category, line.AmountCents, t.ReceiptId is not null, transferType));
        }

        foreach (var t in transferList.Where(t => t.On >= from && t.On <= to))
        {
            var (business, personal) = TransferRules.Sides(t.Kind, t.AmountCents);
            var kind = TransferRules.Category(t.Kind);
            rows.Add(new ExportRow(t.On, "", TransferDescription(t, kind), kind,
                t.BusinessEntityId == entityId ? business : personal, null, kind));
        }

        return rows
            .OrderBy(r => r.Date)
            .ThenBy(r => r.Account, StringComparer.OrdinalIgnoreCase)
            .ThenBy(r => r.Description, StringComparer.OrdinalIgnoreCase)
            .ThenBy(r => r.Category, StringComparer.OrdinalIgnoreCase)
            .ThenBy(r => r.AmountCents)
            .ToList();
    }

    /// <summary>The CSV: a header line, then one line per row. RFC 4180 quoting, CRLF line ends.</summary>
    public static string Csv(IEnumerable<ExportRow> rows)
    {
        var csv = new StringBuilder();
        csv.Append(string.Join(',', Columns.Select(c => Quote(c.Header)))).Append("\r\n");
        foreach (var row in rows)
            csv.Append(string.Join(',', Columns.Select(c => Quote(c.Value(row))))).Append("\r\n");
        return csv.ToString();
    }

    /// <summary>The CSV as a file: UTF-8 with a byte order mark, so spreadsheets read the masking bullets right.</summary>
    public static byte[] CsvBytes(IEnumerable<ExportRow> rows) =>
        [.. Encoding.UTF8.GetPreamble(), .. Encoding.UTF8.GetBytes(Csv(rows))];

    /// <summary>A file name from the entity's name and the period, letters, digits and dashes only.</summary>
    public static string FileName(string entityName, DateOnly from, DateOnly to)
    {
        var name = new string([.. entityName.Select(c => char.IsAsciiLetterOrDigit(c) ? c : '-')]);
        while (name.Contains("--", StringComparison.Ordinal)) name = name.Replace("--", "-", StringComparison.Ordinal);
        name = name.Trim('-');
        if (name.Length == 0) name = "ledger";
        if (name.Length > 40) name = name[..40].TrimEnd('-');
        var period = IsWholeMonth(from, to)
            ? from.ToString("yyyy-MM", CultureInfo.InvariantCulture)
            : $"{from:yyyy-MM-dd}-to-{to:yyyy-MM-dd}";
        return $"{name}-{period}.csv";
    }

    /// <summary>The first and last day of a yyyy-MM month.</summary>
    public static (DateOnly From, DateOnly To) MonthRange(string month)
    {
        var from = DateOnly.ParseExact(month + "-01", "yyyy-MM-dd", CultureInfo.InvariantCulture);
        return (from, from.AddMonths(1).AddDays(-1));
    }

    /// <summary>The yyyy-MM ledger months a period touches.</summary>
    public static List<string> Months(DateOnly from, DateOnly to)
    {
        var months = new List<string>();
        for (var m = new DateOnly(from.Year, from.Month, 1); m <= to; m = m.AddMonths(1))
            months.Add(m.ToString("yyyy-MM", CultureInfo.InvariantCulture));
        return months;
    }

    /// <summary>Cents as dollars with two decimals and a minus sign for money out: no currency sign, no thousands separator.</summary>
    public static string Dollars(long cents) =>
        (cents / 100m).ToString("0.00", CultureInfo.InvariantCulture);

    /// <summary>The account's own name and the last four digits of its number. Nothing more of the number is ever kept.</summary>
    public static string AccountLabel(Account? account) =>
        account is null ? "" : $"{account.Name} x{account.Last4}";

    private static bool IsWholeMonth(DateOnly from, DateOnly to) =>
        from.Day == 1 && to == from.AddMonths(1).AddDays(-1);

    private static string TransferDescription(Transfer t, string kind)
    {
        var memo = Masked(t.Memo ?? "");
        if (t.Kind == TransferKind.Mileage && t.Miles is { } miles)
        {
            var trip = $"{miles.ToString("0.#", CultureInfo.InvariantCulture)} miles at {t.CentsPerMile} cents a mile";
            return memo.Length == 0 ? trip : $"{memo} ({trip})";
        }
        return memo.Length == 0 ? kind : memo;
    }

    private static string Masked(string text) => AccountNumbers.MaskFolded(text) ?? "";

    /// <summary>
    /// Text that a spreadsheet would read as a formula (starting with =, +, - or @, or a tab or carriage return)
    /// gets a leading apostrophe, so opening the export never runs anything a statement row carried in.
    /// </summary>
    private static string Text(string value) =>
        value.Length > 0 && value[0] is '=' or '+' or '-' or '@' or '\t' or '\r' ? "'" + value : value;

    private static string Quote(string value) =>
        value.IndexOfAny([',', '"', '\r', '\n']) >= 0 ? "\"" + value.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"" : value;
}
