using System.Globalization;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Marten.Metadata;

namespace CoinOp.Payroll;

// Payroll (#43): pay runs as the payroll provider reported them. Coin-Op never runs payroll or moves money; it records what
// was paid. A pay run keeps amounts in integer cents and a free-text employee label ("Owner") only: never an SSN, an
// address or bank details.

[JsonConverter(typeof(JsonStringEnumConverter<PayRunSource>))]
public enum PayRunSource
{
    /// <summary>Entered by hand on the Payroll page.</summary>
    Manual,
    /// <summary>Read from the payroll provider's CSV export.</summary>
    Import,
}

/// <summary>What you can set on a pay run. The entity is fixed when it is created. Amounts are cents, none negative.</summary>
/// <param name="EmployeeLabel">A name or label such as "Owner". Never an ID or account number: one is refused.</param>
/// <param name="EmployeeTaxesCents">Taxes withheld from the employee's pay.</param>
/// <param name="EmployerTaxesCents">Taxes the employer pays on top of gross pay.</param>
/// <param name="FeesCents">What the payroll provider charged for the run.</param>
/// <param name="OtherDeductionsCents">Other amounts taken from gross pay (benefits, retirement and the like).</param>
public sealed record PayRunDetails(
    DateOnly PayDate,
    DateOnly PeriodStart,
    DateOnly PeriodEnd,
    string EmployeeLabel,
    long GrossCents,
    long EmployeeTaxesCents,
    long EmployerTaxesCents,
    long FeesCents,
    long OtherDeductionsCents,
    long NetCents);

/// <param name="ExpectedNetCents">Gross pay minus taxes withheld and other deductions.</param>
/// <param name="NetMismatch">
/// True when net pay is not <paramref name="ExpectedNetCents"/>: a warning to check the figures, not an error.
/// </param>
/// <param name="TotalCostCents">Gross pay plus employer taxes and fees: what the run cost the entity.</param>
public sealed record PayRunResponse(
    Guid Id,
    Guid EntityId,
    DateOnly PayDate,
    DateOnly PeriodStart,
    DateOnly PeriodEnd,
    string EmployeeLabel,
    long GrossCents,
    long EmployeeTaxesCents,
    long EmployerTaxesCents,
    long FeesCents,
    long OtherDeductionsCents,
    long NetCents,
    long ExpectedNetCents,
    bool NetMismatch,
    long TotalCostCents,
    PayRunSource Source)
{
    public static PayRunResponse From(PayRun r) => new(r.Id, r.EntityId, r.PayDate, r.PeriodStart, r.PeriodEnd, r.EmployeeLabel,
        r.GrossCents, r.EmployeeTaxesCents, r.EmployerTaxesCents, r.FeesCents, r.OtherDeductionsCents, r.NetCents,
        PayRunRules.ExpectedNet(r.Details), PayRunRules.NetMismatch(r.Details), PayRunRules.TotalCost(r.Details), r.Source);
}

public sealed class PayRun : ITenanted
{
    public Guid Id { get; set; }
    /// <summary>Filled in by Marten (conjoined tenancy).</summary>
    public string? TenantId { get; set; }
    public Guid EntityId { get; set; }
    public DateOnly PayDate { get; set; }
    public DateOnly PeriodStart { get; set; }
    public DateOnly PeriodEnd { get; set; }
    public string EmployeeLabel { get; set; } = "";
    public long GrossCents { get; set; }
    public long EmployeeTaxesCents { get; set; }
    public long EmployerTaxesCents { get; set; }
    public long FeesCents { get; set; }
    public long OtherDeductionsCents { get; set; }
    public long NetCents { get; set; }
    public PayRunSource Source { get; set; }
    /// <summary>Pay date + employee label + gross pay (<see cref="PayRunRules.Key"/>): one pay run per key and entity.</summary>
    public string Key { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }

    [JsonIgnore]
    public PayRunDetails Details => new(PayDate, PeriodStart, PeriodEnd, EmployeeLabel, GrossCents, EmployeeTaxesCents,
        EmployerTaxesCents, FeesCents, OtherDeductionsCents, NetCents);

    public void Apply(PayRunDetails d, DateTimeOffset now)
    {
        var clean = PayRunRules.Clean(d);
        PayDate = clean.PayDate;
        PeriodStart = clean.PeriodStart;
        PeriodEnd = clean.PeriodEnd;
        EmployeeLabel = clean.EmployeeLabel;
        GrossCents = clean.GrossCents;
        EmployeeTaxesCents = clean.EmployeeTaxesCents;
        EmployerTaxesCents = clean.EmployerTaxesCents;
        FeesCents = clean.FeesCents;
        OtherDeductionsCents = clean.OtherDeductionsCents;
        NetCents = clean.NetCents;
        Key = PayRunRules.Key(clean);
        UpdatedAt = now;
    }
}

public static partial class PayRunRules
{
    public const int MaxLabelLength = 80;
    /// <summary>Ten billion dollars: anything bigger is a typing slip.</summary>
    public const long MaxCents = 1_000_000_000_000;
    /// <summary>A pay period is at most a year (a leap year's 366 days).</summary>
    public const int MaxPeriodDays = 366;

    /// <summary>The label trimmed, its spacing folded.</summary>
    public static PayRunDetails Clean(PayRunDetails d) => d with { EmployeeLabel = Spaces().Replace(d.EmployeeLabel?.Trim() ?? "", " ") };

