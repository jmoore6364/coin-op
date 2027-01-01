using System.Globalization;
using System.Text;

namespace CoinOp.Payroll;

// Payroll import (#43): the payroll provider's CSV export, read through a column mapping, like the bank statement importer's.
// Pure parsing, no I/O, so it is all unit tested. Only the columns the mapping names are ever read: every other column (an
// SSN, an EIN, a bank account or routing number, an address) is skipped cell by cell and never leaves this class, and a row
// problem never quotes a cell.

/// <summary>
/// How to read one payroll export: which column holds each figure. Columns are header names (any case), or 1-based column
/// numbers for files without a header row. The four optional amount columns count as 0 when they are not named.
/// </summary>
public sealed record PayrollCsvMapping(
    string PayDateColumn,
    string PeriodStartColumn,
    string PeriodEndColumn,
    string EmployeeColumn,
    string GrossColumn,
    string? EmployeeTaxesColumn,
    string? EmployerTaxesColumn,
    string? FeesColumn,
    string? OtherDeductionsColumn,
    string NetColumn,
    string DateFormat,
    bool HasHeader,
    // Lines to skip before the header (or before the first row when there is no header).
    int SkipRows,
    // "," (default), ";", "|" or "tab".
    string? Delimiter)
{
    /// <summary>The layout offered until an entity saves its own: one row per employee per pay run, plain header names.</summary>
    public static readonly PayrollCsvMapping Default = new("Pay Date", "Period Start", "Period End", "Employee", "Gross Pay",
        "Employee Taxes", "Employer Taxes", "Fees", "Other Deductions", "Net Pay", "M/d/yyyy", true, 0, ",");

    /// <summary>Each mapped figure with its column, in the order the mapping lists them. Unnamed optional columns are left out.</summary>
    public IEnumerable<(string Field, string Column)> Named()
    {
        (string Field, string? Column)[] all =
        [
            ("payDate", PayDateColumn), ("periodStart", PeriodStartColumn), ("periodEnd", PeriodEndColumn), ("employeeLabel", EmployeeColumn),
            ("grossCents", GrossColumn), ("employeeTaxesCents", EmployeeTaxesColumn), ("employerTaxesCents", EmployerTaxesColumn),
            ("feesCents", FeesColumn), ("otherDeductionsCents", OtherDeductionsColumn), ("netCents", NetColumn),
        ];
        return all.Where(c => !string.IsNullOrWhiteSpace(c.Column)).Select(c => (c.Field, c.Column!.Trim()));
    }
}

/// <summary>One row read from the file, before it is checked against what is recorded.</summary>
public sealed record PayrollCsvRow(int Line, PayRunDetails Run);

/// <summary>A line that could not be read. Never carries the line's own text, which may hold an ID or account number.</summary>
public sealed record PayrollRowProblem(int Line, string Message);

/// <summary>
/// One column of the file's header and what the mapping reads from it: a figure's JSON name, or null when the column is
/// ignored (never read, never kept). Only the header name is shown, never a cell; a header that looks like a number is blank.
/// </summary>
public sealed record PayrollCsvColumn(int Number, string Header, string? MappedTo);

public sealed record PayrollCsvParse(List<PayrollCsvRow> Rows, List<PayrollRowProblem> Problems, List<PayrollCsvColumn> Columns);

public static class PayrollCsv
{
    public const int MaxColumnName = 100;