    /// <summary>
    /// What makes a pay run the same one again: its pay date, employee label (any case or spacing) and gross pay. A re-import
    /// skips a row with a key already recorded for the entity, and a second pay run with the same key is refused.
    /// </summary>
    public static string Key(PayRunDetails d)
    {
        var c = Clean(d);
        return string.Create(CultureInfo.InvariantCulture, $"{c.PayDate:yyyy-MM-dd}|{c.EmployeeLabel.ToUpperInvariant()}|{c.GrossCents}");
    }

    public static long ExpectedNet(PayRunDetails d) => d.GrossCents - d.EmployeeTaxesCents - d.OtherDeductionsCents;

    /// <summary>Net pay is not gross minus taxes withheld and other deductions. Only a warning: the export may round.</summary>
    public static bool NetMismatch(PayRunDetails d) => d.NetCents != ExpectedNet(d);

    public static long TotalCost(PayRunDetails d) => d.GrossCents + d.EmployerTaxesCents + d.FeesCents;

    /// <summary>
    /// True when the text has what looks like an ID or account number: five or more digits in a row, also when written
    /// with spaces, dashes, dots or slashes between them (an SSN, an EIN, a bank account or routing number).
    /// </summary>
    public static bool LooksLikeANumber(string? text) => text is not null && LongNumber().IsMatch(text);

    /// <summary>Field errors by JSON name (payDate, employeeLabel, grossCents...). Empty when the pay run is good.</summary>
    public static Dictionary<string, string[]> Validate(PayRunDetails d)
    {
        var errors = new Dictionary<string, string[]>();
        var c = Clean(d);
        if (c.EmployeeLabel.Length == 0) errors["employeeLabel"] = ["Enter who was paid, such as Owner."];
        else if (c.EmployeeLabel.Length > MaxLabelLength) errors["employeeLabel"] = [$"Keep the label to {MaxLabelLength} characters or fewer."];
        else if (LooksLikeANumber(c.EmployeeLabel))
            errors["employeeLabel"] = ["Use a name or a label such as Owner. An ID or account number is never kept."];

        if (c.PayDate == default) errors["payDate"] = ["Enter the pay date."];
        if (c.PeriodStart == default) errors["periodStart"] = ["Enter the first day of the pay period."];
        if (c.PeriodEnd == default) errors["periodEnd"] = ["Enter the last day of the pay period."];
        else if (c.PeriodStart != default && c.PeriodEnd < c.PeriodStart) errors["periodEnd"] = ["The period ends before it starts."];
        else if (c.PeriodStart != default && c.PeriodEnd.DayNumber - c.PeriodStart.DayNumber >= MaxPeriodDays)
            errors["periodEnd"] = ["A pay period is a year at most."];

        Amount(errors, "grossCents", "Gross pay", c.GrossCents);
        Amount(errors, "employeeTaxesCents", "Taxes withheld", c.EmployeeTaxesCents);
        Amount(errors, "employerTaxesCents", "Employer taxes", c.EmployerTaxesCents);
        Amount(errors, "feesCents", "Fees", c.FeesCents);
        Amount(errors, "otherDeductionsCents", "Other deductions", c.OtherDeductionsCents);
        Amount(errors, "netCents", "Net pay", c.NetCents);
        if (!errors.ContainsKey("grossCents") && c.GrossCents == 0) errors["grossCents"] = ["Enter the gross pay."];
        return errors;
    }

    private static void Amount(Dictionary<string, string[]> errors, string key, string label, long cents)
    {
        if (cents < 0) errors[key] = [$"{label} can't be negative."];
        else if (cents > MaxCents) errors[key] = [$"{label} is too large."];
    }

    [GeneratedRegex(@"\d(?:[\s\-./]?\d){4,}")]
    private static partial Regex LongNumber();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();
}

/// <summary>One month's pay runs added up, for one entity. <paramref name="Month"/> is "yyyy-MM", or "yyyy" for the year.</summary>
public sealed record PayrollTotal(
    string Month,
    int PayRuns,
    long GrossCents,
    long EmployeeTaxesCents,
    long EmployerTaxesCents,
    long FeesCents,
    long OtherDeductionsCents,
    long NetCents,
    long TotalCostCents);

/// <summary>
/// One entity's pay runs in a year, by the month of their pay date, and the year's total. <paramref name="Years"/> lists every
/// year the entity has pay runs in, newest first, so the page can offer them.
/// </summary>
public sealed record PayrollTotals(int Year, List<PayrollTotal> Months, PayrollTotal YearTotal, List<int> Years);

public static class PayrollTotalsCalc
{
    /// <summary>Totals of one entity's pay runs (the caller passes one entity's only) for <paramref name="year"/>.</summary>
    public static PayrollTotals For(IReadOnlyCollection<PayRun> runs, int year)
    {
        var inYear = runs.Where(r => r.PayDate.Year == year).ToList();
        var months = inYear.GroupBy(r => r.PayDate.Month).OrderBy(g => g.Key)
            .Select(g => Sum(string.Create(CultureInfo.InvariantCulture, $"{year:D4}-{g.Key:D2}"), g.ToList())).ToList();
        var years = runs.Select(r => r.PayDate.Year).Distinct().OrderDescending().ToList();
        return new PayrollTotals(year, months, Sum(year.ToString("D4", CultureInfo.InvariantCulture), inYear), years);
    }

    private static PayrollTotal Sum(string month, List<PayRun> runs) => new(month, runs.Count,
        runs.Sum(r => r.GrossCents), runs.Sum(r => r.EmployeeTaxesCents), runs.Sum(r => r.EmployerTaxesCents), runs.Sum(r => r.FeesCents),
        runs.Sum(r => r.OtherDeductionsCents), runs.Sum(r => r.NetCents), runs.Sum(r => PayRunRules.TotalCost(r.Details)));
}