    public static Dictionary<string, string[]> Validate(PayrollCsvMapping? m)
    {
        var errors = new Dictionary<string, string[]>();
        if (m is null)
        {
            errors["mapping"] = ["Choose how to read the CSV columns."];
            return errors;
        }

        void Required(string key, string? column, string label)
        {
            if (string.IsNullOrWhiteSpace(column)) errors[$"mapping.{key}"] = [$"Name the {label} column."];
        }
        Required("payDateColumn", m.PayDateColumn, "pay date");
        Required("periodStartColumn", m.PeriodStartColumn, "period start");
        Required("periodEndColumn", m.PeriodEndColumn, "period end");
        Required("employeeColumn", m.EmployeeColumn, "employee");
        Required("grossColumn", m.GrossColumn, "gross pay");
        Required("netColumn", m.NetColumn, "net pay");
        if (m.Named().Any(c => c.Column.Length > MaxColumnName)) errors["mapping"] = [$"Keep column names to {MaxColumnName} characters or fewer."];
        if (string.IsNullOrWhiteSpace(m.DateFormat) || !IsDateFormat(m.DateFormat)) errors["mapping.dateFormat"] = ["Enter a date format such as M/d/yyyy or yyyy-MM-dd."];
        if (m.SkipRows is < 0 or > 50) errors["mapping.skipRows"] = ["Skip between 0 and 50 lines."];
        if (DelimiterOf(m.Delimiter) is null) errors["mapping.delimiter"] = ["Use a comma, semicolon, pipe or tab."];
        return errors;
    }

    /// <summary>The mapping with names trimmed and blank optional columns as null, as it is saved for next time.</summary>
    public static PayrollCsvMapping Clean(PayrollCsvMapping m)
    {
        static string? Blank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
        return m with
        {
            PayDateColumn = m.PayDateColumn.Trim(),
            PeriodStartColumn = m.PeriodStartColumn.Trim(),
            PeriodEndColumn = m.PeriodEndColumn.Trim(),
            EmployeeColumn = m.EmployeeColumn.Trim(),
            GrossColumn = m.GrossColumn.Trim(),
            EmployeeTaxesColumn = Blank(m.EmployeeTaxesColumn),
            EmployerTaxesColumn = Blank(m.EmployerTaxesColumn),
            FeesColumn = Blank(m.FeesColumn),
            OtherDeductionsColumn = Blank(m.OtherDeductionsColumn),
            NetColumn = m.NetColumn.Trim(),
            DateFormat = m.DateFormat.Trim(),
            Delimiter = m.Delimiter is null or "" ? "," : m.Delimiter,
        };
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

    /// <summary>
    /// Reads the rows through the mapping. Each row is checked with <see cref="PayRunRules.Validate"/>; one that fails is a
    /// problem, by line number and figure, never by its text. Deductions written as negative amounts (-12.00 or (12.00)), as
    /// some exports show them, are read as their size; a negative gross or net pay is a problem.
    /// </summary>
    public static PayrollCsvParse Parse(string content, PayrollCsvMapping? mapping)
    {
        var rows = new List<PayrollCsvRow>();
        var problems = new List<PayrollRowProblem>();
        var columns = new List<PayrollCsvColumn>();
        if (mapping is null || Validate(mapping).Count > 0)
        {
            problems.Add(new PayrollRowProblem(0, "The column mapping is incomplete."));
            return new PayrollCsvParse(rows, problems, columns);
        }
        var m = Clean(mapping);

        var records = ReadRecords(content, DelimiterOf(m.Delimiter)!.Value).Skip(m.SkipRows).ToList();
        string[]? header = null;
        if (m.HasHeader)
        {
            var first = records.FindIndex(r => !IsBlank(r.Fields));
            if (first < 0)
            {
                problems.Add(new PayrollRowProblem(0, "The file has no header row."));
                return new PayrollCsvParse(rows, problems, columns);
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
            problems.Add(new PayrollRowProblem(0, header is null
                ? $"The {label} column \"{n}\" is not a column number."
                : $"The {label} column \"{n}\" is not in the header row."));
            return null;
        }

        var payDate = Column(m.PayDateColumn, "pay date");
        var periodStart = Column(m.PeriodStartColumn, "period start");
        var periodEnd = Column(m.PeriodEndColumn, "period end");
        var employee = Column(m.EmployeeColumn, "employee");
        var gross = Column(m.GrossColumn, "gross pay");
        var employeeTaxes = Column(m.EmployeeTaxesColumn, "employee taxes");
        var employerTaxes = Column(m.EmployerTaxesColumn, "employer taxes");
        var fees = Column(m.FeesColumn, "fees");
        var otherDeductions = Column(m.OtherDeductionsColumn, "other deductions");
        var net = Column(m.NetColumn, "net pay");

        if (header is not null)
        {
            var mapped = new Dictionary<int, string>();
            foreach (var (field, index) in new[]
                     {
                         ("payDate", payDate), ("periodStart", periodStart), ("periodEnd", periodEnd), ("employeeLabel", employee),
                         ("grossCents", gross), ("employeeTaxesCents", employeeTaxes), ("employerTaxesCents", employerTaxes),
                         ("feesCents", fees), ("otherDeductionsCents", otherDeductions), ("netCents", net),
                     })
                if (index is { } i) mapped.TryAdd(i, field);
            columns.AddRange(header.Select((h, i) => new PayrollCsvColumn(i + 1, SafeHeader(h), mapped.GetValueOrDefault(i))));
        }
        if (problems.Count > 0) return new PayrollCsvParse(rows, problems, columns);

        var format = m.DateFormat;
        foreach (var (line, fields) in records)
        {
            if (IsBlank(fields)) continue;
            // Reads one mapped cell. A column the mapping does not name is never read.
            string Cell(int? i) => i is { } x && x < fields.Length ? fields[x].Trim() : "";

            DateOnly? Day(int? i) =>
                DateOnly.TryParseExact(Cell(i), format, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out var d) ? d : null;

            if (Day(payDate) is not { } pay) { problems.Add(new(line, $"Line {line}: the pay date does not match {format}.")); continue; }
            if (Day(periodStart) is not { } start) { problems.Add(new(line, $"Line {line}: the period start does not match {format}.")); continue; }
            if (Day(periodEnd) is not { } end) { problems.Add(new(line, $"Line {line}: the period end does not match {format}.")); continue; }

            string? bad = null;
            long Money(int? i, string label, bool size)
            {
                if (i is null) return 0;
                var text = Cell(i);
                if (text.Length == 0) return 0;
                if (ParseCents(text) is not { } cents) { bad ??= $"Line {line}: the {label} is not an amount."; return 0; }
                if (cents < 0 && !size) { bad ??= $"Line {line}: the {label} is negative. Enter a reversal by hand."; return 0; }
                return Math.Abs(cents);
            }

            var details = new PayRunDetails(pay, start, end, Cell(employee),
                Money(gross, "gross pay", false), Money(employeeTaxes, "employee taxes", true), Money(employerTaxes, "employer taxes", true),
                Money(fees, "fees", true), Money(otherDeductions, "other deductions", true), Money(net, "net pay", false));
            if (bad is not null) { problems.Add(new(line, bad)); continue; }
            if (Cell(gross).Length == 0) { problems.Add(new(line, $"Line {line}: the gross pay is missing.")); continue; }
            if (Cell(net).Length == 0) { problems.Add(new(line, $"Line {line}: the net pay is missing.")); continue; }

            var errors = PayRunRules.Validate(details);
            if (errors.Count > 0)
            {
                // The rules' own words, which never quote the value.
                problems.Add(new(line, $"Line {line}: {errors.Values.First()[0]}"));
                continue;
            }
            rows.Add(new PayrollCsvRow(line, PayRunRules.Clean(details)));
        }

        return new PayrollCsvParse(rows, problems, columns);
    }

    /// <summary>
    /// A header name as shown in the preview. One that looks like an ID or account number (a data row read as the header,
    /// when "first row is a header" is wrong) is shown blank, so the page says "column 3" instead.
    /// </summary>
    private static string SafeHeader(string header) =>
        PayRunRules.LooksLikeANumber(header) ? "" : header.Length > MaxColumnName ? header[..MaxColumnName] : header;

    private static bool IsBlank(string[] fields) => fields.All(string.IsNullOrWhiteSpace);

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
